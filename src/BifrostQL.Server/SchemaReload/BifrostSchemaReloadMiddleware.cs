using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.AspNetCore.Builder;

namespace BifrostQL.Server.SchemaReload
{
    /// <summary>Options for the <c>POST /_schema-reload</c> trigger.</summary>
    public sealed class BifrostSchemaReloadEndpointOptions
    {
        /// <summary>The path the trigger answers on. Default <c>/_schema-reload</c>.</summary>
        public string Path { get; set; } = "/_schema-reload";

        /// <summary>
        /// The registered GraphQL endpoint path this trigger reloads, and whose
        /// <c>policy-admin-role</c> gates it. Null selects the single registered endpoint. With
        /// several registered, mount the trigger once per endpoint, each at its own path.
        /// </summary>
        public string? GraphQlEndpoint { get; set; }
    }

    /// <summary>
    /// <c>POST /_schema-reload</c>: reloads the endpoint's schema and answers with the outcome
    /// and the served model's fingerprint. Admin only, fail closed, in this order:
    /// <list type="number">
    /// <item>Only <c>POST</c> with a JSON content type (405, 415). A browser cannot send that
    /// cross-site without a CORS preflight, the same rule the GraphQL endpoint relies on for
    /// state-changing requests; the body is never read.</item>
    /// <item>A projected identity is required whatever the endpoint's <c>DisableAuth</c> says
    /// (401), through the shared <see cref="BifrostIdentityGate"/>. A credential that cannot be
    /// projected (unmapped OIDC issuer, subject-less principal) is refused 403, as on every other
    /// mount.</item>
    /// <item>The caller must hold the served model's <c>policy-admin-role</c> (403). A model that
    /// names no admin role admits nobody. A model that cannot be loaded leaves no admin role to
    /// check, so the request is refused (503), never admitted.</item>
    /// </list>
    /// Success answers 200 <c>{"status":"reloaded","endpoint","schemaHash","changed"}</c>; a
    /// failed reload answers 503 <c>{"status":"failed","endpoint","schemaHash","error"}</c> with
    /// the hash of the model still being served; a reload a schema reset overtook answers 409
    /// <c>{"status":"superseded","endpoint","schemaHash","error"}</c>.
    /// </summary>
    internal sealed class BifrostSchemaReloadMiddleware
    {
        internal const string UnauthenticatedMessage = "Authentication is required.";
        internal const string ForbiddenMessage = "Reloading the schema needs the administrator role.";
        internal const string UnavailableMessage = "The schema is unavailable; the reload was not attempted.";
        internal const string ContentTypeMessage = "Send the request with Content-Type: application/json.";

        private readonly RequestDelegate _next;
        private readonly BifrostSchemaReloadEndpointOptions _options;

