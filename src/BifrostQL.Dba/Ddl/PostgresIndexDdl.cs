using System.Data;
using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.Ngsql;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// PostgreSQL create/drop index (spec 2f): <c>CREATE INDEX CONCURRENTLY "ix" ON "s"."t" ("a", "b"
/// DESC) INCLUDE ("c") [WITH (fillfactor = 100)] [WHERE "x" IS NOT NULL]</c>. INCLUDE needs 11+;
/// before that the covered columns trail the key. CONCURRENTLY (the default) runs outside a
/// transaction and keeps the table writable; a cancelled or failed concurrent build leaves an
/// INVALID index, which the advisor then lists as a drop candidate. Only the table's owner (or a
/// member of the owning role) may create or drop its indexes.
/// </summary>
public sealed class PostgresIndexDdl : IndexDdlBase
{
    internal const string OwnerSql = "SELECT pg_has_role(current_user, c.relowner, 'USAGE') FROM pg_class c WHERE c.oid = @r::bigint::oid";

    public const string ConcurrentlyWarning =
        "CREATE INDEX CONCURRENTLY keeps the table writable but waits for running transactions. If it is cancelled or fails it leaves an INVALID index; analyze again to see it as a drop candidate.";

    protected override IAdvisorCatalog Catalog { get; } = new PostgresAdvisorCatalog();

    protected override (IReadOnlyList<string>, bool) Create(DbaSession session, AdvisorTable table, string name, IReadOnlyList<DbaIndexKeyColumn> keys,
        IReadOnlyList<string> includes, DbaIndexFilter? filter, DbaDdlOptions options, bool readMostly, List<string> warnings)
    {
        var concurrently = options.Concurrently ?? true;
        warnings.Add(concurrently ? ConcurrentlyWarning : "Without CONCURRENTLY the build blocks writes to the table until it finishes.");
        var supportsInclude = session.Capabilities.MajorVersion is 0 or >= 11;
        if (!supportsInclude && includes.Count > 0)
            warnings.Add("This server is older than PostgreSQL 11, which has no INCLUDE: the covered columns are added to the key instead.");
        var fill = options.FillFactor ?? (readMostly ? 100 : null);
        return ([RenderCreate(PostgresDialect.Instance, table.Schema, table.Name, name, keys, includes, filter, fill, concurrently, supportsInclude)], !concurrently);
    }

    public static string RenderCreate(ISqlDialect d, string schema, string table, string name, IReadOnlyList<DbaIndexKeyColumn> keys,
        IReadOnlyList<string> includes, DbaIndexFilter? filter, int? fillFactor, bool concurrently, bool supportsInclude)
    {
        var keyList = supportsInclude ? keys : [.. keys, .. includes.Select(c => new DbaIndexKeyColumn(c, false))];
        var sql = $"CREATE INDEX {(concurrently ? "CONCURRENTLY " : "")}{d.EscapeIdentifier(name)} ON {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)} ({KeyList(d, keyList)})";
        if (supportsInclude && includes.Count > 0)
            sql += $" INCLUDE ({NameList(d, includes)})";
        if (fillFactor is { } ff)
            sql += " WITH (fillfactor = " + ff.ToString(CultureInfo.InvariantCulture) + ")";
        if (filter is not null)
            sql += $" WHERE {d.EscapeIdentifier(filter.Column)} IS NOT NULL";
        return sql;
    }

    public static string RenderDrop(ISqlDialect d, string schema, string name, bool concurrently) =>
        $"DROP INDEX {(concurrently ? "CONCURRENTLY " : "")}{d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(name)}";

    protected override (IReadOnlyList<string>, bool) Drop(DbaSession session, IReadOnlyList<(AdvisorTable Table, AdvisorIndex Index)> indexes, DbaDdlOptions options, List<string> warnings)
    {
        var concurrently = options.Concurrently ?? true;
        if (concurrently)
            warnings.Add("DROP INDEX CONCURRENTLY runs outside a transaction and waits for running transactions on the table.");
        return (indexes.Select(x => RenderDrop(PostgresDialect.Instance, x.Table.Schema, x.Index.Name, concurrently)).ToList(), !concurrently);
    }

    protected override async Task<string?> ObjectPermissionAsync(DbaSession session, DbConnection conn, AdvisorTable table, CancellationToken ct)
    {
        var oid = DbaNodeRefCodec.Parse(table.Ref, Core.Model.BifrostDbProvider.PostgreSql).Number('r');
        await using var cmd = session.Command(conn, OwnerSql);
        AdvisorCatalogs.Param(cmd, "r", oid, DbType.Int64);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is true ? null : "Only the table's owner can create or drop its indexes.";
    }
}
