using System.CommandLine;
using BifrostQL.Aws;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.UI.Vault;
using BifrostQL.UI.Web;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI
{
    /// <summary>
    /// The bifrostui command line: parses the arguments, builds and starts the host, and runs the
    /// window (or headless). <c>Program</c> calls it after Velopack's install hooks.
    /// </summary>
    internal static class BifrostUiApp
    {
        /// <summary>
        /// Runs bifrostui. <paramref name="hostServices"/> is for a host that embeds the app (the
        /// desktop E2E suite's test host, <c>tests/BifrostQL.UI.E2E.Host</c>): it runs against the
        /// host's services ahead of the app's own registrations, so a service it adds is the one
        /// the app resolves. bifrostui itself passes nothing; nothing outside this assembly and its
        /// <c>InternalsVisibleTo</c> list can reach it.
        /// </summary>
        internal static async Task<int> RunAsync(string[] args, Action<IServiceCollection>? hostServices = null)
        {
            // Register all dialect factories so DbConnFactoryResolver can route by provider
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));

            // Register the AWS S3 storage provider so "s3" file-storage columns resolve.
            AwsStorageRegistration.Register();

            var connectionStringArg = new Argument<string?>("connection")
            {
                Description = "Database connection string. Optional - can be set via UI.",
                Arity = ArgumentArity.ZeroOrOne
            };

            var portOption = new Option<int>("--port", "-p")
            {
                Description = "Port to run the server on",
                DefaultValueFactory = _ => 5000
            };

            var headlessOption = new Option<bool>("--headless", "-H")
            {
                Description = "Run in headless mode (server only, no UI window)"
            };

            // Recursive: `bifrostui vault add x --vault <path>` and `bifrostui --vault <path> vault add x`
            // both reach the vault subcommands, so option order never matters.
            var vaultPathOption = VaultCommands.CreateVaultPathOption();

            var exposeOption = new Option<bool>("--expose")
            {
                Description = "Bind 0.0.0.0 to expose the server to the LAN. Off by default: " +
                              "the server binds 127.0.0.1 only. Authentication is disabled, so " +
                              "only enable this on a trusted network."
            };

            var httpBridgeOption = new Option<bool>("--enable-http-bridge")
            {
                Description = "Expose the desktop bridge (raw SQL console, visual query builder, " +
                              "form builder) over loopback HTTP so the editor's desktop-only panes " +
                              "work headless. FOR TESTING. The bridge runs SQL against the active " +
                              "connection with no authentication of its own, because in the desktop " +
                              "app the only possible caller is the window the host opened. Off by default."
            };

            var rootCommand = new RootCommand("BifrostQL UI - Desktop database explorer")
            {
                connectionStringArg,
                portOption,
                headlessOption,
                vaultPathOption,
                exposeOption,
                httpBridgeOption
            };

            // Vault CLI subcommands (vault add/list/remove/export)
            rootCommand.Add(VaultCommands.CreateVaultCommand(vaultPathOption));

            // Shared connection state — the web endpoints and native bridge handlers capture
            // this single instance by reference. Endpoints mutate it when a connection is
            // activated; bridge handlers read it to run in-process SQL / schema queries.
            var state = new ConnectionState();
            var sshTunnel = new SshTunnelManager();

            rootCommand.SetAction(async (parseResult, cancellationToken) =>
            {
                var connectionString = parseResult.GetValue(connectionStringArg);
                var port = parseResult.GetValue(portOption);
                var headless = parseResult.GetValue(headlessOption);
                var enableHttpBridge = parseResult.GetValue(httpBridgeOption);
                var expose = parseResult.GetValue(exposeOption);
                state.VaultPath = parseResult.GetValue(vaultPathOption);

                // The bridge has no authentication of its own — loopback binding is its only
                // safeguard. --expose publishes it to the LAN, so the combination is refused
                // outright rather than warned about.
                if (expose && enableHttpBridge)
                {
                    Console.Error.WriteLine(
                        "--expose cannot be combined with --enable-http-bridge: the bridge runs SQL " +
                        "with no authentication, and --expose would publish it beyond loopback. " +
                        "Drop one of the two flags.");
                    return 2;
                }

                // The chat assistant runs as the fixed desktop principal with no authentication of its own,
                // so like the bridge it is loopback-only: an api key in the environment plus --expose is
                // refused rather than published to the LAN. The key is read here and nowhere else.
                var chatApiKey = DesktopChat.ApiKeyFromEnvironment();
                if (expose && chatApiKey is not null)
                {
                    Console.Error.WriteLine(
                        "--expose cannot be combined with the chat assistant: ANTHROPIC_API_KEY is set, and the " +
                        "assistant runs as the desktop user with no authentication, so --expose would publish it " +
                        "beyond loopback. Unset ANTHROPIC_API_KEY or drop --expose.");
                    return 2;
                }

                if (connectionString != null)
                    state.SetInitial(connectionString, DbConnFactoryResolver.DetectProvider(connectionString));

                // An operator-pinned --port is a contract and fails fast when taken; the
                // implicit default falls back to an OS-assigned free port instead — a desktop
                // app must open its window even when something else squats port 5000 (a WSL
                // dev instance relayed onto localhost is the recurring case).
                var portResult = parseResult.GetResult(portOption);
                var portWasExplicit = portResult is not null && !portResult.Implicit;

                // Start the server FIRST and branch on the result. Nothing below may resolve a
                // service off `app` until this has succeeded: a failed start disposes the host,
                // and touching it afterwards replaces the real diagnosis (the port is taken) with
                // an ObjectDisposedException stack trace. The bridge must be mapped before the
                // host starts, and registers the SAME handler instances the Photino channel
                // uses, so what runs here is the shipped logic rather than a test-only
                // re-implementation of it.
                var (app, boundPort, startFailure) = await HostStartup.StartWithFallbackAsync(p =>
                {
                    var built = BifrostUiWebHost.Build(connectionString, p, state, sshTunnel, expose, chatApiKey, hostServices);
                    if (enableHttpBridge)
                        BifrostQL.UI.Web.HttpBridgeEndpoint.Map(built, state);
                    return built;
                }, port, portWasExplicit, cancellationToken);

                if (startFailure != null || app is null)
                {
                    Console.Error.WriteLine(startFailure ?? "The BifrostQL UI server could not start.");
                    await sshTunnel.DisposeAsync();
                    return 1;
                }

                // A command-line connection never runs an activation, so bind its profiles here; the chat
                // pins to the profile the SPA selects from this registry.
                await ProfileActivation.RebindProfilesAsync(app.Services, state, state.Active);

                var localUrl = $"http://localhost:{boundPort}";
                var serverUrl = expose ? $"http://0.0.0.0:{boundPort}" : localUrl;

                if (boundPort != port)
                    Console.WriteLine($"Port {port} is in use; started on port {boundPort} instead.");
                Console.WriteLine($"BifrostQL server started at {serverUrl}");
                if (enableHttpBridge)
                    Console.WriteLine("WARNING: --enable-http-bridge exposes the desktop SQL bridge over HTTP. " +
                                      "It executes arbitrary SQL against the active connection and has no " +
                                      "authentication of its own. Testing only.");
                if (chatApiKey is not null)
                    Console.WriteLine("Chat assistant: ANTHROPIC_API_KEY is set; /_chat is served to this computer only.");
                if (expose)
                    Console.WriteLine("WARNING: --expose binds 0.0.0.0 with authentication disabled. " +
                                      "The GraphQL, connection, SSH, vault, and saved-object APIs are reachable by any host on the LAN.");
                if (!string.IsNullOrEmpty(connectionString))
                {
                    Console.WriteLine($"GraphQL endpoint: {localUrl}/graphql");
                }
                else
                {
                    Console.WriteLine("No connection string provided - use the UI to connect to a database");
                }

                if (headless)
                {
                    Console.WriteLine("Running in headless mode. Press Ctrl+C to stop.");
                    await app.WaitForShutdownAsync(cancellationToken);
                    await sshTunnel.DisposeAsync();
                }
                else
                {
                    await DesktopShell.RunAsync(app, localUrl, state, sshTunnel);
                }

                return 0;
            });

            return await rootCommand.Parse(args).InvokeAsync();
        }
    }
}
