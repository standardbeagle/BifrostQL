using static BifrostQL.Integration.Test.Scenarios.TypeMuseum.KnownBug;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

// The BifrostQL bugs each engine's museum exposes and this scenario does not fix. Each is
// asserted, unexcluded, by the KnownBug theory (skipped as "BUG: ..." unless TYPEMUSEUM_RUN_BUGS=1);
// the main facts leave its cells out so they keep guarding everything else.

internal static class SharedBugs
{
    /// <summary>A binary key: filters and key lookups bind the base64 text the reads emit.</summary>
    public static KnownBug BinaryKey(string table, bool grpc) => new("binary-key-filter",
        "A filter or key lookup on a binary key binds the base64 text the reads emit, not its bytes: GraphQL _eq and OData eq find nothing, RESP cannot address the row and gRPC Get answers NOT_FOUND",
        ["keys-graphql", "keys-odata", "keys-resp", .. grpc ? new[] { "keys-grpc" } : []],
        [("graphql-key", table, "0"), ("graphql-key", table, "1"),
         ("odata-key", table, "0"), ("odata-key", table, "1"),
         ("resp-table", table, "*"),
         .. grpc ? new[] { ("grpc-key", table, "0"), ("grpc-key", table, "1") } : []]);
}

public sealed partial class SqlServerMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs =>
    [
        new("sqlserver-datetime-text",
            "SQL Server datetime/smalldatetime: a value with more than three fraction digits (the form GraphQL reads return) is bound as text and fails DATABASE_ERROR on write and in GraphQL filters",
            ["write", "filters"],
            [("write", "*", "c_datetime"), ("graphql-filter", "c_datetime", "*"), ("graphql-filter", "c_smalldatetime", "*")]),
        new("sqlserver-real-filter",
            "SQL Server real: _eq/_in bind a float(53) parameter, so a real value that is not exactly a double (1.17549435E-38) matches nothing",
            ["filters"],
            [("graphql-filter", "c_real", "*"), ("odata-filter", "c_real", "*")]),
        SharedBugs.BinaryKey("k_varbinary", grpc: true),
    ];
}

public sealed partial class PostgresMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs =>
    [
        new("pg-typed-text-write",
            "PostgreSQL: a GraphQL write to an xml, enum or point column binds text without a cast and fails DATABASE_ERROR (\"column is of type xml but expression is of type text\")",
            ["write"],
            [("write", "*", "c_xml"), ("write", "*", "c_mood"), ("write", "*", "c_point")]),
        new("pg-composite-insert",
            "PostgreSQL: an insert into a composite-key table with no sequence (uuid+timestamp, numeric+varchar) fails DATABASE_ERROR: the dialect reads the new key with lastval(), undefined in the session",
            ["write"],
            [("write", "*", "k_uuid_dt"), ("write", "*", "k_dec_str")]),
        new("pg-bytea-hex",
            "PostgreSQL: bytea reads as the \\x hex text of the text projection, not base64 like every other engine, on GraphQL, OData, MCP, RESP and the binary WebSocket; a bytea key does not resolve through them",
            ["graphql", "ws", "odata", "mcp", "resp", "keys-graphql", "keys-odata", "keys-resp", "culture"],
            [.. AllRows("graphql", "c_bytea", "c_bytealong"), .. AllRows("binary-ws", "c_bytea", "c_bytealong"),
             .. AllRows("odata", "c_bytea", "c_bytealong"), .. AllRows("mcp", "c_bytea", "c_bytealong"),
             .. AllRows("resp", "c_bytea", "c_bytealong"),
             ("graphql-table", "k_bytea", "*"), ("odata-table", "k_bytea", "*"), ("resp-table", "k_bytea", "*"),
             ("graphql-key", "k_bytea", "0"), ("graphql-key", "k_bytea", "1"), ("odata-key", "k_bytea", "0"), ("odata-key", "k_bytea", "1")]),
        SharedBugs.BinaryKey("k_bytea", grpc: true),
        new("nonfinite-json",
            "A NaN or ±Infinity in a float column breaks every JSON door: GraphQL answers an empty body, OData/MCP/RESP/binary WS an internal error (JSON has no number for them)",
            ["nonfinite"],
            [], BrokenDoors: ["nonfinite"]),
        new("pg-year1-key",
            "PostgreSQL: a year-0001 date/timestamp key does not resolve through GraphQL/OData filters, gRPC Get or RESP GET (the bound DateTime.MinValue becomes -infinity)",
            ["keys-graphql", "keys-odata", "keys-grpc", "keys-resp"],
            [("graphql-key", "k_uuid_dt", "2"), ("odata-key", "k_uuid_dt", "2"),
             ("grpc-key", "k_date", "0"), ("grpc-key", "k_uuid_dt", "2"),
             ("resp-key", "k_timestamp", "0"), ("resp-key", "k_date", "0"),
             ("resp-scan", "0001-01-01T00:00:00.0000000", "k"), ("resp-scan", "0001-01-01T00:00:00.0000000", "label"),
             ("resp-scan", "0001-01-01", "k"), ("resp-scan", "0001-01-01", "label"),
             ("resp-scan", "?k_timestamp:00010101T000000", "!row"), ("resp-scan", "?k_date:00010101T000000", "!row")]),
    ];
}

public sealed partial class MySqlMuseum
{
    private static readonly string[] TinyInts = ["c_tinyint", "c_tinyint_u", "c_bit"];

