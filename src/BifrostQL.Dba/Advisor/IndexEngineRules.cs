using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Model;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// What each engine allows in an index (spec 2f "Platform DDL"): key byte and column limits,
/// whether INCLUDE exists (SQL Server; Postgres 11+), whether secondaries carry the primary key
/// implicitly (InnoDB, SQLite's rowid: "extended keys"), the identifier length limit for generated
/// names, and a per-row overhead for size estimates. One record per engine, so the advisor and the
/// DDL renderers read the same numbers.
/// </summary>
public sealed record IndexEngineRules(
    BifrostDbProvider Engine,
    int? MaxKeyBytes,
    int? MaxKeyColumns,
    int? MaxTotalColumns,
    bool SupportsInclude,
    bool ExtendedKeys,
    int? MaxNameLength,
    int RowOverheadBytes,
    double DefaultFill)
{
    public static IndexEngineRules For(BifrostDbProvider engine, int majorVersion = 0) => engine switch
    {
        // Nonclustered key: 1700 bytes and 32 key columns (2016+); INCLUDE up to 1023 columns.
        BifrostDbProvider.SqlServer => new(engine, 1700, 32, 1023, true, false, 128, 11, 1.0),
        // INDEX_MAX_KEYS 32 counts INCLUDE columns too; a btree tuple must fit a third of a page.
        // INCLUDE arrived in 11 (majorVersion 0 = unknown: assume a supported server).
        BifrostDbProvider.PostgreSql => new(engine, 2704, 32, 32, majorVersion is 0 or >= 11, false, 63, 16, 0.9),
        // InnoDB DYNAMIC rows: 3072-byte keys, 16 columns; secondaries end with the PK.
        BifrostDbProvider.MySql => new(engine, 3072, 16, 16, false, true, 64, 13, 15d / 16d),
        // No practical limit; the rowid rides along in every index entry.
        _ => new(engine, null, null, null, false, true, null, 6, 1.0),
    };

    /// <summary>
    /// The generated name <c>ix_&lt;table&gt;_&lt;cols&gt;</c>, made of identifier characters only,
    /// cut to the engine's limit with an 8-hex SHA-256 suffix of the full name when it is too long
    /// (spec 2f: generated names only in v1, open decision 5).
    /// </summary>
    public string IndexName(string table, IEnumerable<string> keyColumns, IEnumerable<string>? includeColumns = null)
    {
        var parts = new List<string> { "ix", Clean(table) };
        parts.AddRange(keyColumns.Select(Clean));
        var full = string.Join('_', parts);
        if (includeColumns is not null && includeColumns.Any())
            full += "_cov";
        if (MaxNameLength is not { } max || full.Length <= max)
            return full;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..8].ToLowerInvariant();
        return full[..(max - 9)].TrimEnd('_') + "_" + hash;
    }

    private static string Clean(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        var cleaned = sb.ToString().Trim('_');
        return cleaned.Length == 0 ? "c" : cleaned;
    }

    /// <summary>A size estimate of the index: entries × (columns + per-row overhead + implicit key) ÷ fill.</summary>
    public long EstimateBytes(AdvisorTable table, IEnumerable<string> columns, bool readMostly)
    {
        var width = columns.Sum(c => table.Column(c)?.AvgBytes ?? 8)
                    + RowOverheadBytes
                    + table.ImplicitColumns.Sum(c => table.Column(c)?.AvgBytes ?? 8);
        var fill = readMostly ? 1.0 : DefaultFill;
        var leaf = Math.Max(1, table.Rows) * (double)width / fill;
        // Non-leaf levels are about 1% of the leaf; round up to whole 8 KiB pages.
        var pages = Math.Ceiling(leaf * 1.01 / 8096d);
        return (long)Math.Max(8192, pages * 8192);
    }

    /// <summary>The build class a preview shows: by the table's size, since a build reads it all.</summary>
    public static string BuildClass(double tableBytes) => tableBytes switch
    {
        < 200d * 1024 * 1024 => "seconds",
        < 20d * 1024 * 1024 * 1024 => "minutes",
        _ => "hours",
    };
}
