using System.Reflection;
using BifrostQL.Core.Modules;
using BifrostQL.Core.SavedObjects;
using BifrostQL.Dba;
using BifrostQL.Dba.Recording;
using BifrostQL.UI.NativeBridge;
using BifrostQL.Server;
using BifrostQL.UI.Vault;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// Builds and configures the BifrostQL UI web host: Kestrel/logging/config,
    /// BifrostQL service registration, CORS, the full HTTP API surface, static
    /// files, the GraphQL endpoint, and the SPA fallback.
    ///
    /// The returned <see cref="WebApplication"/> is not started — the caller owns
    /// its lifetime (headless <c>RunAsync</c> vs. the desktop window shell).
    /// </summary>
    public static class BifrostUiWebHost
    {
        /// <summary>The Host-header names a loopback bind serves.</summary>
        internal static readonly string[] LoopbackHostNames = ["localhost", "127.0.0.1", "[::1]"];

        /// <param name="expose">
        /// When <c>false</c> (default) the host binds <c>127.0.0.1</c> only — the
        /// desktop window and local processes can reach it, but the LAN cannot.
        /// This tool ships DB credentials, an SSH config, and a secrets vault with
        /// authentication disabled, so external exposure must be an explicit opt-in.
        /// When <c>true</c> the host binds <c>0.0.0.0</c> and the developer
        /// exception page is suppressed. CORS is same-origin only on both binds.
        /// </param>
        /// <param name="chatApiKey">
        /// The Anthropic api key for the chat assistant (<see cref="DesktopChat"/>); the desktop passes
        /// <see cref="DesktopChat.ApiKeyFromEnvironment"/>. Null leaves <c>/_chat</c> unmounted (404).
        /// Ignored when <paramref name="expose"/> is set: the chat is never served beyond loopback.
        /// </param>
        public static WebApplication Build(string? connectionString, int port, ConnectionState state, SshTunnelManager sshTunnel, bool expose = false, string? chatApiKey = null)
            => Build(connectionString, port, state, sshTunnel, expose, chatApiKey, hostServices: null);

        /// <summary>
        /// <see cref="Build(string?, int, ConnectionState, SshTunnelManager, bool, string?)"/> with the
        /// embedding host's own registrations (<see cref="BifrostUiApp.RunAsync"/>), added before the
        /// app's. A host that registers an <c>IChatCompletionService</c> serves the chat without an
        /// api key (<see cref="DesktopChat.Configure"/>); <paramref name="expose"/> still never mounts it.
        /// </summary>
        internal static WebApplication Build(string? connectionString, int port, ConnectionState state, SshTunnelManager sshTunnel, bool expose, string? chatApiKey, Action<IServiceCollection>? hostServices)
        {
            var bindHost = expose ? "0.0.0.0" : "127.0.0.1";
            var serverUrl = $"http://{bindHost}:{port}";

            // Set content root to the binary's directory so wwwroot is found
            // regardless of the current working directory.
            var assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = assemblyDir });

            builder.WebHost.UseUrls(serverUrl);

            // Configure Kestrel for larger headers (needed for some auth tokens)
            builder.WebHost.ConfigureKestrel(serverOptions =>
            {
                serverOptions.Limits.MaxRequestHeadersTotalSize = 131072;
            });

            // Configure logging to show detailed errors
            builder.Logging.SetMinimumLevel(LogLevel.Information);
            builder.Logging.AddConsole();
            builder.Logging.AddDebug();
            // The CORS policy below rejects every cross-origin Origin by design, so
            // ASP.NET Core's info-level "CORS policy execution failed" lines are pure
            // noise here — keep only genuine CORS warnings/errors.
            builder.Logging.AddFilter("Microsoft.AspNetCore.Cors", LogLevel.Warning);
            // "Hosting failed to start" dumps a full Kestrel bind stack trace at the
            // user of a desktop app. HostStartup owns the one failure that is actually
            // actionable (the port is taken) and prints a plain-language message; any
            // other start failure still escapes as an unhandled exception, trace
            // included, so no diagnosis is lost by muting this one logger.
            builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.Critical);

            // Add in-memory configuration for BifrostQL
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BifrostQL:DisableAuth"] = "true",
                ["BifrostQL:Path"] = "/graphql",
                ["BifrostQL:Playground"] = "/graphiql",
                ["BifrostQL:ExposeProfiles"] = "true"
            });

            // The chat assistant's completion service, registered ahead of AddBifrostQL's TryAdd so
            // the key comes from the caller (the environment), never from configuration.
            hostServices?.Invoke(builder.Services);
            var chat = DesktopChat.Configure(builder.Services, builder.Configuration, state, chatApiKey, expose);

            // Always register BifrostQL services — connection string may be set later via API
            builder.Services.AddBifrostQL(options =>
            {
                state.Options = options;
                options.BindConnectionString(connectionString)
                       .BindConfiguration(builder.Configuration.GetSection("BifrostQL"))
                       .AddFilterTransformers(new IFilterTransformer[]
                       {
                           new SoftDeleteFilterTransformer(),
                           new TenantFilterTransformer(),
                       });
            });

            // The Performance pane's shared state (recordings, preview tokens, capability cache),
            // reset on every activation. Its recording observer sees BifrostQL's own generated SQL
            // (the "api" source; one volatile read while nothing records), and the hosted service
            // stops every recording on shutdown within the registry's 5 s budget.
            var dba = DbaServices.Create(state);
            builder.Services.AddSingleton(dba);
            builder.Services.AddSingleton<IDbaWorkloadSink>(dba.Registry);
            builder.Services.AddSingleton<IQueryObserver>(sp => new DbaRecordingObserver(sp.GetRequiredService<IDbaWorkloadSink>()));
            builder.Services.AddHostedService(_ => new DbaShutdownService(dba.Registry));

            // Binary WebSocket transport engine — required by UseBifrostBinary below.
            builder.Services.AddBifrostEngine();

            // Saved objects (the designer's saved queries) live on disk beside the
            // vault, so they survive restarts and follow --vault when it relocates the
            // config directory.
            var savedObjectsDir = state.VaultPath is { Length: > 0 } vaultPath
                ? Path.GetDirectoryName(Path.GetFullPath(vaultPath)) ?? VaultStore.DefaultConfigDir
                : VaultStore.DefaultConfigDir;
            // Partitioned by the connected database: one process connects to many (R2-06).
            builder.Services.AddBifrostSavedObjects(
                new ConnectionScopedSavedObjectStore(new FileSavedObjectStore(savedObjectsDir), state));

            // DNS rebinding: a page whose own name re-resolves to 127.0.0.1 reaches this host
            // as same-origin, so the CORS policy below never fires. Its Host header still names
            // the attacker's domain, so on the loopback bind only loopback names are served
            // (any port); the desktop window loads http://localhost:<port>. An --expose bind
            // has already warned the operator and its reachable names are unknown.
            if (!expose)
                builder.Services.Configure<HostFilteringOptions>(o => o.AllowedHosts = LoopbackHostNames.ToList());

            builder.Services.AddCors();
            builder.Services.AddEndpointsApiExplorer();

            var app = builder.Build();

            // CORS is same-origin ONLY, on both loopback and exposed bindings. The
            // SPA is served from this very host, so it never needs cross-origin
            // reads. This host ships DB credentials, an SSH config, and a secrets
            // vault with authentication disabled; any-origin CORS would let any web
            // page the user visits `fetch('http://localhost:<port>/api/vault/...')`
            // cross-origin and read the response. SetIsOriginAllowed(_ => false)
            // means no cross-origin Origin is ever approved.
            //
            // The developer exception page leaks stack traces and config, so it is
            // only enabled when bound to loopback (never on the LAN-reachable bind).
            if (!expose)
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseCors(x => x
                .AllowAnyMethod()
                .AllowAnyHeader()
                .SetIsOriginAllowed(_ => false));

            app.MapMetadataEndpoints(state, chat);
            app.MapConnectionEndpoints(state);
            app.MapSqliteEndpoints(state);
            app.MapSshEndpoints(sshTunnel);
            app.MapVaultEndpoints(state, sshTunnel);

            // Serve static files from wwwroot
            app.UseDefaultFiles();
            app.UseStaticFiles();

            // BifrostQL GraphQL endpoint — always registered, connection set dynamically
            app.UseBifrostQL();

            // /_saved-objects and /_blob mount AFTER UseBifrostQL (the HTTP-mount order rule:
            // a mount ahead of the authentication middleware UseBifrostQL adds sees every
            // caller as anonymous) and, being middleware, still run before the SPA fallback
            // endpoint below. Without that the designer's GET /_saved-objects/query fell
            // through to index.html and the rail rendered the browser's raw JSON-parse
            // SyntaxError. RequireAuth is cleared explicitly to state this host's posture: it
            // runs with BifrostQL:DisableAuth, so no request ever carries a Bifrost identity.
            // As with the vault and SSH APIs, that posture is what --expose warns about.
            app.UseBifrostSavedObjects(o => o.RequireAuth = false);
            // Direct binary links (Range-capable) for blob columns — same trusted-
            // loopback auth posture as the saved-objects endpoint on this desktop host.
            app.UseBifrostBlobs(o => o.RequireAuth = false);

            // /_chat, after UseBifrostQL for the same mount-order reason. Loopback only, as the
            // fixed desktop principal (DesktopPrincipal); 404 when no api key was supplied or the
            // connected model has no chat table pair. Never mounted on an --expose bind.
            chat.Mount(app);

            // Binary WebSocket transport at /bifrost-ws — the frontend's Binary toggle
            // routes editor queries here. allowedOrigins stays null (same-origin only):
            // a WebSocket handshake bypasses CORS, and this host's posture is strictly
            // same-origin (see the CORS comment above), so the CSWSH guard must not be
            // widened. The engine falls back to the single registered GraphQL endpoint
            // for schema resolution.
            app.UseWebSockets();
            app.UseBifrostBinary();

            // Fallback to index.html for SPA routing
            app.MapFallbackToFile("index.html");

            return app;
        }
    }
}
