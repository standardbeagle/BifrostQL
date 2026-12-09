using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Dba.Session;
using BifrostQL.SqlServer;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The Extended Events text of a SQL Server recording (spec 2e, 3.3). XE DDL takes no
/// parameters, so the only values it carries are a session name built from hex, C# ints
/// formatted invariant, and constants: no client text ever reaches it (the client's text
/// filters apply in the UI). Pinned by <c>XeDdlFuzzTests</c>.
/// </summary>
public static partial class SqlServerXeSql
{
    public const string Prefix = "bifrostui_rec_";

    /// <summary>
    /// The SQL Server 2025 <c>MAX_DURATION</c> session option (CREATE EVENT SESSION, applies to
    /// SQL Server 2025 (17.x)+, Azure SQL Database and always-up-to-date Managed Instance): the
    /// server itself stops the session after this long. The registry's hard cap is 60 min; this
    /// is the belt-and-braces backstop, matching the sweep's "older than the cap + 10 min" rule.
    /// It stops the session but does not drop it; the next capability sweep drops it.
    /// </summary>
    public const int ServerMaxDurationMinutes = 70;

    /// <summary>Running sessions older than this (any host) are dropped by the sweep.</summary>
    public const int SweepAgeMinutes = 70;

    /// <summary>
    /// The ring_buffer target's memory, in KB. Microsoft recommends 1,024 KB or less so the XML
    /// read from <c>sys.dm_xe_session_targets</c> is not truncated (the spec's 4,096 predates
    /// that note).
    /// </summary>
    public const int RingBufferKb = 1024;

    /// <summary>Most events the ring buffer keeps between polls.</summary>
    public const int RingBufferEvents = 5000;

    /// <summary>First 8 hex chars of SHA-256(machine name + OS user): this host's sessions.</summary>
    public static string HostTag() =>
        HostTag(Environment.MachineName + "\n" + Environment.UserName);

