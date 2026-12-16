using BifrostQL.Core.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// How a request's caller projected through the shared <see cref="IBifrostAuthContextFactory"/>.
    /// </summary>
    internal enum BifrostIdentityOutcome
    {
        /// <summary>
        /// No usable Bifrost identity: the request is unauthenticated, or the principal projected
        /// to an EMPTY user context. The empty projection is the factory's fail-closed signal — a
        /// subject-less principal, or one whose claims map to nothing — and is deliberately NOT
        /// distinguished from anonymous here, because no gate may treat it as an identity.
        /// </summary>
        Anonymous,

        /// <summary>
        /// The projection FAULTED: a token from an OIDC issuer this deployment registered no claim
        /// mapper for, or a malformed principal. Never authorized, and never allowed to escape to
        /// the host as an unhandled fault (.claude/rules/protocol-adapter-security.md invariant 1).
        /// </summary>
        Unprojectable,

        /// <summary>The caller carries a real, non-empty Bifrost user context.</summary>
        Projected,

        /// <summary>
        /// The projection could not finish because the server's own infrastructure failed under it:
        /// the database the <c>user-context-function</c> or the grant resolver reads was unreachable,
        /// its connection pool was exhausted, a pooled connection had been killed, or a call timed
        /// out (<see cref="BifrostIdentityGate.IsInfrastructureFault"/>). Nothing is known about the
        /// caller, so it is never authorized; but nothing was decided against the caller either, so
        /// it is never answered as a refused identity. Every HTTP surface answers it 503 with
        /// <c>Retry-After</c> (<see cref="BifrostIdentityGate.WriteUnavailableHeaders"/>), and the
        /// fault is logged as a server fault at Error.
        /// </summary>
        Unavailable,
    }

    /// <summary>The outcome of <see cref="BifrostIdentityGate.ProjectAsync(HttpContext)"/> and the
    /// context it yields: empty for every outcome but <see cref="BifrostIdentityOutcome.Projected"/>.</summary>
    internal readonly record struct BifrostIdentityProjection(
        BifrostIdentityOutcome Outcome, IDictionary<string, object?> UserContext);

    /// <summary>
    /// The one identity projection every HTTP surface in this assembly runs its callers
    /// through (M13) — the GraphQL mount (<see cref="BifrostHttpMiddleware"/>), the
    /// protocol-frontend mount (<see cref="BifrostFrontendMiddleware"/>), the binary
    /// WebSocket mount (<see cref="BifrostBinaryMiddleware"/>), the chat mount
    /// (<see cref="BifrostChatMiddleware"/>) and the workflow sidecar helper
    /// (<see cref="HttpContextWorkflowExtensions"/>). Hand-rolled copies of this projection
    /// drifted: saved-objects caught the projection fault and answered 401 while
    /// app-metadata let it escape to the host as a 500, and the GraphQL mount caught only
    /// <c>UnmappedOidcIssuerException</c> while a subject-less principal escaped as
    /// <c>InvalidOperationException</c>. Two copies of one security decision drift; one
    /// copy cannot. Non-HTTP protocol adapters (LDAP/RESP/pgwire/S3/OData/Feeds/Prometheus/
    /// gRPC) project their own carrier types through the same factory under their own
    /// per-adapter funnels.
    /// </summary>
    internal static class BifrostIdentityGate
    {
        /// <summary>
        /// Projects <paramref name="context"/>'s caller through the SHARED
        /// <see cref="IBifrostAuthContextFactory"/> — never a second identity rule — and fails
        /// closed. The projection's <c>UserContext</c> is the projected context for
        /// <see cref="BifrostIdentityOutcome.Projected"/> and an empty dictionary otherwise, so a
        /// caller that ignores the outcome still cannot read an identity out of a refused request.
        /// Asynchronous because the default factory awaits the host's grant resolver here; it
        /// runs only on the requests a mount actually serves, never on health or static routes.
        /// Nothing is memoized: every call projects afresh and gets its own copy, so a grant
        /// revoked between two calls takes effect on the next one.
        /// </summary>
        internal static ValueTask<BifrostIdentityProjection> ProjectAsync(HttpContext context)
            => ProjectAsync(context, context.RequestServices);

        /// <summary>
        /// <see cref="ProjectAsync(HttpContext)"/> with the factory and the default factory's
        /// scoped services (grant resolver) taken from <paramref name="services"/>: the binary
        /// transport passes each message's own scope, and <see cref="PolicyGateAccessor"/> the
        /// scope it was resolved from.
        /// </summary>
        internal static async ValueTask<BifrostIdentityProjection> ProjectAsync(
            HttpContext context, IServiceProvider? services)
        {
            if (!(context.User?.Identity?.IsAuthenticated ?? false))
                return new(BifrostIdentityOutcome.Anonymous, new Dictionary<string, object?>());

            IDictionary<string, object?> projected;
            try
            {
                // Normalised once, here: a host factory may return an ordinal dictionary, and the
                // surfaces that read the context directly must agree with the ones that copy it.
                // Keys differing only in case throw inside this try and are refused like any
                // other unprojectable identity.
                projected = UserContexts.Copy(await BifrostAuthContextFactory.Resolve(services).CreateUserContextAsync(
                    context, services, context.RequestAborted));
            }
            catch (Exception ex)
            {
                var logger = context.RequestServices?.GetService<ILoggerFactory>()
                    ?.CreateLogger(typeof(BifrostIdentityGate));
                if (IsInfrastructureFault(ex, context.RequestAborted))
                {
                    // The database (or whatever the factory reads) failed, not the caller's
                    // credential. Still fail closed, but as the server's fault: a 503 the client may
                    // retry, never the 403 that tells it its sign-in is refused for good.
                    logger?.LogError(ex,
                        "Caller identity could not be projected because a server dependency failed; answering 503.");
                    return new(BifrostIdentityOutcome.Unavailable, new Dictionary<string, object?>());
                }
                // Unmapped issuer / malformed principal / no person. Fail closed, and answer from
                // the middleware rather than letting the fault reach the host. The wire gets a
                // constant 403; the diagnosable detail (issuer, missing claim) goes ONLY to
                // the server log, so a refused identity is never silent server-side.
                logger?.LogWarning(ex, "Caller identity could not be projected; refusing the request.");
                return new(BifrostIdentityOutcome.Unprojectable, new Dictionary<string, object?>());
            }

            return projected.Count == 0
                ? new(BifrostIdentityOutcome.Anonymous, new Dictionary<string, object?>())
                : new(BifrostIdentityOutcome.Projected, projected);
        }

        /// <summary>
        /// The one refusal rule for an HTTP surface with a <c>RequireAuth</c> switch: a projection
        /// fault is always refused (opting out of authentication is not opting into a broken
        /// credential), and when auth is required anything short of a real, non-empty identity is
        /// refused too. An authenticated principal that projects to an empty context is
        /// <see cref="BifrostIdentityOutcome.Anonymous"/>, not an identity (invariant 12).
        /// </summary>
        internal static bool Refuses(BifrostIdentityOutcome outcome, bool requireAuth) =>
            outcome is BifrostIdentityOutcome.Unprojectable or BifrostIdentityOutcome.Unavailable
            || (requireAuth && outcome != BifrostIdentityOutcome.Projected);

        /// <summary>The one wire text for <see cref="BifrostIdentityOutcome.Unavailable"/>.</summary>
        internal const string UnavailableMessage =
            "The server could not check who you are because a service it depends on is unavailable. Try again shortly.";

        /// <summary>Seconds a client is asked to wait before retrying an unavailable projection.</summary>
        internal const int UnavailableRetryAfterSeconds = 5;

        /// <summary>
        /// Sets the 503 status and <c>Retry-After</c> header every HTTP surface answers
        /// <see cref="BifrostIdentityOutcome.Unavailable"/> with. The surface writes its own body.
        /// </summary>
        internal static void WriteUnavailableHeaders(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = UnavailableRetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// True when <paramref name="ex"/> says the server's infrastructure failed under the
        /// projection rather than that the caller's identity cannot be mapped, anywhere in the
        /// exception chain (wrappers such as the user-context function's server fault keep the
        /// driver error as their inner exception): a driver error that is about the connection or
        /// the server's state rather than the statement (<see cref="IsInfrastructureDbFault"/>: an
        /// unreachable database, a killed pooled connection, an exhausted pool, a statement or lock
        /// timeout), a <see cref="TimeoutException"/>, a
        /// <see cref="System.Net.Sockets.SocketException"/>, or a cancellation the client did not
        /// ask for. Read from types and driver codes, never from message text. A request whose own
        /// token is cancelled is never an infrastructure fault: its driver error is the client
        /// leaving.
        /// <para>A refusal the identity rules themselves make (an unmapped issuer, a principal with
        /// no subject, a function that answered no person, a function result that breaks the
        /// contract, keys that differ only in case) stays <see cref="BifrostIdentityOutcome.Unprojectable"/>,
        /// and so does a statement the database refused (a function that raises on purpose, a
        /// missing function, a bad cast): retrying it changes nothing.</para>
        /// </summary>
        internal static bool IsInfrastructureFault(Exception ex, CancellationToken requestAborted)
        {
            if (requestAborted.IsCancellationRequested)
                return false;
            var pending = new Stack<Exception>();
            pending.Push(ex);
            var seen = 0;
            while (pending.Count > 0 && seen++ < 32)
            {
                var current = pending.Pop();
                switch (current)
                {
                    case UserContextRefusedException:
                        return false;
                    case System.Data.Common.DbException db:
                        return IsInfrastructureDbFault(db);
                    case TimeoutException:
                    case System.Net.Sockets.SocketException:
                    case OperationCanceledException:
                        return true;
                    case AggregateException aggregate:
                        foreach (var inner in aggregate.InnerExceptions)
                            pending.Push(inner);
                        continue;
                }
                if (current.InnerException is { } next)
                    pending.Push(next);
            }
            return false;
        }

        /// <summary>
        /// Whether a driver error is about the connection or the server's state, not the statement:
        /// the driver says it is transient (<see cref="System.Data.Common.DbException.IsTransient"/>:
        /// Npgsql and MySqlConnector set it for connection failures, pool timeouts, deadlocks), or
        /// its SQLSTATE class is <c>08</c> (connection exception), <c>53</c> (insufficient
        /// resources), <c>57</c> (operator intervention: a terminated backend, a statement timeout)
        /// or <c>58</c> (system error), or it is a lock or serialization failure (<c>40001</c>,
        /// <c>40P01</c>, <c>55P03</c>), or it has no SQLSTATE and was caused by a timeout or a
        /// socket, stream or OS-level failure (SQL Server's network and timeout errors).
        /// </summary>
        private static bool IsInfrastructureDbFault(System.Data.Common.DbException db)
        {
            if (db.IsTransient)
                return true;
            if (db.SqlState is { Length: 5 } state)
                return state.StartsWith("08", StringComparison.Ordinal)
                    || state.StartsWith("53", StringComparison.Ordinal)
                    || state.StartsWith("57", StringComparison.Ordinal)
                    || state.StartsWith("58", StringComparison.Ordinal)
                    || state is "40001" or "40P01" or "55P03";
            for (var inner = db.InnerException; inner != null; inner = inner.InnerException)
            {
                if (inner is TimeoutException or System.Net.Sockets.SocketException or System.IO.IOException
                    or System.ComponentModel.Win32Exception)
                    return true;
            }
            return false;
        }
    }
}
