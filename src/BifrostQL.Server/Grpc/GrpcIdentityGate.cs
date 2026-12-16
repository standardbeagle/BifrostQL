using BifrostQL.Core.Auth;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// The ONE identity gate for the gRPC front door. Every op class on the port — the dynamic
    /// Get/List/Stream/mutation RPCs and server reflection alike — resolves its caller here, so
    /// there is no second projection that can drift into being weaker (protocol-adapter-security
    /// invariants 4, 9, 10).
    ///
    /// <para>It extracts the caller's bearer credential and projects it through the SHARED
    /// <see cref="IBifrostAuthContextFactory"/> — the same seam OData/MCP/S3 use. The adapter does
    /// NOT decide claims/identity mapping itself; it only (a) enforces a size cap on the raw
    /// <c>authorization</c> credential and (b) FAILS CLOSED before any intent or descriptor set is
    /// built when the projection is empty (missing/anonymous), throws (unmapped issuer,
    /// subject-less), or the credential is abusive. There is NO branch that proceeds with a
    /// permissive or anonymous identity. Every failure surfaces the SAME sanitized UNAUTHENTICATED
    /// — the real cause is logged server-side only (invariants 2, 3).</para>
    /// </summary>
    internal static class GrpcIdentityGate
    {
        /// <summary>
        /// The largest <c>authorization</c> credential the adapter will look at. A real bearer/JWT is
        /// well under this; the cap exists only to reject an abusive/oversized metadata value cleanly
        /// (a fixed-work fail-closed) before any projection, never an unbounded parse/alloc. It sits
        /// below Kestrel's own header-size limit so the adapter — not the host — returns the clean
        /// UNAUTHENTICATED.
        /// </summary>
        internal const int MaxAuthorizationChars = 8 * 1024;

        public static Task<IDictionary<string, object?>> ResolveIdentityAsync(
            ServerCallContext context, IBifrostAuthContextFactory authFactory, ILogger logger)
            => ResolveIdentityAsync(context.GetHttpContext(), authFactory, logger);

        /// <summary>
        /// The same gate for a request that has no <see cref="ServerCallContext"/> yet: the host's
        /// catch-all endpoint for a method or service that is not registered. Authenticating there
        /// too keeps an anonymous caller from telling a registered table RPC (UNAUTHENTICATED) from
        /// an unregistered one (UNIMPLEMENTED) — an existence oracle that needs no credential.
        /// </summary>
        public static async Task<IDictionary<string, object?>> ResolveIdentityAsync(
            HttpContext http, IBifrostAuthContextFactory authFactory, ILogger logger)
        {

            var authorizationLength = 0;
            foreach (var value in http.Request.Headers.Authorization)
                authorizationLength += value?.Length ?? 0;
            if (authorizationLength > MaxAuthorizationChars)
            {
                logger.LogWarning(
                    "gRPC authorization credential exceeded {Cap} chars ({Actual}); failing closed.",
                    MaxAuthorizationChars, authorizationLength);
                throw GrpcRequestException.Unauthenticated();
            }

            // gRPC metadata travels as HTTP/2 headers, but it is not a browser request: the
            // user-context-function's cookie: and header: arguments are NULL here.
            UserContextArgumentReader.SuppressRequestSelectors(http);
            IDictionary<string, object?> projected;
            try
            {
                projected = UserContexts.Copy(await authFactory.CreateUserContextAsync(
                    http, http.RequestServices, http.RequestAborted));
            }
            catch (Exception ex) when (BifrostIdentityGate.IsInfrastructureFault(ex, http.RequestAborted))
            {
                // The database under the projection failed, not the credential: fail closed as
                // UNAVAILABLE, which a client retries, never as UNAUTHENTICATED.
                logger.LogError(ex, "gRPC identity projection failed because a server dependency failed; failing closed.");
                throw GrpcRequestException.IdentityUnavailable();
            }
            catch (Exception ex)
            {
                // Unmapped OIDC issuer, subject-less principal, or any projection fault — fail closed.
                // The detail (issuer name, claim shape) is logged server-side only, never on the wire.
                logger.LogWarning(ex, "gRPC identity projection failed; failing closed.");
                throw GrpcRequestException.Unauthenticated();
            }

            // An empty context is the shared factory's fail-closed signal for a missing/anonymous
            // credential. Reject BEFORE building any intent — or any descriptor set — so a
            // credential-less call can never reach the executor, or reflection's schema inventory,
            // with a permissive identity. PolicyEvaluator ALLOWS a policy-less table for an empty
            // identity, so without this check reflection served the full table/column/PK/write
            // allow-list to any anonymous caller on a port whose data path was closed.
            if (projected.Count == 0)
                throw GrpcRequestException.Unauthenticated();

            return projected;
        }
    }
}
