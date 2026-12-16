using Microsoft.AspNetCore.Http;

namespace BifrostQL.Server
{
    /// <summary>
    /// Raised by <see cref="HttpContextWorkflowExtensions.GetBifrostUserContextAsync"/> when the
    /// request carries an AUTHENTICATED principal that the shared identity projection refuses
    /// (a token from an OIDC issuer this deployment has no claim mapper for, or a principal
    /// with no subject claim). The message is a constant and carries no issuer, claim or
    /// principal detail (.claude/rules/protocol-adapter-security.md invariant 3). A sidecar
    /// endpoint catches it and answers 403 — the same status the HTTP mounts answer for the
    /// same condition (invariant 9).
    /// </summary>
    public sealed class BifrostIdentityRejectedException : Exception
    {
        /// <summary>The one wire-safe message for a refused identity.</summary>
        public const string WireMessage = "The caller identity is not accepted by this deployment.";

        public BifrostIdentityRejectedException() : base(WireMessage)
        {
        }
    }

    /// <summary>
    /// Raised by <see cref="HttpContextWorkflowExtensions.GetBifrostUserContextAsync"/> when the
    /// identity projection could not finish because a server dependency failed under it: the
    /// database the <c>user-context-function</c> or the grant resolver reads was unreachable, its
    /// pool was exhausted, or the call timed out. The caller is not refused; the server could not
    /// decide. A sidecar endpoint catches it and answers 503 with <c>Retry-After</c>, the status the
    /// HTTP mounts answer for the same condition. The message is constant; the driver error is
    /// logged by the projection, never carried here.
    /// </summary>
    public sealed class BifrostIdentityUnavailableException : Exception
    {
        /// <summary>The one wire-safe message for an identity the server could not check.</summary>
        public const string WireMessage = BifrostIdentityGate.UnavailableMessage;

        public BifrostIdentityUnavailableException() : base(WireMessage)
        {
        }
    }

    /// <summary>
    /// Extensions that expose the request's resolved Bifrost user context to
    /// sidecar workflow endpoints.
    /// </summary>
    public static class HttpContextWorkflowExtensions
    {
        /// <summary>
        /// Returns the Bifrost user context for the current request — the same
        /// projection of the authenticated <c>ClaimsPrincipal</c> that the
        /// GraphQL middleware builds for a direct <c>/graphql</c> request,
        /// projected through the one shared <see cref="BifrostIdentityGate"/>
        /// (M13: every HTTP-mount projection lives there). A workflow endpoint
        /// passes this straight to <see cref="IBifrostWorkflowExecutor"/> so its
        /// operations run as the caller; identity is reused, never re-derived.
        /// An unauthenticated request yields an EMPTY context, which is not a
        /// refusal — it gates only tables declaring tenant metadata, and
        /// <see cref="IBifrostWorkflowExecutor"/> null-checks the context but
        /// never requires it to be non-empty, so an empty one reaches reads AND
        /// writes. A sidecar mounting a workflow endpoint must gate the request
        /// itself before calling this. A projection FAULT (unmapped OIDC issuer,
        /// subject-less principal) throws <see cref="BifrostIdentityRejectedException"/>:
        /// an authenticated caller Bifrost cannot identify is never served as
        /// anonymous, because an empty context is not a refusal (invariant 12)
        /// and the sidecar's own <c>IsAuthenticated</c> gate has already let the
        /// principal through. Catch it and answer 403. A projection a server dependency failed
        /// under (the database down, the pool exhausted) throws
        /// <see cref="BifrostIdentityUnavailableException"/> instead: answer that 503. Asynchronous because the
        /// projection awaits the host's grant resolver (<c>AddBifrostGrantResolver</c>).
        /// </summary>
        public static async Task<IDictionary<string, object?>> GetBifrostUserContextAsync(this HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            var (outcome, userContext) = await BifrostIdentityGate.ProjectAsync(context);
            if (outcome == BifrostIdentityOutcome.Unavailable)
                throw new BifrostIdentityUnavailableException();
            if (outcome == BifrostIdentityOutcome.Unprojectable)
                throw new BifrostIdentityRejectedException();
            return userContext;
        }
    }
}
