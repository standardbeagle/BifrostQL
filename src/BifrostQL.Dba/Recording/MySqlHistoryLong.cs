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
/// back off. A crash leaves it on: the next connection's capability sweep reports it
/// (<c>mysqlHistoryLongLeftOn</c>) and the pane offers the restore preview.</para>
/// </summary>
public static class MySqlHistoryLong
{
    public const string ConsumerName = "events_statements_history_long";

    /// <summary>What a recording that will restore the consumer reports as its server session (the sweep leaves it alone).</summary>
    public const string OwnedMarker = "mysql:" + ConsumerName;

    public const string ReadSql = "SELECT ENABLED FROM performance_schema.setup_consumers WHERE NAME = 'events_statements_history_long'";
    public const string OnSql = "UPDATE performance_schema.setup_consumers SET ENABLED = 'YES' WHERE NAME = 'events_statements_history_long'";
    public const string OffSql = "UPDATE performance_schema.setup_consumers SET ENABLED = 'NO' WHERE NAME = 'events_statements_history_long'";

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