        public BifrostSchemaReloadMiddleware(RequestDelegate next, BifrostSchemaReloadEndpointOptions options)
        {
            _next = next ?? throw new ArgumentNullException(nameof(next));
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (!context.Request.Path.Equals(_options.Path, StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            if (!HttpMethods.IsPost(context.Request.Method))
            {
                context.Response.Headers.Allow = "POST";
                await WriteAsync(context, StatusCodes.Status405MethodNotAllowed, new { error = "Use POST." });
                return;
            }
            if (!IsJson(context.Request.ContentType))
            {
                await WriteAsync(context, StatusCodes.Status415UnsupportedMediaType, new { error = ContentTypeMessage });
                return;
            }

            var (outcome, userContext) = await BifrostIdentityGate.ProjectAsync(context);
            if (outcome == BifrostIdentityOutcome.Unavailable)
            {
                BifrostIdentityGate.WriteUnavailableHeaders(context);
                await WriteAsync(context, StatusCodes.Status503ServiceUnavailable,
                    new { error = BifrostIdentityGate.UnavailableMessage });
                return;
            }
            if (outcome == BifrostIdentityOutcome.Unprojectable)
            {
                // A credential this deployment cannot project (an unmapped OIDC issuer, a principal
                // with no subject) is refused the way every other mount refuses it: 403 with the one
                // wire-safe text, not 401, which would invite the client to sign in again with it.
                await WriteAsync(context, StatusCodes.Status403Forbidden,
                    new { error = BifrostIdentityRejectedException.WireMessage });
                return;
            }
            if (BifrostIdentityGate.Refuses(outcome, requireAuth: true))
            {
                await WriteAsync(context, StatusCodes.Status401Unauthorized, new { error = UnauthenticatedMessage });
                return;
            }

            var reloader = context.RequestServices.GetRequiredService<IBifrostSchemaReloader>();
            var endpoints = context.RequestServices.GetRequiredService<PathCache<Inputs>>();
            var path = BifrostSchemaReloader.ResolvePath(endpoints, _options.GraphQlEndpoint);

            IDbModel model;
            try
            {
                var inputs = await endpoints.GetValueAsync(path);
                model = inputs.TryGetValue("model", out var value) && value is IDbModel loaded
                    ? loaded
                    : throw new InvalidOperationException("The endpoint's inputs carry no model.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var error = BifrostErrorSink.ServerFault(UnavailableMessage,
                    $"The model of endpoint '{path}' could not be loaded to check the admin role for a schema reload.",
                    BifrostSchemaReloader.Site, ex);
                await WriteAsync(context, StatusCodes.Status503ServiceUnavailable, new { error = error.Message });
                return;
            }

            if (!new PolicyEvaluator().IsAdmin(PolicyEvaluator.AdminRoleOf(model), PolicyIdentity.FromUserContext(userContext)))
            {
                await WriteAsync(context, StatusCodes.Status403Forbidden, new { error = ForbiddenMessage });
                return;
            }

            var result = await reloader.ReloadAsync(path, context.RequestAborted);
            if (result.Succeeded)
                await WriteAsync(context, StatusCodes.Status200OK, new
                {
                    status = "reloaded",
                    endpoint = result.Endpoint,
                    schemaHash = result.SchemaHash,
                    changed = result.Changed,
                });
            else if (result.Superseded)
                // A reset overtook the reload: the request conflicts with a concurrent change of the
                // endpoint's settings, not a server fault, and the next request serves the reset's schema.
                await WriteAsync(context, StatusCodes.Status409Conflict, new
                {
                    status = "superseded",
                    endpoint = result.Endpoint,
                    schemaHash = result.SchemaHash,
                    error = result.Error,
                });
            else
                await WriteAsync(context, StatusCodes.Status503ServiceUnavailable, new
                {
                    status = "failed",
                    endpoint = result.Endpoint,
                    schemaHash = result.SchemaHash,
                    error = result.Error,
                });
        }

        private static bool IsJson(string? contentType)
            => contentType is not null
               && Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var parsed)
               && string.Equals(parsed.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase);

        private static async Task WriteAsync(HttpContext context, int status, object body)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(context.Response.Body, body, cancellationToken: context.RequestAborted);
        }
    }

    /// <summary>Pipeline wiring for the schema reload trigger.</summary>
    public static class BifrostSchemaReloadExtensions
    {
        /// <summary>
        /// Mounts <c>POST /_schema-reload</c>, the admin-only trigger that reloads the schema
        /// without restarting the host (see <see cref="IBifrostSchemaReloader"/>). Mount it after
        /// <c>UseBifrostQL()</c> / <c>UseBifrostEndpoints()</c>: a mount ahead of the
        /// authentication they add sees every caller as anonymous, and is refused. Refuses to
        /// mount when <see cref="BifrostSchemaReloadEndpointOptions.GraphQlEndpoint"/> cannot
        /// name one registered endpoint.
        /// </summary>
        public static IApplicationBuilder UseBifrostSchemaReload(
            this IApplicationBuilder app, Action<BifrostSchemaReloadEndpointOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(app);
            var options = new BifrostSchemaReloadEndpointOptions();
            configure?.Invoke(options);
            MountAuthRequirement.RequireOneServedEndpoint(app.ApplicationServices, options.GraphQlEndpoint,
                nameof(UseBifrostSchemaReload),
                $"{nameof(BifrostSchemaReloadEndpointOptions)}.{nameof(BifrostSchemaReloadEndpointOptions.GraphQlEndpoint)}");
            app.UseMiddleware<BifrostSchemaReloadMiddleware>(options);
            return app;
        }
    }
}
