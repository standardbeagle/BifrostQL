using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// What the four catalogs share (spec 2a, 3.3): the tree's column sets, the cap+1 page, the one
/// "this object no longer exists" refusal, typed reads that tolerate each driver's numeric types,
/// and the permission-tolerant query runner that turns a refusal into a partial note.
/// </summary>
internal static class DbaCatalogKit
{
    /// <summary>The refusal when a ref no longer resolves. It carries no name: the ref is client-supplied.</summary>
    public const string GoneMessage = "This object no longer exists. Refresh the tree.";

    public const string NotATableMessage = "Exact counts are available for tables and partitions only.";

    public static readonly DbaColumnSpec ColRows = new("rows", "Rows", DbaUnit.Count);
    public static readonly DbaColumnSpec ColRowsEstimated = new("rows", "Rows", DbaUnit.Count, true);
    public static readonly DbaColumnSpec ColReserved = new("reservedBytes", "Reserved", DbaUnit.Bytes);
    public static readonly DbaColumnSpec ColUsed = new("usedBytes", "Used", DbaUnit.Bytes);
    public static readonly DbaColumnSpec ColData = new("dataBytes", "Data", DbaUnit.Bytes);
    public static readonly DbaColumnSpec ColIndex = new("indexBytes", "Indexes", DbaUnit.Bytes);
    public static readonly DbaColumnSpec ColFree = new("freeBytes", "Free", DbaUnit.Bytes);
    public static readonly DbaColumnSpec ColCompression = new("compression", "Compression", DbaUnit.Text);
    public static readonly DbaColumnSpec ColLastUsed = new("lastUsed", "Last used", DbaUnit.Time);

    /// <summary>Throws the client-caused lookup miss for <paramref name="node"/> (logged at Debug with the escaped id).</summary>
    public static Exception Gone(DbaNodeRef node, string site) =>
        BifrostErrorSink.LookupMiss(GoneMessage, $"dba-catalog: {LogText.Escape(node.Kind)} {LogText.Escape(node.Id)} no longer resolves.", site);

    /// <summary>A kind this level cannot expand or describe: the same refusal as a malformed ref.</summary>
    public static ArgumentException Unsupported() => new(DbaNodeRefCodec.InvalidMessage);

    /// <summary>The page from up to limit+1 fetched nodes: the sentinel row says there is more.</summary>
    public static DbaTreePage Page(IReadOnlyList<DbaNode> fetched, DbaTreeChildrenRequest request, IReadOnlyList<DbaColumnSpec> columns)
    {
        var truncated = fetched.Count > request.Limit;
        var nodes = truncated ? fetched.Take(request.Limit).ToArray() : fetched;
        return new DbaTreePage(nodes, columns, truncated, truncated ? request.Offset + request.Limit : null);
    }

    /// <summary>The section for a page: partial when some metric was refused.</summary>
    public static DbaSection<DbaTreePage> Section(DbaTreePage page, IReadOnlyList<DbaUnavailable> missing) =>
        DbaSection<DbaTreePage>.PartialOf(page, Distinct(missing));

    public static IReadOnlyList<DbaUnavailable> Distinct(IEnumerable<DbaUnavailable> missing) =>
        missing.DistinctBy(m => (m.Code, m.Sentence)).ToArray();

    /// <summary>Adds the paging parameters: <c>@off</c> and <c>@lim</c> (= limit + 1, the sentinel).</summary>
    public static void Paging(DbCommand cmd, DbaTreeChildrenRequest request)
    {
        DbaSession.Param(cmd, "@off", request.Offset);
        DbaSession.Param(cmd, "@lim", request.Limit + 1);
    }

    /// <summary>Runs <paramref name="sql"/> and maps every row.</summary>
    public static Task<List<T>> ReadAsync<T>(DbaSession session, DbConnection conn, string sql, Action<DbCommand>? bind, Func<Row, T> map, CancellationToken ct) =>
        // Catalog reads are read-only: a deadlock with another session's DDL is run again.
        DbaErrorClassifier.ReadAgainAsync(() => ReadOnceAsync(session, conn, sql, bind, map, ct), ct);

