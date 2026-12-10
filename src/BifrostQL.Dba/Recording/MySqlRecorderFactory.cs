using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// MySQL server capture (spec 2e): <c>performance_schema.events_statements_history</c> (and
/// <c>_history_long</c> when that consumer is on) read every 500 ms with a per-thread cursor,
/// plus digest-summary deltas every 5 s. DBA connections (connect attribute
/// <c>program_name = bifrostui-dba</c>) and the reading thread are excluded. The sweep reports a
/// history_long consumer left on when no live recording of any process
/// (<see cref="MySqlHistoryLong.LockPrefix"/>) is using it.
/// </summary>
public sealed class MySqlRecorderFactory : IDbaRecorderFactory
{
    private readonly string _scope;

    public MySqlRecorderFactory() : this("") { }

    /// <summary>Tests give each fixture its own lock scope, so concurrent runs on one server never see each other's recordings.</summary>
    public MySqlRecorderFactory(string lockScope)
    {
        MySqlHistoryLong.LockName(lockScope, "");
        _scope = lockScope;
    }

    public DbaSection<object> Availability(DbaSession session) => session.Capabilities.ServerCapture;

    public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) =>
        new MySqlRecorder(session, request, recordingId, _scope);

    public async Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct)
    {
        if (!session.Capabilities.Has(DbaCapabilityFlags.PerformanceSchema) || ownedServerSessions.Contains(MySqlHistoryLong.OwnedMarker))
            return new DbaSweepResult(0, false);
        try
        {
            await using var conn = await session.OpenAsync(ct);
            if (await MySqlHistoryLong.IsOnAsync(session, conn, ct) != true)
                return new DbaSweepResult(0, false);
            // Another window's live recording uses it (and may turn it off when it ends).
            return new DbaSweepResult(0, await MySqlHistoryLong.OtherRecordingsAsync(session, conn, _scope, "", ct) is not > 0);
        }
        catch (DbException ex)
        {
            BifrostErrorSink.Handled(nameof(MySqlRecorderFactory), "history_long consumer check failed.", ex);
            return DbaSweepResult.None;
        }
    }
}

/// <summary>One MySQL recording: statement history with a per-thread cursor, digest deltas every 5 s.</summary>
public sealed class MySqlRecorder : PollingRecorder
{
    public const string TruncatedTextSentence =
        "MySQL keeps at most performance_schema_max_sql_text_length bytes of each statement; longer ones are cut.";

    private const string HistorySelect = """
        SELECT h.THREAD_ID, h.EVENT_ID, h.SQL_TEXT, h.CURRENT_SCHEMA, h.TIMER_WAIT, h.LOCK_TIME,
               h.ROWS_EXAMINED, h.ROWS_SENT, h.ROWS_AFFECTED, h.NO_INDEX_USED, h.MYSQL_ERRNO, h.MESSAGE_TEXT,
               t.PROCESSLIST_USER, t.PROCESSLIST_ID, a.ATTR_VALUE,
               h.TIMER_END, c.TIMER_START, UTC_TIMESTAMP(6)
          FROM performance_schema.{0} h
          JOIN performance_schema.threads t ON t.THREAD_ID = h.THREAD_ID
          LEFT JOIN performance_schema.session_connect_attrs a
            ON a.PROCESSLIST_ID = t.PROCESSLIST_ID AND a.ATTR_NAME = 'program_name'
          LEFT JOIN performance_schema.events_statements_current c
            ON c.THREAD_ID = PS_CURRENT_THREAD_ID() AND c.NESTING_EVENT_ID IS NULL
         WHERE h.THREAD_ID <> PS_CURRENT_THREAD_ID()
           AND h.NESTING_EVENT_ID IS NULL
           AND h.END_EVENT_ID IS NOT NULL
           AND h.SQL_TEXT IS NOT NULL
           AND coalesce(a.ATTR_VALUE, '') <> 'bifrostui-dba'
           AND (@all OR h.CURRENT_SCHEMA = DATABASE())
         ORDER BY h.THREAD_ID, h.EVENT_ID
         LIMIT 20000
        """;

