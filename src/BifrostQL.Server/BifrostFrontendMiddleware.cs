using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server
{
    /// <summary>
    /// ASP.NET Core middleware that dispatches requests to a registered IProtocolFrontend.
    /// Routes by matching the request's Content-Type header to a frontend's ContentType.
    /// Falls through to the next middleware if no frontend matches.
    ///
    /// <para>The mount lives in its own <c>Map</c> branch, so the per-endpoint gate
    /// <c>UseBifrostEndpoints</c> installs INSIDE the GraphQL branch never covers it: this
    /// middleware runs its own fail-closed identity gate, through the shared
    /// <see cref="BifrostIdentityGate"/>, before the request body is read.</para>
    /// </summary>
    public sealed class BifrostFrontendMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IProtocolFrontend _frontend;
        private readonly IBifrostEngine _engine;
        private readonly string _endpointPath;

        /// <summary>
        /// Whether this mount requires an authenticated caller. Resolved from the endpoint whose
        /// schema the mount serves (see <see cref="FrontendExtensions.UseBifrostFrontend"/>) so
        /// transport and endpoint cannot state different postures, and a REQUIRED constructor
        /// argument rather than a defaulted one: a construction site that has not thought about
        /// posture must not be able to inherit "anonymous" by omission.
        /// </summary>
        private readonly bool _requireAuthenticatedIdentity;

        public BifrostFrontendMiddleware(
            RequestDelegate next,
            IProtocolFrontend frontend,
            IBifrostEngine engine,
            string endpointPath,
            bool requireAuthenticatedIdentity)
        {
            _next = next;
            _frontend = frontend ?? throw new ArgumentNullException(nameof(frontend));
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _endpointPath = endpointPath ?? throw new ArgumentNullException(nameof(endpointPath));
            _requireAuthenticatedIdentity = requireAuthenticatedIdentity;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (!IsMatch(context.Request))
            {
                await _next(context);
                return;
            }

            // Fail-closed identity gate, BEFORE the body is read and before the engine is
            // reached. Projecting the caller with CreateUserContext alone is NOT a gate: an
            // unauthenticated caller projects to an EMPTY user context, which only scopes away
            // tables that DECLARE tenant metadata — every other table stayed readable by a
            // caller who presented nothing. The refusal states only that authentication failed:
            // it does not vary with what exists behind the mount, and carries no exception text
            // (.claude/rules/protocol-adapter-security.md invariant 3).
            var (outcome, identityContext) = await BifrostIdentityGate.ProjectAsync(context);
            if (outcome == BifrostIdentityOutcome.Unavailable)
            {
                BifrostIdentityGate.WriteUnavailableHeaders(context);
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    BifrostIdentityGate.UnavailableMessage);
                return;
            }
            if (outcome == BifrostIdentityOutcome.Unprojectable)
            {
                // Token from an OIDC issuer this deployment mapped nothing for, or a
                // malformed principal (e.g. no subject claim). Answered here, never allowed
                // to escape to the host, and never a degraded identity — the same handling
                // as the GraphQL sibling (BifrostHttpMiddleware) and the chat mount.
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden,
                    "The caller identity is not accepted by this deployment.");
                return;
            }
            if (outcome == BifrostIdentityOutcome.Anonymous && _requireAuthenticatedIdentity)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized,
                    "Authentication is required.");
                return;
            }

            // The Idempotency-Key header, read as the GraphQL HTTP mount reads it: one value or
            // none, carried to the engine's single operation-id slot (OperationIdConfig.Carry).
            if (!OperationIdHeader.TryRead(context.Request, out var operationId))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, OperationIdHeader.MultipleValuesMessage);
                return;
            }

            // The same funnel covers the body parse: a malformed body maps to a 400 with a
            // GraphQL-shaped error, never an exception escaping to the host (M13).
            BifrostRequest? bifrostRequest;
            try
            {
                bifrostRequest = await _frontend.ParseAsync(context.Request.Body, context.RequestAborted);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge,
                    BifrostHttpMiddleware.BodyTooLargeMessage);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The request body could not be parsed.");
                return;
            }
            if (bifrostRequest == null)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The request body could not be parsed.");
                return;
            }

            // Enrich the parsed request with HTTP context. Whatever user context the
            // frontend parsed from the request wire rides SEPARATELY as WireContext:
            // the engine merges it after model resolution (WireContextMerger), because
            // which keys are identity-owned — and so can never be wire-supplied —
            // depends on model metadata (a configured tenant-context-key).
            bifrostRequest = new BifrostRequest
            {
                Query = bifrostRequest.Query,
                OperationName = bifrostRequest.OperationName,
                Variables = bifrostRequest.Variables,
                Extensions = bifrostRequest.Extensions,
                // The gate above already projected the caller through the shared factory; reusing
                // its result keeps one projection per request and makes a second, drifting
                // identity rule impossible here.
                UserContext = identityContext,
                WireContext = bifrostRequest.UserContext,
                OperationId = operationId,
                RequestServices = context.RequestServices,
                CancellationToken = context.RequestAborted,
            };

            var result = await _engine.ExecuteAsync(bifrostRequest, _endpointPath);

            context.Response.ContentType = _frontend.ResponseContentType;
            context.Response.StatusCode = 200;
            await _frontend.SerializeAsync(context.Response.Body, result, context.RequestAborted);
        }

        /// <summary>
        /// The one error writer for this mount's funnel: a GraphQL-shaped
        /// <c>{"errors":[...]}</c> body (through the frontend's own serializer, so the wire
        /// format stays the frontend's) under a condition-mapped status, carrying only the
        /// generic message — never exception text
        /// (.claude/rules/protocol-adapter-security.md invariant 3).
        /// </summary>
        private async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
        {
            context.Response.ContentType = _frontend.ResponseContentType;
            context.Response.StatusCode = statusCode;
            var result = new BifrostResult
            {
                Errors = new[] { new BifrostResultError { Message = message } },
            };
            await _frontend.SerializeAsync(context.Response.Body, result, context.RequestAborted);
        }

        private bool IsMatch(HttpRequest request)
        {
            return string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
                && request.ContentType != null
                && request.ContentType.Contains(_frontend.ContentType, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Extension methods for registering protocol frontends in the ASP.NET Core pipeline.
    /// </summary>
    public static class FrontendExtensions
    {
        /// <summary>
        /// Maps a protocol frontend to a specific endpoint path.
        /// The frontend handles parsing and serialization; the BifrostEngine handles execution.
        /// </summary>
        /// <param name="app">The application builder.</param>
        /// <param name="path">The URL path to map (e.g., "/graphql").</param>
        /// <param name="frontend">The protocol frontend to handle requests at this path.</param>
        /// <param name="requireAuthentication">
        /// Overrides the auth requirement this mount inherits from the GraphQL endpoint it serves.
        /// Leave null (the default) so the two can never drift; set it only to state a posture the
        /// endpoint configuration cannot express.
        /// </param>
        /// <returns>The application builder for chaining.</returns>
        public static IApplicationBuilder UseBifrostFrontend(
            this IApplicationBuilder app,
            string path,
            IProtocolFrontend frontend,
            bool? requireAuthentication = null)
        {
            var engine = app.ApplicationServices.GetRequiredService<IBifrostEngine>();
            // The mount path is the endpoint key: on a multi-endpoint host a path that names no
            // endpoint has no target, so refuse here instead of failing every request.
            MountAuthRequirement.RequireServedOrSoleEndpoint(app.ApplicationServices, path, nameof(UseBifrostFrontend));
            var requiresAuth = requireAuthentication
                ?? MountAuthRequirement.Resolve(app.ApplicationServices, path);
            app.Map(path, branch =>
                branch.UseMiddleware<BifrostFrontendMiddleware>(frontend, engine, path, requiresAuth));
            return app;
        }

        /// <summary>
        /// Maps the default GraphQL frontend to a specific endpoint path.
        /// Convenience method that creates a GraphQLFrontend from the registered IGraphQLSerializer.
        /// </summary>
        /// <param name="app">The application builder.</param>
        /// <param name="path">The URL path to map (e.g., "/graphql").</param>
        /// <param name="requireAuthentication">
        /// Overrides the auth requirement inherited from the served endpoint; see
        /// <see cref="UseBifrostFrontend"/>.
        /// </param>
        /// <returns>The application builder for chaining.</returns>
        public static IApplicationBuilder UseBifrostGraphQL(
            this IApplicationBuilder app,
            string path = "/graphql",
            bool? requireAuthentication = null)
        {
            var serializer = app.ApplicationServices.GetRequiredService<GraphQL.IGraphQLSerializer>();
            var frontend = new GraphQLFrontend(serializer);
            return app.UseBifrostFrontend(path, frontend, requireAuthentication);
        }

        /// <summary>
        /// Registers the BifrostEngine and its dependencies in the DI container.
        /// Call during service configuration, before UseBifrostFrontend.
        /// </summary>
        public static IServiceCollection AddBifrostEngine(this IServiceCollection services)
        {
            services.AddSingleton<IBifrostEngine>(sp =>
            {
                var documentExecuter = sp.GetRequiredService<GraphQL.IDocumentExecuter>();
                var pathCache = sp.GetRequiredService<PathCache<Inputs>>();
                return new BifrostEngine(documentExecuter, pathCache);
            });
            return services;
        }
    }
}
