using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// One SQL Server recording: creates and starts its Extended Events session, reads the ring
/// buffer every second (events past the last <c>event_sequence</c>), and drops the session on
/// stop. DBA connections (application name <c>bifrostui-dba</c>) and its own session are excluded
/// in the session's predicate.
/// </summary>
public sealed class SqlServerXeRecorder : PollingRecorder
{
    public const string LostSentence = "The server's ring buffer overflowed between polls; some statements were not captured.";
    public const string DroppedSentence = "The server dropped some events under load.";

    private readonly string _name;
    private readonly bool _scoped;
    private TimeSpan _clockOffset;
    private long _lastSequence;
    private bool _created;

    public SqlServerXeRecorder(DbaSession session, DbaRecordingStartRequest request, string recordingId, string sessionName)
        : base(session, request, recordingId)
    {
        _name = sessionName;
        _scoped = session.Capabilities.Has(DbaCapabilityFlags.AzureSqlDatabase);
    }

    public override string? ServerSessionName => _name;

    protected override TimeSpan Interval => TimeSpan.FromSeconds(1);

    /// <summary>MAX_DURATION is SQL Server 2025 (17.x)+ and Azure SQL Database only.</summary>
    internal static bool SupportsMaxDuration(DbaCapabilities caps) =>
        caps.MajorVersion >= 17 || caps.Has(DbaCapabilityFlags.AzureSqlDatabase);

    protected override async Task<DbaSection<object>> SetupAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        int dbId, spid;
        DateTime serverUtc;
        await using (var cmd = Command(SqlServerXeSql.StartFacts))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            dbId = Convert.ToInt32(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
            spid = Convert.ToInt32(r.GetValue(1), System.Globalization.CultureInfo.InvariantCulture);
            serverUtc = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc);
        }
        _clockOffset = DateTimeOffset.UtcNow - new DateTimeOffset(serverUtc);

        var ddl = SqlServerXeSql.CreateAndStart(
            _name,
            checked((int)MinDurationUs),
            Request.AllDatabases || _scoped ? null : dbId,
            spid,
            _scoped,
            SupportsMaxDuration(Session.Capabilities));
        _created = true;
        SqlServerXeSql.MarkLive(_name);
        await using (var create = Command(ddl))
            await create.ExecuteNonQueryAsync(ct);
        return Session.Capabilities.ServerCapture;
    }

    protected override async Task PollAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        string? xml;
        await using (var cmd = Command(SqlServerXeSql.ReadTarget(_scoped)))
        {
            DbaSession.Param(cmd, "@name", _name);
            xml = await cmd.ExecuteScalarAsync(ct) as string;
        }
        if (string.IsNullOrEmpty(xml))
            return;
        var result = XeRingBufferParser.Parse(xml, _lastSequence, _clockOffset);
        _lastSequence = result.LastSequence;
        if (result.Lost > 0)
            sink.Warn(new DbaUnavailable(DbaReasonCode.FeatureOff, LostSentence, null, DbaFeatures.Recording));
        if (result.ServerDropped > 0)
            sink.Warn(new DbaUnavailable(DbaReasonCode.FeatureOff, DroppedSentence, null, DbaFeatures.Recording));
        foreach (var statement in result.Events)
            sink.Add(statement);
    }

    protected override async Task<DbaRecorderCleanup> TeardownAsync(CancellationToken ct)
    {
        if (!_created)
            return new DbaRecorderCleanup(DbaCleanupOutcome.NothingToDrop, null);
        // Gone from this process however the drop ends: a session the drop missed is a leak the
        // next sweep removes.
        try
        {
            // A fresh connection: the polling one may be the reason we are stopping.
            await using var conn = await Session.OpenAsync(ct);
            await using var cmd = Session.Command(conn, SqlServerXeSql.Drop(_name, _scoped));
            DbaSession.Param(cmd, "@name", _name);
            await cmd.ExecuteNonQueryAsync(ct);
            return new DbaRecorderCleanup(DbaCleanupOutcome.Dropped, null);
        }
        finally
        {
            SqlServerXeSql.MarkGone(_name);
        }
    }
}
