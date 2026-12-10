using BifrostQL.Core.Model;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Test.Advisor;

/// <summary>Hand-built catalog tables shaped like the standard DBA fixture, for the advisor's pure tests.</summary>
internal static class AdvisorTables
{
    public static DbaNodeRef Ref(string id, string kind = DbaNodeKinds.Table) => new(kind, id);

    /// <summary>orders(id PK clustered, customer_id 500 distinct, status 3, total, created_at 20000), 20 000 rows.</summary>
    public static AdvisorTable Orders(BifrostDbProvider engine = BifrostDbProvider.SqlServer, params AdvisorIndex[] extra)
    {
        var clustered = engine is BifrostDbProvider.SqlServer or BifrostDbProvider.MySql or BifrostDbProvider.Sqlite;
        var pk = new AdvisorIndex(Ref("mssql:d5:o10:i1", DbaNodeKinds.Index), "pk_orders", [new DbaIndexKeyColumn("id", false)], [], true, true, clustered, false, BacksConstraint: true);
        return new AdvisorTable(Ref("mssql:d5:o10"), "dbo", "orders", 20_000, null,
        [
            new AdvisorColumn("id", 1, "int", 4, 4, 20_000),
            new AdvisorColumn("customer_id", 2, "int", 4, 4, 500),
            new AdvisorColumn("status", 3, "nvarchar", 12, 40, 3),
            new AdvisorColumn("total", 4, "decimal", 9, 9, 1_000),
            new AdvisorColumn("created_at", 5, "datetime2", 8, 8, 20_000),
        ],
        [pk, .. extra],
        clustered ? ["id"] : []);
    }

    public static AdvisorTable Lines() => new(Ref("mssql:d5:o11"), "dbo", "order_lines", 20_000, null,
    [
        new AdvisorColumn("id", 1, "int", 4, 4, 20_000),
        new AdvisorColumn("order_id", 2, "int", 4, 4, 20_000),
        new AdvisorColumn("sku", 3, "nvarchar", 20, 80, 200),
        new AdvisorColumn("qty", 4, "int", 4, 4, 5),
        new AdvisorColumn("price", 5, "decimal", 9, 9, 90),
    ],
    [new AdvisorIndex(Ref("mssql:d5:o11:i1", DbaNodeKinds.Index), "pk_lines", [new DbaIndexKeyColumn("id", false)], [], true, true, true, false, BacksConstraint: true)],
    ["id"]);

    public static AdvisorIndex Index(string name, int id, string[] keys, string[]? includes = null, string table = "mssql:d5:o10") =>
        new(Ref($"{table}:i{id}", DbaNodeKinds.Index), name, keys.Select(k => new DbaIndexKeyColumn(k, false)).ToList(), includes ?? [], false, false, false, false);

    public static AccessPattern Read(AdvisorTable t, string[] eq, string[] referenced, double executions = 100, string[]? range = null,
        DbaIndexKeyColumn[]? order = null, string fingerprint = "q1", bool selectsAll = false) =>
        new(t, eq, range ?? [], order ?? [], referenced.Concat(eq).Concat(range ?? []).Concat(order?.Select(o => o.Column) ?? []).ToHashSet(StringComparer.Ordinal), selectsAll, executions, fingerprint, "heuristic");

    public static AccessPattern Write(AdvisorTable t, double executions, string fingerprint = "w1") =>
        new(t, [], [], [], new HashSet<string>(StringComparer.Ordinal), false, executions, fingerprint, "heuristic", IsWrite: true);
}
