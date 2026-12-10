using System.Data.Common;
using System.Globalization;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// PostgreSQL server capture (spec 2e): <c>pg_stat_activity</c> sampled on a dedicated connection
/// (<see cref="PgActivitySampler"/>), plus exact per-statement deltas from
/// <c>pg_stat_statements</c> every 5 s when it is installed and loaded. Nothing is created on the
/// server, so stopping only closes the connection and a crash leaks nothing.
/// </summary>
public sealed class PostgresRecorderFactory : IDbaRecorderFactory
{
    public DbaSection<object> Availability(DbaSession session) => session.Capabilities.ServerCapture;

    public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) =>
        new PostgresRecorder(session, request, recordingId);

    public Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct) =>
        Task.FromResult(DbaSweepResult.None);
}

/// <summary>One Postgres recording: samples activity every interval and diffs pg_stat_statements every 5 s.</summary>
public sealed class PostgresRecorder : PollingRecorder
{
    /// <summary>Marks the recorder's own statements, so its pg_stat_statements read leaves them out.</summary>
    public const string Marker = "/* bifrostui-dba */";

    public const string SampledSentence =
        "Postgres keeps no statement history: statements are sampled, so ones shorter than the sample interval can be missed.";
    public const string NoStatementsSentence =
        "Install pg_stat_statements to count fast statements exactly; sampling alone can miss them.";
    public const string NoStatementsRemedy =
        "Add pg_stat_statements to shared_preload_libraries, restart the server, then run CREATE EXTENSION pg_stat_statements;";

    internal const string ActivitySql = Marker + """
         SELECT pid, datname, usename, application_name, state, query_start, state_change, query, clock_timestamp(), xact_start
           FROM pg_stat_activity
          WHERE pid <> pg_backend_pid()
            AND coalesce(application_name, '') <> 'bifrostui-dba'
            AND backend_type = 'client backend'
            AND (@all OR datname = current_database())
        """;

    /// <summary>The pg_stat_statements read; the time column is <c>total_exec_time</c> from 13, <c>total_time</c> before.</summary>
    internal static string StatementsSql(int majorVersion) => Marker + $"""
         SELECT s.userid::text || ':' || s.dbid::text || ':' || coalesce(s.queryid::text, '') {(majorVersion >= 14 ? "|| ':' || s.toplevel::text" : "")},
                s.query, s.calls, {(majorVersion >= 13 ? "s.total_exec_time" : "s.total_time")}, s.rows,
                s.shared_blks_hit, s.shared_blks_read, d.datname
           FROM pg_stat_statements s
           JOIN pg_database d ON d.oid = s.dbid
          WHERE (@all OR d.datname = current_database())
            AND s.query NOT LIKE '%bifrostui-dba%'
          ORDER BY s.calls DESC
          LIMIT 5000
        """;

    private static readonly TimeSpan StatementsEvery = TimeSpan.FromSeconds(5);

    private readonly PgActivitySampler _sampler = new();
    private readonly Dictionary<string, (long Calls, double TimeMs, long Rows, long Hit, long Read)> _last = new(StringComparer.Ordinal);
    private readonly bool _statements;
    private DateTimeOffset _nextStatements;

    public PostgresRecorder(DbaSession session, DbaRecordingStartRequest request, string recordingId)
        : base(session, request, recordingId)
    {
        _statements = session.Capabilities.Has(DbaCapabilityFlags.PgStatStatements)
                      && session.Capabilities.Has(DbaCapabilityFlags.PgStatStatementsPreloaded);
    }

    protected override TimeSpan Interval => TimeSpan.FromMilliseconds(Request.SampleIntervalMs);

