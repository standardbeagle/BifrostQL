using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using BifrostQL.Core.Auth;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// Hosts the BifrostQL MCP server over the Streamable HTTP transport (the MCP
    /// library's built-in HTTP hosting: <c>WithHttpTransport</c> + <c>MapMcp</c>),
    /// the HTTP sibling of the stdio <see cref="BifrostMcpAdapter"/>.
    ///
    /// <para><b>Identity per REQUEST.</b> Identity is derived exactly as every other
    /// Bifrost transport gate does — never with bespoke claim mapping. The bearer is
    /// extracted from the <c>Authorization</c> header via the
    /// <see cref="McpCredentialSources"/> seam, the async credential exchange is
    /// <b>awaited</b> (so no sync-over-async bridge runs on the ASP.NET request path),
    /// and the resolved principal is projected through the shared
    /// <see cref="IBifrostAuthContextFactory"/>. A token from an unmapped OIDC issuer
    /// surfaces as a sanitized MCP error and never degrades to an empty/anonymous
    /// context; an absent/invalid token mints no identity, so tenant-filtered reads fail
    /// closed exactly like the stdio path.</para>
    ///
    /// <para>The transport is stateless: there is no session and no <c>Mcp-Session-Id</c>, so
    /// every request is served as the credential it carries and as nothing else — see
    /// <see cref="McpHttpRequestIdentity"/>.</para>
    /// </summary>
    public static class BifrostMcpHttpExtensions
    {
        /// <summary>
        /// Registers the BifrostQL MCP server on the Streamable HTTP transport.
        /// <paramref name="authOptions"/> selects the auth posture (default
        /// <see cref="McpAuthMode.FailClosed"/>) and the write opt-in;
        /// <paramref name="endpoint"/> selects the registered GraphQL endpoint whose
        /// cached model/connection the tools execute against (null = the single
        /// registered endpoint). Call <see cref="MapBifrostMcp"/> to expose the route.
        /// </summary>
        public static IMcpServerBuilder AddBifrostMcpHttp(
            this IServiceCollection services,
            McpAuthOptions? authOptions = null,
            string? endpoint = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            var options = authOptions ?? new McpAuthOptions();
            if (options.Endpoint is not null)
                throw new ArgumentException(
                    $"{nameof(AddBifrostMcpHttp)} takes its endpoint as the {nameof(endpoint)} argument; " +
                    $"{nameof(McpAuthOptions)}.{nameof(McpAuthOptions.Endpoint)} configures the stdio adapter only.",
                    nameof(authOptions));

            // The identity guard reads the request it is serving through the accessor (the transport
            // flows each request's ExecutionContext to its handler). It does not keep the HttpContext
            // the options were built for: on a host that turns sessions back on, that would be the
            // request that opened the session.
            services.AddHttpContextAccessor();

            // Surface the startup posture once (writes/anonymous opt-ins are posture
            // changes worth logging), mirroring the stdio adapter's startup warning.
            // The endpoint is checked as the host resolves its hosted services, the first point the
            // registered endpoints are known: a misspelled or missing name aborts host startup
            // instead of failing every tool call.
            services.AddSingleton(new McpServedSurface(endpoint, options));
            services.AddHostedService(sp =>
            {
                MountAuthRequirement.RequireOneServedEndpoint(sp, endpoint, nameof(AddBifrostMcpHttp), nameof(endpoint));
                BifrostMcpAdapter.RequirePinnedProfile(sp, options, nameof(AddBifrostMcpHttp));
                return new McpHttpStartup(
                    sp, sp.GetRequiredService<ILoggerFactory>().CreateLogger<BifrostMcpAdapter>(), options, endpoint);
            });

            return services
                .AddMcpServer(server =>
                {
                    // Static metadata; the handlers (which carry the caller's identity +
                    // endpoint) are bound in ConfigureSessionOptions, where request DI is available.
                    server.ServerInfo = new Implementation
                    {
                        Name = "BifrostQL",
                        Version = typeof(BifrostMcpHttpExtensions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                    };
                    server.Capabilities = new ServerCapabilities
                    {
                        Tools = new ToolsCapability(),
                        Resources = new ResourcesCapability(),
                    };
                })
                .WithHttpTransport(http =>
                {
                    // On purpose, not by the SDK's default: no tool needs state between requests,
                    // and without a session there is none to steal or to pin to an instance.
                    http.Stateless = true;
                    // Stateless: invoked for every request, with that request's HttpContext.
                    http.ConfigureSessionOptions = (httpContext, serverOptions, ct) =>
                        ConfigureRequestAsync(httpContext, serverOptions, options, endpoint, ct);
                });
        }

        /// <summary>Maps the Streamable HTTP MCP endpoint (default <c>/mcp</c>).</summary>
        public static IEndpointConventionBuilder MapBifrostMcp(this IEndpointRouteBuilder endpoints, string pattern = "/mcp")
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            return endpoints.MapMcp(pattern);
        }

        private static async Task ConfigureRequestAsync(
            HttpContext httpContext,
            ModelContextProtocol.Server.McpServerOptions serverOptions,
            McpAuthOptions authOptions,
            string? endpoint,
            CancellationToken cancellationToken)
        {
            var requestServices = httpContext.RequestServices;
            var executor = requestServices.GetRequiredService<IQueryIntentExecutor>();
            var mutationExecutor = requestServices.GetService<IMutationIntentExecutor>();

            var identity = new McpHttpRequestIdentity(
                authOptions,
                requestServices.GetRequiredService<IHttpContextAccessor>(),
                BifrostMcpAdapter.RequirePinnedProfile(requestServices, authOptions, nameof(AddBifrostMcpHttp)));

            // Identity is deliberately NOT established here: every handler runs the guard first, so a
            // credential that does not resolve can perform nothing, and the refusal surfaces as a
            // sanitized tool error rather than as an unhandled fault of the HTTP request.
            var logger = requestServices.GetRequiredService<ILoggerFactory>().CreateLogger<BifrostMcpAdapter>();
            // Opt-in declarative tools, resolved from the configured document (null when
            // AddBifrostMcpTools was never called — the built-in surface only).
            var declarativeTools = requestServices.GetService<DeclarativeToolDocumentProvider>() is { } documents
                ? await documents.GetAsync(cancellationToken)
                : null;
            var requestScoped = BifrostMcpServerFactory.CreateRequestOptions(
                executor, endpoint, identity.Current, mutationExecutor, authOptions, logger, declarativeTools,
                identity.EstablishAsync);

            serverOptions.ServerInfo = requestScoped.ServerInfo;
            serverOptions.ServerInstructions = requestScoped.ServerInstructions;
            serverOptions.Capabilities = requestScoped.Capabilities;
            serverOptions.Handlers = requestScoped.Handlers;
        }

        /// <summary>
        /// The identity of the HTTP request being served, established before its handler runs.
        ///
        /// <para>It comes from that request's own <c>Authorization</c> header and nothing earlier: the
        /// credential must resolve to a principal now, so an expired or revoked token stops working at
        /// the next request, and a second token from the same client acts as itself. The principal is
        /// projected through the shared <see cref="IBifrostAuthContextFactory"/> in the request's own
        /// service scope.</para>
        ///
        /// <para>Every failure throws <see cref="McpIdentityException"/> — in the server
        /// factory's funnelled condition set (invariant 1), carrying a constant sanitized
        /// message. It never degrades to an empty/anonymous context.</para>
        /// </summary>
        internal sealed class McpHttpRequestIdentity
        {
            private const string ContextItemKey = "bifrost.mcp.user-context";

            private readonly McpAuthOptions _authOptions;
            private readonly IHttpContextAccessor _accessor;
            private readonly Core.Modules.BifrostProfile? _pinnedProfile;

            internal McpHttpRequestIdentity(
                McpAuthOptions authOptions, IHttpContextAccessor accessor,
                Core.Modules.BifrostProfile? pinnedProfile = null)
            {
                _authOptions = authOptions;
                _accessor = accessor;
                _pinnedProfile = pinnedProfile;
            }

            /// <summary>
            /// Validates the caller and stashes the freshly projected user context on the
            /// CURRENT request. Runs before every handler; throws (fail closed) rather than
            /// yielding a weaker identity.
            /// </summary>
            internal async ValueTask EstablishAsync(CancellationToken cancellationToken)
            {
                var httpContext = _accessor.HttpContext
                    ?? throw new McpIdentityException();

                var header = httpContext.Request.Headers.Authorization.ToString();
                var principal = await BifrostMcpAdapter
                    .ResolveBearerPrincipalAsync(_authOptions, header, cancellationToken)
                    .ConfigureAwait(false);

                // No principal, no service: under FailClosed/Bearer a caller who establishes no
                // identity is refused, never served with an empty user context — an empty context
                // only guards tables that carry tenant metadata. Anonymous access is reachable
                // only through the explicit AnonymousDev opt-in.
                if (principal is null && _authOptions.Mode != McpAuthMode.AnonymousDev)
                    throw new McpIdentityException();

                var factory = BifrostAuthContextFactory.Resolve(httpContext);
                var carrier = new DefaultHttpContext
                {
                    RequestServices = httpContext.RequestServices,
                };
                if (principal is not null)
                    carrier.User = principal;

                // An unmapped OIDC issuer throws UnmappedOidcIssuerException here; it is in
                // the same funnelled set and is sanitized onto the wire, never swallowed.
                // A server-pinned profile (McpAuthOptions.Profile) is stamped here, per request;
                // the client's X-BifrostQL-Profile / ?profile= are never read on this mount.
                httpContext.Items[ContextItemKey] = BifrostMcpAdapter.StampPinnedProfile(_pinnedProfile, principal,
                    BifrostMcpAdapter.NormalizeProjection(await factory.CreateUserContextAsync(
                        carrier, carrier.RequestServices, cancellationToken).ConfigureAwait(false)));
            }

            /// <summary>
            /// The context <see cref="EstablishAsync"/> established for THIS request. A
            /// missing entry means the guard did not run for this request, which is a
            /// fail-closed condition, never a reason to fall back to an empty context.
            /// </summary>
            internal IDictionary<string, object?> Current()
                => _accessor.HttpContext?.Items.TryGetValue(ContextItemKey, out var value) == true
                    && value is IDictionary<string, object?> context
                    ? UserContexts.Copy(context)
                    : throw new McpIdentityException();
        }

        /// <summary>
        /// At host start: logs the MCP HTTP front-door posture, and builds the tool surface a request
        /// would, so a surface no request could get (a duplicate or built-in tool name, more tools
        /// than the hard cap) stops the host instead of failing every request.
        /// </summary>
        private sealed class McpHttpStartup : IHostedService
        {
            private readonly IServiceProvider _services;
            private readonly ILogger _logger;
            private readonly McpAuthOptions _options;
            private readonly string? _endpoint;

            public McpHttpStartup(IServiceProvider services, ILogger logger, McpAuthOptions options, string? endpoint)
            {
                _services = services;
                _logger = logger;
                _options = options;
                _endpoint = endpoint;
            }

            public async Task StartAsync(CancellationToken cancellationToken)
            {
                BifrostMcpAdapter.LogStartupAuthPosture(_logger, _options);
                var declarativeTools = _services.GetService<DeclarativeToolDocumentProvider>() is { } documents
                    ? await documents.GetAsync(cancellationToken)
                    : null;
                BifrostMcpServerFactory.CreateServerOptions(
                    _services.GetRequiredService<IQueryIntentExecutor>(),
                    _endpoint,
                    mutationExecutor: _services.GetService<IMutationIntentExecutor>(),
                    enableWrites: _options.EnableWrites,
                    toolPolicy: _options.ToolPolicy,
                    logger: _logger,
                    declarativeTools: declarativeTools);
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