    internal static readonly string HistorySql = string.Format(CultureInfo.InvariantCulture, HistorySelect, "events_statements_history");
    internal static readonly string HistoryLongSql = string.Format(CultureInfo.InvariantCulture, HistorySelect, "events_statements_history_long");

    internal const string DigestSql = """
        SELECT coalesce(SCHEMA_NAME, ''), coalesce(DIGEST, ''), DIGEST_TEXT, COUNT_STAR, SUM_TIMER_WAIT, SUM_ROWS_SENT, SUM_ROWS_EXAMINED
          FROM performance_schema.events_statements_summary_by_digest
         WHERE DIGEST_TEXT IS NOT NULL
           AND (@all OR SCHEMA_NAME = DATABASE())
         ORDER BY LAST_SEEN DESC
         LIMIT 5000
        """;

    private const string StartFactsSql = "SELECT @@performance_schema_max_sql_text_length";

    private static readonly TimeSpan DigestEvery = TimeSpan.FromSeconds(5);

    private readonly MySqlHistoryCursor _cursor = new();
    private readonly Dictionary<string, (long Count, decimal TimerPs, long Sent, long Examined)> _digests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ownDigests = new(StringComparer.Ordinal);
    private readonly bool _restoreHistoryLong;
    private readonly string _scope;
    private readonly string _lock;
    private int _maxTextLength = 1024;
    private bool _historyLong;
    private DateTimeOffset _nextDigest;

    public MySqlRecorder(DbaSession session, DbaRecordingStartRequest request, string recordingId, string lockScope = "")
        : base(session, request, recordingId)
    {
        _restoreHistoryLong = MySqlHistoryLong.WasTurnedOnHere(session.ConnectionKey);
        _scope = lockScope;
        _lock = MySqlHistoryLong.LockName(lockScope, recordingId);
    }

    /// <summary>A recording that will turn history_long back off names it, so the sweep does not call it "left on".</summary>
    public override string? ServerSessionName => _restoreHistoryLong ? MySqlHistoryLong.OwnedMarker : null;

    protected override TimeSpan Interval => TimeSpan.FromMilliseconds(Math.Max(500, Request.SampleIntervalMs));