    protected override async Task<DbaSection<object>> SetupAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        _sampler.Sample(await ReadActivityAsync(ct));
        sink.Warn(new DbaUnavailable(DbaReasonCode.FeatureOff, SampledSentence, null, DbaFeatures.Recording));
        var partial = new List<DbaUnavailable>(Session.Capabilities.ServerCapture.Partial);
        if (_statements)
        {
            await DiffStatementsAsync(sink, emit: false, ct);
            _nextStatements = DateTimeOffset.UtcNow + StatementsEvery;
        }
        else
        {
            partial.Add(new DbaUnavailable(DbaReasonCode.ExtensionMissing, NoStatementsSentence, NoStatementsRemedy, DbaFeatures.Recording));
        }
        return new DbaSection<object>(DbaStatus.Partial, null, null, partial);
    }

    protected override async Task PollAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        foreach (var done in _sampler.Sample(await ReadActivityAsync(ct)))
        {
            var us = (long)done.Duration.TotalMicroseconds;
            if (us < MinDurationUs)
                continue;
            sink.Add(new DbaCapturedStatement(
                0, Iso(done.EndedAt), "server", us, done.Row.Query!, false,
                Database: done.Row.Database, User: done.Row.User, App: done.Row.App,
                SessionId: done.Row.Pid.ToString(CultureInfo.InvariantCulture), Sampled: true));
        }
        if (_statements && DateTimeOffset.UtcNow >= _nextStatements)
        {
            _nextStatements = DateTimeOffset.UtcNow + StatementsEvery;
            await DiffStatementsAsync(sink, emit: true, ct);
        }
    }

    private async Task<IReadOnlyList<PgActivityRow>> ReadActivityAsync(CancellationToken ct)
    {
        var rows = new List<PgActivityRow>();
        await using var cmd = Command(ActivitySql);
        DbaSession.Param(cmd, "@all", Request.AllDatabases);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var sampledAt = Stamp(r, 8) ?? DateTimeOffset.UtcNow;
            rows.Add(new PgActivityRow(
                r.GetInt32(0),
                r.IsDBNull(1) ? null : r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                Stamp(r, 5),
                Stamp(r, 6),
                r.IsDBNull(7) ? null : r.GetString(7),
                sampledAt,
                Stamp(r, 9)));
        }
        return rows;
    }

    private async Task DiffStatementsAsync(IDbaRecordingSink sink, bool emit, CancellationToken ct)
    {
        await using var cmd = Command(StatementsSql(Session.Capabilities.MajorVersion));
        DbaSession.Param(cmd, "@all", Request.AllDatabases);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var at = Iso(DateTimeOffset.UtcNow);
        while (await r.ReadAsync(ct))
        {
            var key = r.GetString(0);
            var text = r.IsDBNull(1) ? "" : r.GetString(1);
            var now = (Calls: r.GetInt64(2), TimeMs: r.GetDouble(3), Rows: r.GetInt64(4), Hit: r.GetInt64(5), Read: r.GetInt64(6));
            var hadLast = _last.TryGetValue(key, out var before);
            _last[key] = now;
            if (!emit)
                continue;
            // A counter that went backwards was reset: the current value is the delta.
            if (hadLast && now.Calls < before.Calls)
                before = default;
            var calls = now.Calls - before.Calls;
            if (calls <= 0)
                continue;
            if (string.Equals(text, "<insufficient privilege>", StringComparison.Ordinal))
                text = "(hidden by the server)";
            sink.AddAggregate(new DbaAggregateDelta(
                at, DbaFingerprint.Of(text), text, calls,
                (long)((now.TimeMs - before.TimeMs) * 1000),
                Rows: now.Rows - before.Rows,
                BlocksHit: now.Hit - before.Hit,
                BlocksRead: now.Read - before.Read,
                Database: r.IsDBNull(7) ? null : r.GetString(7)));
        }
    }

    private static DateTimeOffset? Stamp(DbDataReader r, int ordinal)
    {
        if (r.IsDBNull(ordinal))
            return null;
        var v = r.GetValue(ordinal);
        return v switch
        {
            DateTimeOffset dto => dto.ToUniversalTime(),
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind)).ToUniversalTime(),
            _ => null,
        };
    }
}