    private static async Task<List<T>> ReadOnceAsync<T>(DbaSession session, DbConnection conn, string sql, Action<DbCommand>? bind, Func<Row, T> map, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, sql);
        bind?.Invoke(cmd);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var row = new Row(reader);
        var list = new List<T>();
        while (await reader.ReadAsync(ct))
            list.Add(map(row));
        return list;
    }

    /// <summary>The first row mapped, or default when there is none.</summary>
    public static async Task<T?> FirstAsync<T>(DbaSession session, DbConnection conn, string sql, Action<DbCommand>? bind, Func<Row, T> map, CancellationToken ct)
    {
        var rows = await ReadAsync(session, conn, sql, bind, map, ct);
        return rows.Count == 0 ? default : rows[0];
    }

    /// <summary>
    /// Runs an optional read: a permission, extension or missing-object refusal comes back as
    /// null plus a <see cref="DbaUnavailable"/> in <paramref name="missing"/> worded by
    /// <paramref name="sentence"/>; anything else propagates.
    /// </summary>
    public static async Task<List<T>?> TryReadAsync<T>(
        DbaSession session, DbConnection conn, string sql, Action<DbCommand>? bind, Func<Row, T> map,
        List<DbaUnavailable> missing, string sentence, string? remedy, CancellationToken ct)
    {
        try
        {
            return await ReadAsync(session, conn, sql, bind, map, ct);
        }
        catch (DbException ex) when (Refused(ex, session.Engine, out var code))
        {
            missing.Add(new DbaUnavailable(code, sentence, remedy, DbaFeatures.Tree));
            return null;
        }
    }

    /// <summary>A refusal a catalog degrades on: permission/extension (the classifier) or an object this build lacks.</summary>
    public static bool Refused(DbException ex, BifrostDbProvider engine, out DbaReasonCode code)
    {
        if (DbaErrorClassifier.TryUnavailable(ex, engine, DbaFeatures.Tree, out var why) && why.Code != DbaReasonCode.Timeout)
        {
            code = why.Code;
            return true;
        }
        code = DbaReasonCode.FeatureOff;
        return ex switch
        {
            Npgsql.PostgresException pg => pg.SqlState is "42P01" or "42883",
            MySqlConnector.MySqlException my => (int)my.ErrorCode is 1146 or 1109,
            Microsoft.Data.Sqlite.SqliteException lite => lite.SqliteErrorCode == 1,
            Microsoft.Data.SqlClient.SqlException sql => sql.Number is 208,
            _ => false,
        };
    }

    public static DbaNode Node(DbaNodeRef reference, string name, bool hasChildren, DbaNodeMetrics metrics, IEnumerable<string>? badges = null, string? disabledReason = null) =>
        new(reference, name, hasChildren, metrics, badges?.Where(b => b is not null).Distinct(StringComparer.Ordinal).ToArray() ?? [], disabledReason);

    /// <summary>Badge list builder: adds <paramref name="badge"/> when <paramref name="on"/>.</summary>
    public static List<string> Badges(params (bool On, string Badge)[] flags) =>
        flags.Where(f => f.On).Select(f => f.Badge).ToList();

    public static string Bytes(long? bytes)
    {
        if (bytes is not { } b) return "unknown";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double v = b;
        var u = 0;
        while (Math.Abs(v) >= 1024 && u < units.Length - 1)
        {
            v /= 1024;
            u++;
        }
        return u == 0 ? $"{b.ToString(CultureInfo.InvariantCulture)} B" : $"{v.ToString(v >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture)} {units[u]}";
    }

    public static string Count(long? n) => n is { } v ? v.ToString("N0", CultureInfo.InvariantCulture) : "unknown";

    public static string? Iso(DateTime? t) => t?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    public static DbaProperty Prop(string label, string? value, DbaUnit? unit = null) => new(label, value, unit);

    public static DbaProperty Prop(string label, long? value, DbaUnit unit) =>
        new(label, value?.ToString(CultureInfo.InvariantCulture), unit);

    public static DbaProperty Prop(string label, bool? value) => new(label, value is null ? null : value.Value ? "yes" : "no");

    /// <summary>Times an exact count.</summary>
    public static async Task<DbaSection<DbaExactCountResponse>> CountAsync(DbaSession session, DbConnection conn, string sql, Action<DbCommand>? bind, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        await using var cmd = session.Command(conn, sql);
        bind?.Invoke(cmd);
        var value = await cmd.ExecuteScalarAsync(ct);
        return DbaSection<DbaExactCountResponse>.Ok(new DbaExactCountResponse(Convert.ToInt64(value, CultureInfo.InvariantCulture), started.ElapsedMilliseconds));
    }

    /// <summary>Typed, null-tolerant column reads over any driver's numeric types.</summary>
    internal sealed class Row(DbDataReader reader)
    {
        public bool IsNull(int i) => reader.IsDBNull(i);

        public long? Long(int i) => reader.IsDBNull(i) ? null : Convert.ToInt64(reader.GetValue(i), CultureInfo.InvariantCulture);

        public long LongOr(int i, long fallback) => Long(i) ?? fallback;

        public double? Double(int i) => reader.IsDBNull(i) ? null : Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture);

        public string? Str(int i) => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);

        public string StrOr(int i, string fallback) => Str(i) ?? fallback;

        public bool Bool(int i) => !reader.IsDBNull(i) && reader.GetValue(i) switch
        {
            bool b => b,
            string s => s is "1" or "t" or "true" or "YES" or "Y" or "yes",
            var v => Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0,
        };

        public DateTime? Time(int i) => reader.IsDBNull(i) ? null : reader.GetValue(i) switch
        {
            DateTime d => d,
            DateTimeOffset o => o.UtcDateTime,
            string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,
            _ => null,
        };

        public string? IsoTime(int i) => Iso(Time(i));
    }
}