    public override IReadOnlyList<KnownBug> KnownBugs =>
    [
        new("mysql-tinyint-boolean",
            "MySQL: every TINYINT (signed or unsigned, any width) and BIT(1) is typed GraphQL Boolean, so values other than 0/1 fail to read (INVALID_OPERATION), are refused on write and in filters, and the binary WebSocket read faults",
            ["write", "graphql", "ws", "filters", "culture"],
            [.. AllRows("write", TinyInts), .. AllRows("graphql", TinyInts),
             .. TinyInts.Select(c => ("graphql-filter", c, "*")), .. TinyInts.Select(c => ("odata-filter", c, "*"))],
            BrokenDoors: ["binary-ws"]),
        new("mysql-unsigned-overflow",
            "MySQL: SMALLINT/INT UNSIGNED are typed Short/Int, so values above the signed range overflow on read (OVERFLOW) and are refused on write",
            ["write", "graphql", "filters"],
            [.. AllRows("write", "c_smallint_u", "c_int_u"), .. AllRows("graphql", "c_smallint_u", "c_int_u"),
             ("graphql-filter", "c_smallint_u", "*"), ("graphql-filter", "c_int_u", "*"),
             ("odata-filter", "c_smallint_u", "*"), ("odata-filter", "c_int_u", "*")]),
        new("bool-as-number",
            "A boolean column (MySQL BIT(1)) reads as the number 0/1 on OData, MCP and RESP while GraphQL says true/false",
            ["odata", "mcp", "resp", "culture"],
            [.. AllRows("odata", "c_bit"), .. AllRows("mcp", "c_bit"), .. AllRows("resp", "c_bit")]),
        new("mysql-bigint-unsigned",
            "MySQL: a BIGINT UNSIGNED value above long.MaxValue is refused by OData $filter (400 not an integer) and by RESP key parsing",
            ["keys-odata", "keys-resp", "filters"],
            [("odata-key", "k_bigint_u", "1"), ("resp-table", "k_bigint_u", "*"), ("odata-filter", "c_bigint_u", "*")]),
        SharedBugs.BinaryKey("k_varbinary", grpc: false),
        new("mysql-float-precision",
            "MySQL: a FLOAT column reads back rounded to six significant digits (1.1754944E-38 as 1.17549E-38) on every door, the text form MySQL prints a FLOAT in",
            ["graphql", "odata", "pgtext", "mcp", "resp", "culture"],
            [.. AllRows("graphql", "c_float"), .. AllRows("odata", "c_float"), .. AllRows("pgwire-text", "c_float"),
             .. AllRows("mcp", "c_float"), .. AllRows("resp", "c_float"), .. AllRows("binary-ws", "c_float"), .. AllRows("grpc", "c_float")]),
        new("mysql-negative-zero",
            "MySQL: a negative zero written through GraphQL (-0.0) is stored as +0 in FLOAT and DOUBLE (suspected: the bound -0.0 reaches the server as the integer text -0; not isolated to BifrostQL)",
            ["write"],
            [("write", "2", "c_float"), ("write", "2", "c_double")]),
        new("mysql-decimal-key",
            "MySQL: a GraphQL _eq on a DECIMAL(18,4) key with 14 integer digits (99999999999999.9999) finds nothing",
            ["keys-graphql"],
            [("graphql-key", "k_decimal", "2")]),
        new("grpc-mysql-types",
            "gRPC on MySQL: TIMESTAMP is mapped to bytes and unsigned integers overflow their proto type, so List and Get fail Internal",
            ["grpc", "keys-grpc", "culture"],
            [], BrokenDoors: ["grpc"]),
    ];
}

public sealed partial class SqliteMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs =>
    [
        new("bool-as-number",
            "A boolean column (SQLite BOOLEAN) reads as the number 0/1 on OData, MCP and RESP while GraphQL says true/false",
            ["odata", "mcp", "resp", "culture"],
            [.. AllRows("odata", "c_bool"), .. AllRows("mcp", "c_bool"), .. AllRows("resp", "c_bool")]),
        SharedBugs.BinaryKey("k_blob", grpc: true),
        new("grpc-sqlite-real-float32",
            "gRPC on SQLite: REAL (an 8-byte double) is mapped to proto float, so ±1.7976931348623157E+308 arrive as ±Infinity and 5E-324 as 0",
            ["grpc", "culture"],
            [.. AllRows("grpc", "c_real")]),
        new("sqlite-datetime-text",
            "SQLite: DATETIME is stored as text, and filters and key lookups compare the text, not the instant: GraphQL/OData range and equality filters disagree with the instant order, and datetime keys do not resolve through OData, gRPC Get or RESP",
            ["filters", "keys-odata", "keys-grpc", "keys-resp"],
            [("graphql-filter", "c_datetime", "*"), ("odata-filter", "c_datetime", "*"),
             ("odata-key", "k_datetime", "0"), ("odata-key", "k_uuid_dt", "2"),
             ("grpc-key", "k_datetime", "0"), ("grpc-key", "k_datetime", "1"), ("grpc-key", "k_datetime", "2"),
             ("grpc-key", "k_uuid_dt", "0"), ("grpc-key", "k_uuid_dt", "1"), ("grpc-key", "k_uuid_dt", "2"),
             ("resp-table", "k_datetime", "*"), ("resp-table", "k_uuid_dt", "*")]),
        new("nonfinite-json",
            "A ±Infinity in a float column breaks every JSON door: GraphQL answers an empty body, OData/MCP/RESP/binary WS an internal error (JSON has no number for them)",
            ["nonfinite"],
            [], BrokenDoors: ["nonfinite"]),
    ];
}