    protected override async Task<DbaSection<object>> SetupAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        await using (var cmd = Command(StartFactsSql))
        {
            if (await cmd.ExecuteScalarAsync(ct) is { } v and not DBNull)
                _maxTextLength = Convert.ToInt32(v, CultureInfo.InvariantCulture);
        }
        // The recorder's own statements: their digests are left out of the deltas.
        await using (var cmd = Command("SELECT STATEMENT_DIGEST(@a), STATEMENT_DIGEST(@b), STATEMENT_DIGEST(@c), STATEMENT_DIGEST(@d)"))
        {
            // As the server sees them: MySqlConnector inlines @all as a literal.
            DbaSession.Param(cmd, "@a", HistorySql.Replace("@all", "TRUE", StringComparison.Ordinal));
            DbaSession.Param(cmd, "@b", HistoryLongSql.Replace("@all", "TRUE", StringComparison.Ordinal));
            DbaSession.Param(cmd, "@c", DigestSql.Replace("@all", "TRUE", StringComparison.Ordinal));
            DbaSession.Param(cmd, "@d", MySqlHistoryLong.ReadSql);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                for (var i = 0; i < r.FieldCount; i++)
                {
                    if (!r.IsDBNull(i))
                        _ownDigests.Add(r.GetString(i));
                }
            }
        }

        await HoldLockAsync(ct);
        _historyLong = await MySqlHistoryLong.IsOnAsync(Session, Connection, ct) == true;
        await ReadHistoryAsync(sink, emit: false, ct);
        await DiffDigestsAsync(sink, emit: false, ct);
        _nextDigest = DateTimeOffset.UtcNow + DigestEvery;
        return Session.Capabilities.ServerCapture;
    }

    protected override async Task PollAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        await ReadHistoryAsync(sink, emit: true, ct);
        if (DateTimeOffset.UtcNow >= _nextDigest)
        {
            _nextDigest = DateTimeOffset.UtcNow + DigestEvery;
            await HoldLockAsync(ct);
            _historyLong = await MySqlHistoryLong.IsOnAsync(Session, Connection, ct) == true;
            await DiffDigestsAsync(sink, emit: true, ct);
        }
    }

    protected override async Task<DbaRecorderCleanup> TeardownAsync(CancellationToken ct)
    {
        if (!_restoreHistoryLong)
            return new DbaRecorderCleanup(DbaCleanupOutcome.NothingToDrop, null);
        await using var conn = await Session.OpenAsync(ct);
        MySqlHistoryLong.Forget(Session.ConnectionKey);
        if (await MySqlHistoryLong.OtherRecordingsAsync(Session, conn, _scope, _lock, ct) > 0)
            return new DbaRecorderCleanup(DbaCleanupOutcome.NothingToDrop, StillOnSentence);
        if (await MySqlHistoryLong.IsOnAsync(Session, conn, ct) == true)
        {
            await using var off = Session.Command(conn, MySqlHistoryLong.OffSql);
            await off.ExecuteNonQueryAsync(ct);
        }
        return new DbaRecorderCleanup(DbaCleanupOutcome.Dropped, "Full statement history is off again.");
    }

    public const string StillOnSentence = "Full statement history stays on: another recording is using it.";

    /// <summary>The recording's lock on the polling connection (taken again after a reconnect).</summary>
    private async Task HoldLockAsync(CancellationToken ct)
    {
        await using var cmd = Command(MySqlHistoryLong.HoldLockSql);
        DbaSession.Param(cmd, "@n", _lock);
        await cmd.ExecuteScalarAsync(ct);
    }

    /// <summary>Lets go of the lock before the connection goes back to the pool.</summary>
    protected override async Task BeforeCloseAsync(DbConnection connection)
    {
        await using var cmd = Session.Command(connection, MySqlHistoryLong.ReleaseLockSql);
        DbaSession.Param(cmd, "@n", _lock);
        await cmd.ExecuteScalarAsync();
    }

    private async Task ReadHistoryAsync(IDbaRecordingSink sink, bool emit, CancellationToken ct)
    {
        var rows = new List<(long Thread, long Event, DbaCapturedStatement Statement)>();
        await ReadAsync(HistorySql, rows, ct);
        if (_historyLong)
            await ReadAsync(HistoryLongSql, rows, ct);
        rows.Sort((a, b) => a.Thread != b.Thread ? a.Thread.CompareTo(b.Thread) : a.Event.CompareTo(b.Event));
        var truncated = false;
        foreach (var (thread, eventId, statement) in rows)
        {
            if (!emit)
            {
                _cursor.Prime(thread, eventId);
                continue;
            }
            if (!_cursor.Accept(thread, eventId) || statement.DurationUs < MinDurationUs)
                continue;
            truncated |= statement.TextTruncated;
            sink.Add(statement);
        }
        if (truncated)
            sink.Warn(new DbaUnavailable(DbaReasonCode.FeatureOff, TruncatedTextSentence, null, DbaFeatures.Recording));
    }

    private async Task ReadAsync(string sql, List<(long, long, DbaCapturedStatement)> rows, CancellationToken ct)
    {
        await using var cmd = Command(sql);
        DbaSession.Param(cmd, "@all", Request.AllDatabases);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var readAt = DateTimeOffset.UtcNow;
        while (await r.ReadAsync(ct))
        {
            var at = Iso(EndedAt(r) ?? readAt);
            var thread = Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture);
            var eventId = Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture);
            var text = r.IsDBNull(2) ? "" : r.GetString(2);
            var errno = r.IsDBNull(10) ? 0 : Convert.ToInt64(r.GetValue(10), CultureInfo.InvariantCulture);
            rows.Add((thread, eventId, new DbaCapturedStatement(
                0, at, "server",
                Ps(r, 4) ?? 0,
                text,
                text.Length >= _maxTextLength,
                Rows: Long(r, 7) is { } sent && sent > 0 ? sent : Long(r, 8),
                Database: r.IsDBNull(3) ? null : r.GetString(3),
                User: r.IsDBNull(12) ? null : r.GetString(12),
                App: r.IsDBNull(14) ? null : r.GetString(14),
                SessionId: r.IsDBNull(13) ? null : Convert.ToString(r.GetValue(13), CultureInfo.InvariantCulture),
                Error: errno > 0 ? (r.IsDBNull(11) ? $"MySQL error {errno}" : r.GetString(11)) : null,
                Sampled: false,
                RowsExamined: Long(r, 6),
                NoIndexUsed: Long(r, 9) is { } n ? n != 0 : null)));
        }
    }

    private async Task DiffDigestsAsync(IDbaRecordingSink sink, bool emit, CancellationToken ct)
    {
        await using var cmd = Command(DigestSql);
        DbaSession.Param(cmd, "@all", Request.AllDatabases);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var at = Iso(DateTimeOffset.UtcNow);
        while (await r.ReadAsync(ct))
        {
            var digest = r.GetString(1);
            if (_ownDigests.Contains(digest))
                continue;
            var key = r.GetString(0) + "\n" + digest;
            var now = (Count: Long(r, 3) ?? 0, TimerPs: r.IsDBNull(4) ? 0m : Convert.ToDecimal(r.GetValue(4), CultureInfo.InvariantCulture),
                Sent: Long(r, 5) ?? 0, Examined: Long(r, 6) ?? 0);
            var had = _digests.TryGetValue(key, out var before);
            _digests[key] = now;
            if (!emit)
                continue;
            if (had && now.Count < before.Count)
                before = default;
            var calls = now.Count - before.Count;
            if (calls <= 0)
                continue;
            var text = r.IsDBNull(2) ? "" : r.GetString(2);
            var schema = r.GetString(0);
            sink.AddAggregate(new DbaAggregateDelta(
                at, DbaFingerprint.Of(text), text, calls,
                (long)((now.TimerPs - before.TimerPs) / 1_000_000m),
                Rows: now.Sent - before.Sent,
                Database: schema.Length == 0 ? null : schema));
        }
    }

    /// <summary>
    /// When the statement finished, on the server's clock: its <c>TIMER_END</c> placed against this
    /// read's own start (<c>TIMER_START</c> of the current statement, taken with
    /// <c>UTC_TIMESTAMP(6)</c>, which MySQL fixes at statement start). The time the recorder read
    /// the row is not it: on a slow server that read lags the statement by seconds, and the pair
    /// with the api event that sent it (2 s window) never forms. Null when either timer is missing.
    /// </summary>
    private static DateTimeOffset? EndedAt(DbDataReader r)
    {
        if (r.IsDBNull(15) || r.IsDBNull(16) || r.IsDBNull(17))
            return null;
        var endPs = Convert.ToDecimal(r.GetValue(15), CultureInfo.InvariantCulture);
        var nowPs = Convert.ToDecimal(r.GetValue(16), CultureInfo.InvariantCulture);
        var now = new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(17), DateTimeKind.Utc));
        var ticks = (endPs - nowPs) / 100_000m; // 1 tick = 100 ns = 100,000 ps
        return now.AddTicks((long)ticks);
    }

    private static long? Long(DbDataReader r, int ordinal) =>
        r.IsDBNull(ordinal) ? null : Convert.ToInt64(r.GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>A picosecond timer as microseconds.</summary>
    private static long? Ps(DbDataReader r, int ordinal) =>
        r.IsDBNull(ordinal) ? null : (long)(Convert.ToDecimal(r.GetValue(ordinal), CultureInfo.InvariantCulture) / 1_000_000m);
}
