using static BifrostQL.Integration.Test.Scenarios.TypeMuseum.KnownBug;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

// The BifrostQL bugs each engine's museum exposes and this scenario does not fix. Each is
// asserted, unexcluded, by the KnownBug theory (skipped as "BUG: ..." unless TYPEMUSEUM_RUN_BUGS=1);
// the main facts leave its cells out so they keep guarding everything else.

public sealed partial class SqlServerMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs =>
    [
        new("sqlserver-real-filter",
            "SQL Server real: _eq/_in bind a float(53) parameter, so a real value that is not exactly a double (1.17549435E-38) matches nothing",
            ["filters"],
            [("graphql-filter", "c_real", "*"), ("odata-filter", "c_real", "*")]),
    ];
}

public sealed partial class PostgresMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs => [];
}

public sealed partial class MySqlMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs =>
    [
        new("bool-as-number",
            "A boolean column (MySQL BIT(1)) reads as the number 0/1 on OData, MCP and RESP while GraphQL says true/false",
            ["odata", "mcp", "resp", "culture"],
            [.. AllRows("odata", "c_bit"), .. AllRows("mcp", "c_bit"), .. AllRows("resp", "c_bit")]),
    ];
}

public sealed partial class SqliteMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs =>
    [
    ];
}
