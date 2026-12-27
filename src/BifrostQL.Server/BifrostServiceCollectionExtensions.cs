using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server
{
    /// <summary>
    /// Core AddBifrostQL/UseBifrostQL registration skeleton for a single-database host.
    /// Related extension groups live in sibling partial files:
    /// <see cref="BifrostServiceCollectionExtensions"/>.Info.cs (info/app-metadata endpoints),
    /// .Auth.cs (local auth, OIDC claim mappers), .Endpoints.cs (multi-database endpoints,
    /// binary transport), and .Transformers.cs (built-in transformer composition helpers).
    /// </summary>
    public static partial class BifrostServiceCollectionExtensions
    {
        /// <summary>
        /// Registers BifrostQL for a host: <paramref name="optionSetter"/> names the configuration
        /// section, auth, modules and protocol adapters on <see cref="BifrostSetupOptions"/>. Pair it with
        /// <see cref="UseBifrostQL(IApplicationBuilder)"/> to mount the endpoint.
        /// </summary>
        public static IServiceCollection AddBifrostQL(this IServiceCollection services, Action<BifrostSetupOptions> optionSetter)
        {
            var options = new BifrostSetupOptions();
            optionSetter(options);
            options.ConfigureServices(services);
            return services;
        }

        /// <summary>
        /// Mounts the GraphQL endpoint and playground with the login gate covering every route
        /// (<see cref="BifrostAuthGateScope.AllRoutes"/>). Requires <c>AddBifrostQL</c>.
        /// </summary>
        public static IApplicationBuilder UseBifrostQL(this IApplicationBuilder app)
            => app.UseBifrostQL(BifrostAuthGateScope.AllRoutes);

        /// <summary>
        /// Mounts the GraphQL endpoint and playground. With auth enabled,
        /// <paramref name="gateScope"/> decides which requests the login gate
        /// (<see cref="UIAuthMiddleware.UseUiAuth(IApplicationBuilder)"/>) covers:
        /// <see cref="BifrostAuthGateScope.AllRoutes"/> (the default) gates every request that
        /// reaches this point in the pipeline, the host's own routes included;
        /// <see cref="BifrostAuthGateScope.BifrostRoutes"/> gates only the GraphQL endpoint and
        /// the playground, so the host's other routes keep whatever authorization they declare.
        /// Choosing <c>BifrostRoutes</c> widens what an anonymous caller reaches: every host route
        /// must then carry its own authorization. With auth enabled and <c>JwtSettings</c> bound, it
        /// also maps the OIDC login's sign-out route, <c>POST {JwtSettings:SignOutPath}</c> (default
        /// <c>/auth/logout</c>), ahead of the login gate.
        /// </summary>
        public static IApplicationBuilder UseBifrostQL(this IApplicationBuilder app, BifrostAuthGateScope gateScope)
        {
            var options = app.ApplicationServices.GetService<BifrostSetupOptions>();
            if (options == null) throw new InvalidOperationException("BifrostSetupOptions not configured. Call AddBifrostQL before UseBifrostQL");
            var useAuth = options.IsUsingAuth;
            var endpointPath = options.EndpointPath;
            var playgroundPath = options.PlaygroundPath;
            var gateAllRoutes = gateScope == BifrostAuthGateScope.AllRoutes;

            app.IfFluent(useAuth, a => a.UseAuthentication().UseCookiePolicy());
            // The OIDC login's sign-out route sits ahead of the login gate: an expired session can
            // still sign out, and is never sent to the provider's login first.
            if (useAuth)
                BifrostQL.Server.Auth.OidcSignOutEndpoint.MapIfConfigured(app);
            // The OData section mounts its endpoint here, ahead of the login gate: OData answers its
            // own 401 and reads Basic credentials, which the gate would refuse before OData saw them.
            if (app.ApplicationServices.GetService<OData.ODataOptions>() is { FromConfigurationSection: true })
                OData.ODataApplicationBuilderExtensions.UseBifrostOData(app);
            // Inbound hooks (a root `Hooks` section) sit ahead of the login gate too: each route
            // declares its own authentication, and a provider or a link holder has no session.
            BifrostQL.Server.Hooks.HooksEndpoint.MapIfConfigured(app, useAuth);
            // Direct file transfers carry their permission in the address, so they pass no login gate.
            BifrostQL.Server.Transfers.DirectTransferMiddleware.Map(app);
            // A link's page (a GET or HEAD under `link-paths`) is never cached and never sent on as
            // a referrer: its URL carries the link value. With auth on it passes the login gate.
            app.Use(async (context, next) =>
            {
                // Only a request with no sign-in is a link page's visitor; a signed-in one needs no
                // pass, and skipping it keeps the model load off signed-in traffic.
                if (!(context.User?.Identity?.IsAuthenticated ?? false)
                    && await LinkAdmission.IsLinkPageAsync(context, endpointPath, playgroundPath))
                {
                    context.Items[LinkPageItemKey] = true;
                    LinkAdmission.AddResponseHeaders(context);
                }
                await next(context);
            });
            app.IfFluent(useAuth && gateAllRoutes, a => a.UseUiAuth(async context =>
            {
                if (context.Items.ContainsKey(LinkPageItemKey))
                    return true;
                if (!IsEndpointPath(context, endpointPath))
                    return false;
                return await AdmitLinkGraphQlAsync(context, endpointPath);
            }));
            // Session endpoints the root sections turn on. Each refuses anything but a signed-in
            // session itself, so they hold whichever gate scope the host chose.
            if (useAuth && app.ApplicationServices.GetService<BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings>() is { } apiTokens)
                BifrostQL.Server.Auth.ApiTokens.ApiTokenEndpoint.Map(app, apiTokens);
            if (useAuth && app.ApplicationServices.GetService<Connectors.ConnectorSettings>() is { } connectors)
                Connectors.ConnectorEndpoints.Map(app, connectors);
            // BifrostRoutes: the playground keeps the interactive login redirect, matched on its
            // exact path (it defaults to "/", which a prefix match would turn into every route).
            app.IfFluent(useAuth && !gateAllRoutes, a => a.UseWhen(
                context => string.Equals(context.Request.Path.Value?.TrimEnd('/'), playgroundPath.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase),
                branch => branch.UseUiAuth()));
            app.Map(endpointPath, branch =>
            {
                if (useAuth && !gateAllRoutes)
                    branch.UseUiAuth(context => AdmitLinkGraphQlAsync(context, endpointPath));
                branch.UseMiddleware<BifrostHttpMiddleware>();
            });
            app.UseGraphQLGraphiQL(playgroundPath,
                new GraphQL.Server.Ui.GraphiQL.GraphiQLOptions
                {
                    GraphQLEndPoint = endpointPath,
                    SubscriptionsEndPoint = endpointPath,
                    RequestCredentials = GraphQL.Server.Ui.GraphiQL.RequestCredentials.SameOrigin,
                });
            return app;
        }

        private const string LinkPageItemKey = "bifrost.link-page";

        /// <summary>Whether the request addresses the GraphQL endpoint itself (not a path under it).</summary>
        private static bool IsEndpointPath(HttpContext context, string endpointPath)
            => string.Equals((context.Request.PathBase + context.Request.Path).Value?.TrimEnd('/'),
                endpointPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The login gate's answer for an anonymous request at the GraphQL endpoint: let it through
        /// as a possible link read when the model has link objects and the address has permits
        /// left (null: answered 429), else apply the gate. What it may read is decided by the
        /// middleware and the read funnel (<see cref="BifrostQL.Core.Auth.LinkRead"/>).
        /// </summary>
        private static async Task<bool?> AdmitLinkGraphQlAsync(HttpContext context, string endpointPath)
        {
            if (!await LinkAdmission.IsLinkGraphQlRequestAsync(context, endpointPath))
                return false;
            if (!LinkAdmission.TryAdmitRate(context))
                return null;
            context.Items[LinkAdmission.GraphQlItemKey] = true;
            return true;
        }

        public static FluentT IfFluent<FluentT, ResultT>(this FluentT fluent, bool check, Func<FluentT, ResultT> doConfig)
            where ResultT : FluentT
        {
            if (!check) return fluent;
            return doConfig(fluent);
        }
    }
}

namespace BifrostQL.Server
{
    /// <summary>Which requests <c>UseBifrostQL</c>'s login gate covers when auth is enabled.</summary>
    public enum BifrostAuthGateScope
    {
        /// <summary>Every request that reaches <c>UseBifrostQL</c> in the pipeline (the default).</summary>
        AllRoutes,

        /// <summary>Only the GraphQL endpoint and the playground.</summary>
        BifrostRoutes,
    }
}
