using System.Collections.Concurrent;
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

    /// <summary>
    /// <c>bifrostui_rec_&lt;hostTag8&gt;_&lt;owner24&gt;_&lt;recId8&gt;</c>, every part hex: the
    /// host, the process that owns the recording (<see cref="XeSessionOwner"/>), and the recording.
    /// </summary>
    public static string SessionName(string hostTag, XeSessionOwner owner, string recordingId)
    {
        var rec = recordingId.Length >= 8 ? recordingId[..8] : recordingId;
        var name = Prefix + hostTag + "_" + owner.Hex + "_" + rec;
        if (!SessionNamePattern().IsMatch(name))
            throw new ArgumentException("A recording session name is built from hex only.");
        return name;
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a session this feature could have made (the sweep drops
    /// only those). Builds before process ownership named sessions <c>bifrostui_rec_&lt;host8&gt;_&lt;rec8&gt;</c>.
    /// </summary>
    public static bool IsOurs(string name) => SessionNamePattern().IsMatch(name);

    public static bool IsHost(string name, string hostTag) => IsOurs(name) && name.AsSpan(Prefix.Length, 8).SequenceEqual(hostTag);

    private const int OwnedNameLength = 14 + 8 + 1 + 24 + 1 + 8;

    /// <summary>The owner a session's name carries; null for a name from a build before ownership.</summary>
    public static XeSessionOwner? OwnerOf(string name)
    {
        if (!IsOurs(name) || name.Length != OwnedNameLength)
            return null;
        var hex = name.AsSpan(Prefix.Length + 9, 24);
        return new XeSessionOwner(
            (int)uint.Parse(hex[..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            uint.Parse(hex[8..16], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            uint.Parse(hex[16..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    private static readonly ConcurrentDictionary<string, byte> LiveHere = new(StringComparer.Ordinal);

    /// <summary>
    /// The sessions this process's recorders have created and not yet torn down, whichever
    /// registry holds them: a sweep from another registry of this process leaves them alone.
    /// </summary>
    public static IReadOnlySet<string> LiveInThisProcess() => new HashSet<string>(LiveHere.Keys, StringComparer.Ordinal);

    internal static void MarkLive(string name) => LiveHere[name] = 0;

    internal static void MarkGone(string name) => LiveHere.TryRemove(name, out _);

    /// <summary>
    /// Whether the capability sweep drops <paramref name="name"/>. Never a session a live
    /// recording of the sweeping registry owns (<paramref name="owned"/>), nor one another live
    /// process owns: two bifrostui windows of one user on one machine share a host tag, and each
    /// window's sweep used to drop the other's running session, ending its recording. Dropped: a
    /// stopped session (nothing records into it), any session older than
    /// <see cref="SweepAgeMinutes"/>, and on this host a session of an older build (no owner), of
    /// <paramref name="self"/> that no recorder of this process holds any more
    /// (<paramref name="liveHere"/>: a leak), or of an owner <paramref name="isAlive"/> says is gone.
    /// </summary>
    public static bool ShouldDrop(string name, bool running, int? ageMinutes, IReadOnlySet<string> owned,
        string hostTag, XeSessionOwner self, IReadOnlySet<string> liveHere, Func<XeSessionOwner, bool> isAlive)
    {
        if (owned.Contains(name) || !IsOurs(name))
            return false;
        if (!running || ageMinutes >= SweepAgeMinutes)
            return true;
        if (!IsHost(name, hostTag))
            return false;
        if (OwnerOf(name) is not { } owner)
            return true;
        if (owner == self)
            return !liveHere.Contains(name);
        return !isAlive(owner);
    }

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

    [GeneratedRegex("^bifrostui_rec_[0-9a-f]{8}_(?:[0-9a-f]{24}_)?[0-9a-f]{8}$")]
    private static partial Regex SessionNamePattern();
}

/// <summary>
/// The process that owns a SQL Server recording session, carried in its name as 24 hex digits:
/// process id, process start (Unix seconds) and a per-process random instance. On one machine
/// the sweep asks the operating system whether that process still runs (<see cref="IsAlive"/>).
/// </summary>
public readonly record struct XeSessionOwner(int ProcessId, uint StartedUnixSeconds, uint Instance)
{
    /// <summary>Two readings of one process's start time may differ by rounding; a reused pid starts later than this.</summary>
    public const int StartToleranceSeconds = 2;

    /// <summary>This process.</summary>
    public static XeSessionOwner Current { get; } = ForCurrentProcess();

    public string Hex => string.Create(CultureInfo.InvariantCulture, $"{(uint)ProcessId:x8}{StartedUnixSeconds:x8}{Instance:x8}");

    /// <summary>
    /// Whether <paramref name="owner"/>'s process still runs on this machine: a process with its
    /// id that started when it did. A process the OS won't describe counts as alive (not provably gone).
    /// </summary>
    public static bool IsAlive(XeSessionOwner owner)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(owner.ProcessId);
            var started = new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeSeconds();
            return Math.Abs(started - owner.StartedUnixSeconds) <= StartToleranceSeconds;
        }
        catch (ArgumentException)
        {
            return false; // no process has that id
        }
        catch (InvalidOperationException)
        {
            return false; // it exited while being read
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static XeSessionOwner ForCurrentProcess()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var started = new DateTimeOffset(self.StartTime.ToUniversalTime()).ToUnixTimeSeconds();
        return new XeSessionOwner(Environment.ProcessId, (uint)started, BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)));
    }
}
