using BifrostQL.Core.Model;

namespace BifrostQL.Server.SchemaReload
{
    /// <summary>
    /// Reloads an endpoint's schema without restarting the host. Registered by
    /// <c>AddBifrostQL</c> and <c>AddBifrostMultiDb</c>; a host that runs its own migrations can
    /// call it after they finish. The HTTP trigger (<c>UseBifrostSchemaReload</c>) and the
    /// PostgreSQL channel (<c>schema-reload-channel</c>) both call it.
    /// </summary>
    public interface IBifrostSchemaReloader
    {
        /// <summary>
        /// Reads the schema again and builds the model, metadata, profiles and GraphQL schema off
        /// to the side. Swaps them in only when every step succeeds. Requests already running
        /// finish on the model they started with; every front door uses the new model from its
        /// next request. A failed reload keeps the old model, is logged as a server fault, and is
        /// reported in the result; it never throws for a database or build failure.
        /// <para>Concurrent calls coalesce: at most one reload runs per endpoint, with at most one
        /// queued behind it. A call that arrives while one runs gets the queued reload's outcome,
        /// which starts after the running one ends, so it reads the schema as it is after the
        /// call. Reload starts are spaced by <see cref="BifrostSchemaReloadOptions.MinInterval"/>.</para>
        /// </summary>
        /// <param name="endpoint">
        /// The GraphQL endpoint path (case-insensitive). Null selects the single registered
        /// endpoint; with several registered it must be named.
        /// </param>
        /// <param name="cancellationToken">Abandons this caller's wait only, never the reload.</param>
        /// <exception cref="ArgumentException">The endpoint is unknown, or null with several registered.</exception>
        Task<SchemaReloadResult> ReloadAsync(string? endpoint = null, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// A startup check that a schema reload must pass too: a component that validates its own
    /// configuration against the model when the host starts (and refuses to start on a mismatch)
    /// registers one, so a reload that would have failed that startup check fails the same way
    /// before the swap and keeps the old model. Throw to fail the reload; the message goes to the
    /// server log only.
    /// </summary>
    internal interface ISchemaReloadCheck
    {
        Task CheckAsync(string endpoint, IDbModel model, CancellationToken cancellationToken);
    }

    /// <summary>The outcome of one schema reload.</summary>
    public sealed record SchemaReloadResult
    {
        /// <summary>True when the new model was swapped in.</summary>
        public required bool Succeeded { get; init; }

        /// <summary>The endpoint path (lowercase) that was reloaded.</summary>
        public required string Endpoint { get; init; }

        /// <summary>
        /// The fingerprint (<c>SchemaIdentity.Of</c>) of the model the endpoint serves after the
        /// attempt: the new model on success, the kept one on failure, null when none has loaded.
        /// Hosts that read the same schema report the same fingerprint.
        /// </summary>
        public string? SchemaHash { get; init; }

        /// <summary>True when the reload succeeded and the fingerprint differs from the model it replaced.</summary>
        public bool Changed { get; init; }

        /// <summary>
        /// True when a schema reset (<c>BifrostSetupOptions.ResetSchema</c>, used by the desktop UI
        /// to switch connection) landed after the reload was requested: while it ran, or before it
        /// started (it was queued behind another reload). The reset retired the settings the
        /// reload was asked under, so nothing it read was swapped in (a reload that had not started
        /// reads nothing) and the next request loads the schema under the reset's settings. Not a failure of the database or the build: it is logged at
        /// Information, and <see cref="Succeeded"/> is false because nothing was swapped in.
        /// </summary>
        public bool Superseded { get; init; }

        /// <summary>Client-safe text when the reload failed or was superseded; a failure's detail is in the server log.</summary>
        public string? Error { get; init; }
    }

    /// <summary>Tuning for schema reloads and the PostgreSQL reload channel listener.</summary>
    public sealed class BifrostSchemaReloadOptions
    {
        /// <summary>
        /// Least time between the starts of two reloads of one endpoint (default 2 seconds), so a
        /// burst of notifications cannot keep the host rebuilding. A request that arrives sooner
        /// waits for the interval, coalesced with every other request made meanwhile.
        /// </summary>
        public TimeSpan MinInterval { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>First wait before the channel listener reconnects after a lost connection (default 1 second). Doubles per failed attempt.</summary>
        public TimeSpan ReconnectInitialDelay { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>Longest wait between the channel listener's reconnect attempts (default 1 minute).</summary>
        public TimeSpan ReconnectMaxDelay { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>Longest silence before the channel listener probes its connection (default 30 seconds).</summary>
        public TimeSpan ListenerKeepAlive { get; set; } = TimeSpan.FromSeconds(30);
    }
}
