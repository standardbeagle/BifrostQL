using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// One engine's server-side capture for one recording (slice D: SQL Server Extended Events,
/// Postgres pg_stat_activity sampling, MySQL statement history). It runs its own polling loop
/// after <see cref="StartAsync"/> and writes to the sink; <see cref="DbaRecorderRegistry"/> owns
/// the buffer, the lease and every stop path.
/// </summary>
public interface IDbaRecorder : IAsyncDisposable
{
    /// <summary>The server-side session this recorder created (an XE session name), or null.</summary>
    string? ServerSessionName { get; }

    /// <summary>Creates the server-side capture and starts polling. Returns its availability (permission refusals as data).</summary>
    Task<DbaSection<object>> StartAsync(IDbaRecordingSink sink, CancellationToken ct);

    /// <summary>
    /// Stops polling and removes anything on the server. Called with the registry's own short
    /// token (5 s), never the request's, so cleanup still runs after a cancelled request.
    /// </summary>
    Task<DbaRecorderCleanup> StopAsync(CancellationToken ct);
}

/// <summary>Where a recorder writes what it captured.</summary>
public interface IDbaRecordingSink
{
    /// <summary>Adds a statement; the registry assigns <see cref="DbaCapturedStatement.Seq"/> and applies the caps.</summary>
    void Add(DbaCapturedStatement statement);

    void AddAggregate(DbaAggregateDelta delta);

    /// <summary>A degradation the UI should show (dropped events on the server, hidden text).</summary>
    void Warn(DbaUnavailable warning);
}

public sealed record DbaRecorderCleanup(DbaCleanupOutcome Outcome, string? Detail);

/// <summary>What <see cref="IDbaRecorderFactory.SweepAsync"/> did.</summary>
public sealed record DbaSweepResult(int DroppedSessions, bool? MysqlHistoryLongLeftOn)
{
    public static readonly DbaSweepResult None = new(0, null);
}
