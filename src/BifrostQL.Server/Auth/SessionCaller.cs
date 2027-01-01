using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Auth.ApiTokens;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// The caller of an endpoint that only a signed-in browser session may use: minting an API
    /// token, connecting or disconnecting a provider. A request that carries an
    /// <c>Authorization</c> header is not a session (an API token, a third-party app's bearer token
    /// or Basic credentials must never mint credentials or connect accounts), and neither is a
    /// principal an API token authenticated. A <c>POST</c> must send JSON, which a cross-site form
    /// cannot do without a preflight this host does not grant (the CSRF guard every BifrostQL
    /// session POST uses).
    /// </summary>
    internal static class SessionCaller
    {
        /// <summary>
        /// What a read-only person is told. <see cref="ReadOnlyCaller.Message"/> is written for an
        /// API token, which never gets this far; the code is the same.
        /// </summary>
        internal const string ReadOnlyMessage = "Your sign-in can only read, so it cannot do this.";

        /// <summary>
        /// The caller's projected user context, or null after writing the refusal: 401 without a
        /// session, 403 for an identity that does not project, 415 for a non-JSON POST, and 403
        /// <c>TOKEN_READ_ONLY</c> for a read-only caller when <paramref name="writes"/>.
        /// </summary>
        internal static async Task<IDictionary<string, object?>?> RequireAsync(HttpContext context, bool writes)
        {
            if (HttpMethods.IsPost(context.Request.Method) && !context.Request.HasJsonContentType())
            {
                await WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, "Send the request as application/json.", null);
                return null;
            }
            if (context.Request.Headers.ContainsKey("Authorization")
                || ApiTokenClaims.IsApiToken(context.User)
                || context.User?.Identity?.IsAuthenticated != true)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Sign in to do this.", null);
                return null;
            }
            // A host bearer scheme may read its token from somewhere other than the header (a query
            // string, a cookie). A request that authenticates under it is an API caller, not a session.
            var schemes = context.RequestServices.GetService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>();
            if (schemes is not null && await schemes.GetSchemeAsync(JwtBearerSettings.Scheme) is not null
                && (await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.AuthenticateAsync(context, JwtBearerSettings.Scheme)).Succeeded)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Sign in to do this.", null);
                return null;
            }
            var (outcome, userContext) = await BifrostIdentityGate.ProjectAsync(context);
            if (outcome == BifrostIdentityOutcome.Unavailable)
            {
                BifrostIdentityGate.WriteUnavailableHeaders(context);
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, BifrostIdentityGate.UnavailableMessage, null);
                return null;
            }
            if (outcome != BifrostIdentityOutcome.Projected)
            {
                await WriteErrorAsync(context,
                    outcome == BifrostIdentityOutcome.Unprojectable ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized,
                    "Sign in to do this.", null);
                return null;
            }
            if (writes && ReadOnlyCaller.IsReadOnly(userContext))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, ReadOnlyMessage, ReadOnlyCaller.Code);
                return null;
            }
            return userContext;
        }

        /// <summary>
        /// Answers a refused write with its own sentence and code: 403 when the caller may not make it,
        /// 500 when the server's encryption keys are unavailable, and 400 otherwise.
        /// </summary>
        internal static Task WriteRefusalAsync(HttpContext context, BifrostExecutionError error)
            => WriteErrorAsync(context,
                error.ErrorCode == BifrostExecutionError.AccessDeniedCode ? StatusCodes.Status403Forbidden
                    : DataKeyUnavailable.Is(error) ? StatusCodes.Status500InternalServerError
                    : StatusCodes.Status400BadRequest,
                error.Message, error.ErrorCode);

        /// <summary>Writes <c>{"error": message, "code": code}</c> with <paramref name="status"/>.</summary>
        internal static async Task WriteErrorAsync(HttpContext context, int status, string message, string? code)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            var body = code is null
                ? JsonSerializer.Serialize(new { error = message })
                : JsonSerializer.Serialize(new { error = message, code });
            await context.Response.WriteAsync(body, context.RequestAborted);
        }
    }
}
