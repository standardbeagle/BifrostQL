using System.Data;
using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.SqlServer;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// SQL Server create/drop index (spec 2f): <c>CREATE NONCLUSTERED INDEX [ix] ON [s].[t] ([a], [b]
/// DESC) INCLUDE ([c]) [WHERE [x] IS NOT NULL] WITH (FILLFACTOR = n, DATA_COMPRESSION = PAGE,
/// ONLINE = ON, SORT_IN_TEMPDB = ON)</c>. ONLINE only on editions that have it (Enterprise,
/// Developer, Azure); a read-mostly suggestion defaults to FILLFACTOR 100 and PAGE compression
/// (every edition since 2016 SP1). <c>DROP INDEX [ix] ON [s].[t]</c>. ALTER on the table is
/// probed with HAS_PERMS_BY_NAME on the catalog's own quoted name.
/// </summary>
public sealed class SqlServerIndexDdl : IndexDdlBase
{
    internal const string AlterPermissionSql = """
        SELECT HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(t.name), N'OBJECT', N'ALTER')
          FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
         WHERE t.object_id = @o
        """;

    public const string OfflineWarning = "This edition cannot build indexes online: the table is locked against writes until the build finishes.";

    protected override IAdvisorCatalog Catalog { get; } = new SqlServerAdvisorCatalog();

    protected override (IReadOnlyList<string>, bool) Create(DbaSession session, AdvisorTable table, string name, IReadOnlyList<DbaIndexKeyColumn> keys,
        IReadOnlyList<string> includes, DbaIndexFilter? filter, DbaDdlOptions options, bool readMostly, List<string> warnings)
    {
        var onlineAvailable = session.Capabilities.Has(DbaCapabilityFlags.OnlineIndexOps);
        var online = options.Online ?? onlineAvailable;
        if (online && !onlineAvailable)
        {
            online = false;
            warnings.Add(OfflineWarning);
        }
        else if (!online)
            warnings.Add(onlineAvailable ? "Without ONLINE the table is locked against writes until the build finishes." : OfflineWarning);
        var fill = options.FillFactor ?? (readMostly ? 100 : null);
        var compression = options.Compression ?? (readMostly && session.Capabilities.MajorVersion is 0 or >= 13 ? "page" : null);
        if (compression is "page" or "row")
            warnings.Add("Compressed pages cost CPU on every write and save reads and memory: best on read-mostly tables.");
        return ([RenderCreate(SqlServerDialect.Instance, table.Schema, table.Name, name, keys, includes, filter, fill, compression, online)], true);
    }

    /// <summary>The CREATE INDEX text (pure: golden tests feed it hostile names).</summary>
    public static string RenderCreate(ISqlDialect d, string schema, string table, string name, IReadOnlyList<DbaIndexKeyColumn> keys,
        IReadOnlyList<string> includes, DbaIndexFilter? filter, int? fillFactor, string? compression, bool online)
    {
        var sql = $"CREATE NONCLUSTERED INDEX {d.EscapeIdentifier(name)} ON {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)} ({KeyList(d, keys)})";
        if (includes.Count > 0)
            sql += $" INCLUDE ({NameList(d, includes)})";
        if (filter is not null)
            sql += $" WHERE {d.EscapeIdentifier(filter.Column)} IS NOT NULL";
        var with = new List<string>();
        if (fillFactor is { } ff)
            with.Add("FILLFACTOR = " + ff.ToString(CultureInfo.InvariantCulture));
        if (compression is "page" or "row" or "none")
            with.Add("DATA_COMPRESSION = " + compression.ToUpperInvariant());
        if (online)
            with.Add("ONLINE = ON");
        with.Add("SORT_IN_TEMPDB = ON");
        return sql + " WITH (" + string.Join(", ", with) + ")";
    }

    public static string RenderDrop(ISqlDialect d, string schema, string table, string name) =>
        $"DROP INDEX {d.EscapeIdentifier(name)} ON {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)}";

    protected override (IReadOnlyList<string>, bool) Drop(DbaSession session, IReadOnlyList<(AdvisorTable Table, AdvisorIndex Index)> indexes, DbaDdlOptions options, List<string> warnings) =>
        (indexes.Select(x => RenderDrop(SqlServerDialect.Instance, x.Table.Schema, x.Table.Name, x.Index.Name)).ToList(), true);

    protected override async Task<string?> ObjectPermissionAsync(DbaSession session, DbConnection conn, AdvisorTable table, CancellationToken ct)
    {
        var objectId = DbaNodeRefCodec.Parse(table.Ref, Core.Model.BifrostDbProvider.SqlServer).Number('o');
        await using var cmd = session.Command(conn, AlterPermissionSql);
        AdvisorCatalogs.Param(cmd, "@o", (int)objectId, DbType.Int32);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is int i && i == 1 ? null : "Your login does not have ALTER on this table.";
    }
}
