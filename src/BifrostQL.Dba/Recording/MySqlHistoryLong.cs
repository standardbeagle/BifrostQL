using System.Runtime.CompilerServices;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The MySQL <c>events_statements_history_long</c> consumer toggle (spec 2e, open decision 8):
/// the only server configuration write the Performance pane makes. Its statements are constants;
/// the consumer name never comes from the client, and the restore value is one of the two
/// constants <c>'YES'</c>/<c>'NO'</c>.
/// <para>When the user previews turning it on while it is off, the prior state (off) is noted
/// against the connection; every stop path of a MySQL recording on that connection then turns it
/// back off, unless another live recording (any process, <see cref="LockPrefix"/>) uses it then.
/// A crash leaves it on: the next connection's capability sweep reports it
/// (<c>mysqlHistoryLongLeftOn</c>) once no recording is live, and the pane offers the restore
/// preview.</para>
/// </summary>
public static class MySqlHistoryLong
{
    public const string ConsumerName = "events_statements_history_long";

    /// <summary>What a recording that will restore the consumer reports as its server session (the sweep leaves it alone).</summary>
    public const string OwnedMarker = "mysql:" + ConsumerName;

    public const string ReadSql = "SELECT ENABLED FROM performance_schema.setup_consumers WHERE NAME = 'events_statements_history_long'";
    public const string OnSql = "UPDATE performance_schema.setup_consumers SET ENABLED = 'YES' WHERE NAME = 'events_statements_history_long'";
    public const string OffSql = "UPDATE performance_schema.setup_consumers SET ENABLED = 'NO' WHERE NAME = 'events_statements_history_long'";

    /// <summary>
    /// Every MySQL recording holds a user-level lock named <c>bifrostui_rec_&lt;recId16&gt;</c> on
    /// its polling connection, so any bifrostui process on any machine can see a recording is
    /// live (<c>performance_schema.metadata_locks</c>), and the lock goes with the connection when
    /// its process ends. Two windows of one user each turn the consumer to their own ends: a sweep
    /// must not call it "left on" while another window's recording uses it, and a stop must not
    /// turn it off under one.
    /// </summary>
    public const string LockPrefix = "bifrostui_rec_";

    /// <summary>
    /// The recording's lock name: the prefix, the scope (empty in the product; tests give each
    /// fixture its own so concurrent runs on a shared server stay apart) and the recording id.
    /// </summary>
    public static string LockName(string scope, string recordingId)
    {
        if (!IsHex(scope) || !IsHex(recordingId) || recordingId.Length > 16)
            throw new ArgumentException("A recording lock name is built from hex only.");
        return LockPrefix + (scope.Length == 0 ? "" : scope + "_") + recordingId;
    }

    /// <summary>The LIKE pattern every lock of <paramref name="scope"/> matches (the empty scope: every recording's).</summary>
    public static string LockPattern(string scope) =>
        (LockPrefix + (scope.Length == 0 ? "" : scope + "_")).Replace("_", "\\_", StringComparison.Ordinal) + "%";

    private static bool IsHex(string s) => s.All(char.IsAsciiHexDigitLower);

    /// <summary>Takes the recording's lock unless this connection holds it already (re-run after a reconnect).</summary>
    public const string HoldLockSql = "SELECT IF(IS_USED_LOCK(@n) <=> CONNECTION_ID(), 1, GET_LOCK(@n, 0))";

    public const string ReleaseLockSql = "SELECT RELEASE_LOCK(@n)";

    /// <summary>Live recordings matching <c>@p</c> other than the one named <c>@n</c>, from any process.</summary>
    public const string OtherRecordingsSql = """
        SELECT COUNT(*) FROM performance_schema.metadata_locks
         WHERE OBJECT_TYPE = 'USER LEVEL LOCK' AND LOCK_STATUS = 'GRANTED'
           AND OBJECT_NAME LIKE @p AND OBJECT_NAME <> @n
        """;

    /// <summary>
    /// How many recordings of <paramref name="scope"/> other than <paramref name="ownLock"/> (empty:
    /// none excluded) are live on the server; null when it can't be read.
    /// </summary>
    public static async Task<long?> OtherRecordingsAsync(DbaSession session, System.Data.Common.DbConnection conn, string scope, string ownLock, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, OtherRecordingsSql);
        DbaSession.Param(cmd, "@p", LockPattern(scope));
        DbaSession.Param(cmd, "@n", ownLock);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The prior state is "off" for these connections (weakly held: a forgotten connection forgets it).</summary>
    private static readonly ConditionalWeakTable<object, object> PriorOff = new();

    public static void NotePriorOff(object connectionKey) => PriorOff.AddOrUpdate(connectionKey, connectionKey);

    public static bool WasTurnedOnHere(object connectionKey) => PriorOff.TryGetValue(connectionKey, out _);

    public static void Forget(object connectionKey) => PriorOff.Remove(connectionKey);

    /// <summary>Reads the consumer: true when ENABLED = 'YES'; null when it can't be read.</summary>
    public static async Task<bool?> IsOnAsync(DbaSession session, System.Data.Common.DbConnection conn, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, ReadSql);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is string s ? string.Equals(s, "YES", StringComparison.OrdinalIgnoreCase) : null;
    }
}
