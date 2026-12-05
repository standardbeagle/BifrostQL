using BifrostQL.MySql;
using FluentAssertions;
using GraphQL;
using GraphQL.Execution;
using System.Text.Json;
using Xunit;

namespace BifrostQL.Integration.Test.FullIntegration;

/// <summary>
/// Real-MySQL roundtrip coverage for the integer family whose GraphQL type depends on more than
/// <c>information_schema.data_type</c>: the display width (<c>TINYINT(1)</c> is MySQL's BOOL, any
/// other TINYINT is an integer), the BIT width, and the UNSIGNED attribute. Each fact reads,
/// writes and filters through GraphQL and checks the stored value with direct SQL.
/// </summary>
[Collection("MySqlTypeRoundtrip")]
public sealed class MySqlTypeRoundtripTests : FullIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    public async Task InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql))
        {
            Skip.If(true, "BIFROST_TEST_MYSQL environment variable not set");
            return;
        }

        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "type_roundtrip");
        await base.InitializeAsync(new MySqlDbConnFactory(_db.ConnectionString), CreateSchemaAsync, SeedDataAsync);
    }

    public async Task DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    private static async Task CreateSchemaAsync(System.Data.Common.DbConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
CREATE TABLE int_kinds (
    id INT NOT NULL PRIMARY KEY,
    ti TINYINT NULL,
    tu TINYINT UNSIGNED NULL,
    flag TINYINT(1) NULL,
    yes_no BOOL NULL,
    b1 BIT(1) NULL,
    b8 BIT(8) NULL,
    su SMALLINT UNSIGNED NULL,
    iu INT UNSIGNED NULL
)
""";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "CREATE TABLE dec_keys (k DECIMAL(18,4) NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "CREATE TABLE floats (id INT NOT NULL PRIMARY KEY, f FLOAT NULL, d DOUBLE NULL)";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task SeedDataAsync(System.Data.Common.DbConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
INSERT INTO int_kinds (id, ti, tu, flag, yes_no, b1, b8, su, iu) VALUES
    (1, -128, 255, 1, 0, b'1', b'10101010', 65535, 4294967295),
    (2, 127, 0, 0, 1, b'0', b'00000001', 0, 0)
""";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "INSERT INTO dec_keys (k, label) VALUES (99999999999999.9999, 'big'), (0, 'zero'), (-1.5, 'neg')";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "INSERT INTO floats (id, f, d) VALUES (1, 1.17549435E-38, 2.2250738585072014E-308), (2, 3.40282e+38, 0.1)";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A TINYINT is an integer and only TINYINT(1)/BOOL and BIT(1) are booleans: -128 and 255 read
    /// back as numbers (they were refused INVALID_OPERATION when every TINYINT was Boolean), the
    /// BIT(1) value reads as a boolean, and a BIT(8) as its integer value.
    /// </summary>
    [SkippableFact]
    public async Task Read_TinyIntIsAnInteger_AndOnlyWidthOneIsABoolean()
    {
        var result = await ExecuteQueryAsync("query { int_kinds(filter: { id: { _eq: 1 } }) { data { ti tu flag yes_no b1 b8 } } }");

        var row = ExtractSingleRow(result, "int_kinds");
        row["ti"].GetInt32().Should().Be(-128);
        row["tu"].GetInt32().Should().Be(255);
        row["flag"].GetBoolean().Should().BeTrue();
        row["yes_no"].GetBoolean().Should().BeFalse();
        row["b1"].GetBoolean().Should().BeTrue();
        ReadInteger(row["b8"]).Should().Be(170);
    }

    /// <summary>The write half: values outside 0/1 are accepted and stored exactly.</summary>
    [SkippableFact]
    public async Task Write_TinyIntOutsideZeroOne_IsStoredExactly()
    {
        var write = await ExecuteQueryAsync(
            "mutation { int_kinds(insert: { id: 3, ti: -1, tu: 200, flag: true, yes_no: false, b1: true, b8: 129 }) }");
        write.Errors.Should().BeNullOrEmpty();

        await using var cmd = Connection.CreateCommand();
        cmd.CommandText = "SELECT CAST(ti AS CHAR), CAST(tu AS CHAR), CAST(flag AS CHAR), CAST(yes_no AS CHAR), CAST(b1 + 0 AS CHAR), CAST(b8 + 0 AS CHAR) FROM int_kinds WHERE id = 3";
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        Enumerable.Range(0, 6).Select(i => reader.GetString(i)).Should().Equal("-1", "200", "1", "0", "1", "129");
    }

    /// <summary>Filters take the column's integer values, not booleans.</summary>
    [SkippableFact]
    public async Task Filter_TinyIntOutsideZeroOne_FindsItsRow()
    {
        var signed = ExtractRows(await ExecuteQueryAsync("query { int_kinds(filter: { ti: { _eq: -128 } }) { data { id } } }"), "int_kinds");
        signed.Select(r => r["id"].GetInt32()).Should().Equal(1);

        var unsigned = ExtractRows(await ExecuteQueryAsync("query { int_kinds(filter: { tu: { _gt: 200 } }) { data { id } } }"), "int_kinds");
        unsigned.Select(r => r["id"].GetInt32()).Should().Equal(1);

        var flag = ExtractRows(await ExecuteQueryAsync("query { int_kinds(filter: { flag: { _eq: true } }) { data { id } } }"), "int_kinds");
        flag.Select(r => r["id"].GetInt32()).Should().Equal(1);
    }

    /// <summary>
    /// SMALLINT UNSIGNED and INT UNSIGNED take the next wider integer type: 65535 and 4294967295
    /// read back (they failed OVERFLOW as Short/Int), and are accepted on write and in filters.
    /// </summary>
    [SkippableFact]
    public async Task Unsigned_SmallIntAndInt_ReadWriteAndFilterTheirFullRange()
    {
        var row = ExtractSingleRow(await ExecuteQueryAsync("query { int_kinds(filter: { id: { _eq: 1 } }) { data { su iu } } }"), "int_kinds");
        ReadInteger(row["su"]).Should().Be(65535);
        ReadInteger(row["iu"]).Should().Be(4294967295);

        var write = await ExecuteQueryAsync("mutation { int_kinds(insert: { id: 4, su: 65534, iu: 4294967294 }) }");
        write.Errors.Should().BeNullOrEmpty(write.Errors is null ? "" : string.Join("; ", write.Errors.Select(e => e.Message)));
        await using (var cmd = Connection.CreateCommand())
        {
            cmd.CommandText = "SELECT CAST(su AS CHAR), CAST(iu AS CHAR) FROM int_kinds WHERE id = 4";
            await using var reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            new[] { reader.GetString(0), reader.GetString(1) }.Should().Equal("65534", "4294967294");
        }

        var su = ExtractRows(await ExecuteQueryAsync("query { int_kinds(filter: { su: { _gt: 65534 } }) { data { id } } }"), "int_kinds");
        su.Select(r => r["id"].GetInt32()).Should().Equal(1);
        var iu = ExtractRows(await ExecuteQueryAsync("query { int_kinds(filter: { iu: { _gt: 4294967294 } }) { data { id } } }"), "int_kinds");
        iu.Select(r => r["id"].GetInt32()).Should().Equal(1);
    }

    /// <summary>
    /// A float literal in a filter is bound exactly, not through a double: 99999999999999.9999 has
    /// 18 significant digits, and as a double it is 100000000000000, which MySQL compares with the
    /// DECIMAL(18,4) key exactly and so matched nothing. Its neighbour must still match nothing.
    /// </summary>
    [SkippableFact]
    public async Task Filter_DecimalKeyWithFourteenIntegerDigits_FindsExactlyItsRow()
    {
        var hit = ExtractRows(await ExecuteQueryAsync("query { dec_keys(filter: { k: { _eq: 99999999999999.9999 } }) { data { label } } }"), "dec_keys");
        hit.Select(r => r["label"].GetString()).Should().Equal("big");

        var neighbour = ExtractRows(await ExecuteQueryAsync("query { dec_keys(filter: { k: { _eq: 99999999999999.9998 } }) { data { label } } }"), "dec_keys");
        neighbour.Should().BeEmpty("99999999999999.9998 is a different key");

        var list = ExtractRows(await ExecuteQueryAsync("query { dec_keys(filter: { k: { _in: [99999999999999.9999, -1.5] } }, sort: [k_asc]) { data { label } } }"), "dec_keys");
        list.Select(r => r["label"].GetString()).Should().Equal("neg", "big");
    }

    /// <summary>
    /// A FLOAT reads back as the single it stores, not the six significant digits MySQL prints a
    /// FLOAT with in its text protocol (1.17549435E-38 came back as 1.17549E-38).
    /// </summary>
    [SkippableFact]
    public async Task Read_Float_KeepsEverySignificantDigitOfTheSingle()
    {
        var rows = ExtractRows(await ExecuteQueryAsync("query { floats(sort: [id_asc]) { data { id f d } } }"), "floats");
        rows.Select(r => (float)r["f"].GetDouble()).Should().Equal(1.17549435E-38f, 3.40282e+38f);
        rows.Select(r => r["d"].GetDouble()).Should().Equal(2.2250738585072014E-308, 0.1);
    }

    /// <summary>
    /// A negative zero written through GraphQL is stored as -0 in FLOAT and DOUBLE. MySqlConnector
    /// writes a -0.0 parameter as the text <c>-0</c>, which MySQL reads as the integer 0 (see the
    /// driver-only fact below), so the MySQL binder sends it as <c>-0e0</c>.
    /// </summary>
    [SkippableFact]
    public async Task Write_NegativeZero_IsStoredAsNegativeZero()
    {
        var write = await ExecuteQueryAsync("mutation { floats(insert: { id: 3, f: -0.0, d: -0.0 }) }");
        write.Errors.Should().BeNullOrEmpty(write.Errors is null ? "" : string.Join("; ", write.Errors.Select(e => e.Message)));

        (await StoredZeroSignsAsync(3)).Should().Equal("-0", "-0");
    }

    /// <summary>
    /// The driver-only repro behind <see cref="Write_NegativeZero_IsStoredAsNegativeZero"/>: with no
    /// BifrostQL code in the path, MySqlConnector binds -0.0 so MySQL stores +0, while the literal
    /// <c>-0e0</c> (and the text parameter "-0e0") stores -0.
    /// </summary>
    [SkippableFact]
    public async Task Driver_BindsNegativeZeroAsPositiveZero_AndTheTextMinusZeroE0AsNegativeZero()
    {
        await using (var cmd = Connection.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO floats (id, f, d) VALUES (10, @f, @d), (11, @ft, @dt)";
            AddParameter(cmd, "@f", -0.0f);
            AddParameter(cmd, "@d", -0.0d);
            AddParameter(cmd, "@ft", "-0e0");
            AddParameter(cmd, "@dt", "-0e0");
            await cmd.ExecuteNonQueryAsync();
        }

        (await StoredZeroSignsAsync(10)).Should().Equal("0", "0");
        (await StoredZeroSignsAsync(11)).Should().Equal("-0", "-0");
    }

    private async Task<string[]> StoredZeroSignsAsync(int id)
    {
        await using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"SELECT CAST(f AS CHAR), CAST(d AS CHAR) FROM floats WHERE id = {id}";
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return [reader.GetString(0), reader.GetString(1)];
    }

    private static void AddParameter(System.Data.Common.DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static long ReadInteger(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? long.Parse(value.GetString()!, System.Globalization.CultureInfo.InvariantCulture) : value.GetInt64();

    private static Dictionary<string, JsonElement> ExtractSingleRow(ExecutionResult result, string tableName)
    {
        var rows = ExtractRows(result, tableName);
        rows.Should().ContainSingle();
        return rows[0];
    }

    private static List<Dictionary<string, JsonElement>> ExtractRows(ExecutionResult result, string tableName)
    {
        result.Errors.Should().BeNullOrEmpty(result.Errors is null ? "" : string.Join("; ", result.Errors.Select(e => e.Message + " " + e.InnerException?.Message)));
        result.Data.Should().NotBeNull();

        var root = (Dictionary<string, object?>)((RootExecutionNode)result.Data!).ToValue()!;
        root.Should().ContainKey(tableName);
        var json = JsonSerializer.Serialize(root[tableName]);
        var paged = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        return JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(paged["data"].GetRawText())!;
    }
}
