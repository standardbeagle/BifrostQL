using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.Sqlite;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// SQLite create/drop index (spec 2f): <c>CREATE INDEX "main"."ix" ON "t" ("a", "b" DESC, "c")
/// [WHERE "x" IS NOT NULL]</c>. SQLite has no INCLUDE: the covered columns trail the key and the
/// rowid rides along, and EXPLAIN QUERY PLAN then says <c>USING COVERING INDEX</c>. The schema
/// qualifies the index name, never the table. The build locks the database file.
/// </summary>
public sealed class SqliteIndexDdl : IndexDdlBase
{
    public const string LockWarning = "SQLite locks the whole database file while the index builds.";

    protected override IAdvisorCatalog Catalog { get; } = new SqliteAdvisorCatalog();

    protected override (IReadOnlyList<string>, bool) Create(DbaSession session, AdvisorTable table, string name, IReadOnlyList<DbaIndexKeyColumn> keys,
        IReadOnlyList<string> includes, DbaIndexFilter? filter, DbaDdlOptions options, bool readMostly, List<string> warnings)
    {
        warnings.Add(LockWarning);
        var columns = keys.Concat(includes.Select(c => new DbaIndexKeyColumn(c, false))).ToList();
        return ([RenderCreate(SqliteDialect.Instance, table.Schema, table.Name, name, columns, filter)], true);
    }

    public static string RenderCreate(ISqlDialect d, string schema, string table, string name, IReadOnlyList<DbaIndexKeyColumn> columns, DbaIndexFilter? filter)
    {
        var sql = $"CREATE INDEX {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(name)} ON {d.EscapeIdentifier(table)} ({KeyList(d, columns)})";
        return filter is null ? sql : sql + $" WHERE {d.EscapeIdentifier(filter.Column)} IS NOT NULL";
    }

    public static string RenderDrop(ISqlDialect d, string schema, string name) =>
        $"DROP INDEX {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(name)}";

    protected override (IReadOnlyList<string>, bool) Drop(DbaSession session, IReadOnlyList<(AdvisorTable Table, AdvisorIndex Index)> indexes, DbaDdlOptions options, List<string> warnings) =>
        (indexes.Select(x => RenderDrop(SqliteDialect.Instance, x.Table.Schema, x.Index.Name)).ToList(), true);
}