    public static string HostTag(string seed) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..8];

    /// <summary><c>bifrostui_rec_&lt;hostTag8&gt;_&lt;recId8&gt;</c>; both parts must be hex.</summary>
    public static string SessionName(string hostTag, string recordingId)
    {
        var rec = recordingId.Length >= 8 ? recordingId[..8] : recordingId;
        var name = Prefix + hostTag + "_" + rec;
        if (!SessionNamePattern().IsMatch(name))
            throw new ArgumentException("A recording session name is built from hex only.");
        return name;
    }

    /// <summary>Whether <paramref name="name"/> is a session this feature could have made (the sweep drops only those).</summary>
    public static bool IsOurs(string name) => SessionNamePattern().IsMatch(name);

    public static bool IsHost(string name, string hostTag) => IsOurs(name) && name.AsSpan(Prefix.Length, 8).SequenceEqual(hostTag);

    /// <summary>
    /// CREATE + START in one batch (so the sweep never sees a created-but-not-started session of
    /// another host for longer than one batch). <paramref name="databaseId"/> null records every
    /// database; Azure SQL Database sessions are database-scoped and filter nothing more.
    /// </summary>
    public static string CreateAndStart(string sessionName, int minDurationMicros, int? databaseId, int ownSessionId, bool databaseScoped, bool maxDuration)
    {
        if (!IsOurs(sessionName))
            throw new ArgumentException("A recording session name is built from hex only.");
        ArgumentOutOfRangeException.ThrowIfNegative(minDurationMicros);
        var quoted = SqlServerDialect.Instance.EscapeIdentifier(sessionName);
        var scope = databaseScoped ? "DATABASE" : "SERVER";
        var predicate = new StringBuilder();
        predicate.Append("[duration] >= ").Append(minDurationMicros.ToString(CultureInfo.InvariantCulture));
        if (databaseId is { } db)
            predicate.Append(" AND [sqlserver].[database_id] = ").Append(db.ToString(CultureInfo.InvariantCulture));
        predicate.Append(" AND [sqlserver].[session_id] <> ").Append(ownSessionId.ToString(CultureInfo.InvariantCulture));
        predicate.Append(" AND NOT [sqlserver].[equal_i_sql_unicode_string]([sqlserver].[client_app_name], N'")
            .Append(DbaSession.ApplicationName).Append("')");
        const string actions = "ACTION (package0.event_sequence, sqlserver.session_id, sqlserver.database_name, sqlserver.username, sqlserver.client_app_name)";
        var options = new StringBuilder()
            .Append("MAX_MEMORY = 4096 KB, EVENT_RETENTION_MODE = ALLOW_SINGLE_EVENT_LOSS, MAX_DISPATCH_LATENCY = 1 SECONDS, ")
            .Append("TRACK_CAUSALITY = OFF, STARTUP_STATE = OFF");
        if (maxDuration)
            options.Append(", MAX_DURATION = ").Append(ServerMaxDurationMinutes.ToString(CultureInfo.InvariantCulture)).Append(" MINUTES");

        return $"""
            CREATE EVENT SESSION {quoted} ON {scope}
            ADD EVENT sqlserver.sql_batch_completed ({actions} WHERE ({predicate})),
            ADD EVENT sqlserver.rpc_completed ({actions} WHERE ({predicate}))
            ADD TARGET package0.ring_buffer (SET max_memory = {RingBufferKb.ToString(CultureInfo.InvariantCulture)}, max_events_limit = {RingBufferEvents.ToString(CultureInfo.InvariantCulture)})
            WITH ({options});
            ALTER EVENT SESSION {quoted} ON {scope} STATE = START;
            """;
    }

    /// <summary>Drops the session when it exists (a running session is stopped by the drop).</summary>
    public static string Drop(string sessionName, bool databaseScoped)
    {
        if (!IsOurs(sessionName))
            throw new ArgumentException("Only a recording session is ever dropped.");
        var quoted = SqlServerDialect.Instance.EscapeIdentifier(sessionName);
        return databaseScoped
            ? $"IF EXISTS (SELECT 1 FROM sys.database_event_sessions WHERE name = @name) DROP EVENT SESSION {quoted} ON DATABASE;"
            : $"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = @name) DROP EVENT SESSION {quoted} ON SERVER;";
    }

    /// <summary>The session's ring buffer as text (target_data is nvarchar).</summary>
    public static string ReadTarget(bool databaseScoped) => databaseScoped
        ? """
          SELECT t.target_data FROM sys.dm_xe_database_session_targets t
            JOIN sys.dm_xe_database_sessions s ON s.address = t.event_session_address
           WHERE s.name = @name AND t.target_name = N'ring_buffer'
          """
        : """
          SELECT t.target_data FROM sys.dm_xe_session_targets t
            JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address
           WHERE s.name = @name AND t.target_name = N'ring_buffer'
          """;

    /// <summary>
    /// Every recording session on the server: its name, whether it runs, and its age in minutes
    /// (the smaller of the local- and UTC-clock readings, so a session is never aged early).
    /// </summary>
    public static string ListSessions(bool databaseScoped) => databaseScoped
        ? """
          SELECT es.name, CASE WHEN xs.name IS NULL THEN 0 ELSE 1 END,
                 CASE WHEN xs.create_time IS NULL THEN NULL ELSE
                   (SELECT MIN(v) FROM (VALUES (DATEDIFF(MINUTE, xs.create_time, GETDATE())), (DATEDIFF(MINUTE, xs.create_time, GETUTCDATE()))) a(v)) END
            FROM sys.database_event_sessions es
            LEFT JOIN sys.dm_xe_database_sessions xs ON xs.name = es.name
           WHERE es.name LIKE N'bifrostui[_]rec[_]%'
          """
        : """
          SELECT es.name, CASE WHEN xs.name IS NULL THEN 0 ELSE 1 END,
                 CASE WHEN xs.create_time IS NULL THEN NULL ELSE
                   (SELECT MIN(v) FROM (VALUES (DATEDIFF(MINUTE, xs.create_time, GETDATE())), (DATEDIFF(MINUTE, xs.create_time, GETUTCDATE()))) a(v)) END
            FROM sys.server_event_sessions es
            LEFT JOIN sys.dm_xe_sessions xs ON xs.name = es.name
           WHERE es.name LIKE N'bifrostui[_]rec[_]%'
          """;

    /// <summary>DB_ID(), @@SPID and the server's UTC clock, read once at start.</summary>
    public const string StartFacts = "SELECT DB_ID(), @@SPID, SYSUTCDATETIME()";

    [GeneratedRegex("^bifrostui_rec_[0-9a-f]{8}_[0-9a-f]{8}$")]
    private static partial Regex SessionNamePattern();
}
