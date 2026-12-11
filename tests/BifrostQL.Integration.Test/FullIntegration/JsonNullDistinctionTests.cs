using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using FluentAssertions;
using GraphQL;
using GraphQL.Execution;
using Xunit;

namespace BifrostQL.Integration.Test.FullIntegration;

/// <summary>
/// H-34: a JSON column holding the JSON value <c>null</c> (Postgres <c>'null'::jsonb</c>,
/// MySQL <c>CAST('null' AS JSON)</c>) reads as null over GraphQL, like SQL NULL. The record
/// form sent every field on Save, so editing Tag alone wrote SQL NULL over the JSON null.
/// The editor now sends only the fields that changed, and tells the two nulls apart with a
/// <c>{meta: {_null: true}}</c> filter. These facts pin the server contract both rest on,
/// per engine: a sparse update leaves the JSON null alone, <c>_null</c> matches SQL NULL and
/// not JSON null, and (the control) an update that names the column with null does write
/// SQL NULL.
/// </summary>
public abstract class JsonNullDistinctionTestBase : FullIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    protected abstract TestEngine Engine { get; }
    protected abstract IDbConnFactory Factory(string connectionString);
    protected abstract string CreateTableSql { get; }
    protected abstract string SeedSql { get; }
    /// <summary>SQL returning 1 when row <c>@id</c>'s meta holds the JSON value null (not SQL NULL).</summary>
    protected abstract string IsJsonNullSql(int id);

    public async Task InitializeAsync()
    {
        Skip.IfNot(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));
        _db = await TestDatabases.CreateAsync(Engine, "json_null");
        await base.InitializeAsync(Factory(_db.ConnectionString), conn => RunAsync(conn, CreateTableSql), conn => RunAsync(conn, SeedSql));
    }

    public async Task DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    private static async Task RunAsync(System.Data.Common.DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private Task<string?> IsSqlNullAsync(int id) => ScalarAsync($"SELECT CASE WHEN meta IS NULL THEN 1 ELSE 0 END FROM json_note WHERE id = {id}");

    private static List<int> Ids(ExecutionResult result)
    {
        result.Errors.Should().BeNullOrEmpty();
        var root = (Dictionary<string, object?>)((RootExecutionNode)result.Data!).ToValue()!;
        var paged = (Dictionary<string, object?>)root["json_note"]!;
        return ((System.Collections.IList)paged["data"]!).Cast<Dictionary<string, object?>>()
            .Select(r => Convert.ToInt32(r["id"], System.Globalization.CultureInfo.InvariantCulture)).OrderBy(i => i).ToList();
    }

    [SkippableFact]
    public async Task Seed_HoldsAJsonNullAndASqlNull()
    {
        (await ScalarAsync(IsJsonNullSql(1))).Should().Be("1");
        (await IsSqlNullAsync(1)).Should().Be("0");
        (await IsSqlNullAsync(2)).Should().Be("1");
    }

    /// <summary>What the editor's Save now sends: the key and the changed field.</summary>
    [SkippableFact]
    public async Task SparseUpdate_LeavesTheJsonNullAJsonNull()
    {
        var write = await ExecuteQueryAsync(
            "mutation($d: Update_json_note) { json_note(update: $d) }",
            new Dictionary<string, object?> { ["d"] = new Dictionary<string, object?> { ["id"] = 1, ["tag"] = "renamed" } });
        write.Errors.Should().BeNullOrEmpty();

        (await ScalarAsync("SELECT tag FROM json_note WHERE id = 1")).Should().Be("renamed");
        (await IsSqlNullAsync(1)).Should().Be("0");
        (await ScalarAsync(IsJsonNullSql(1))).Should().Be("1");
    }

    /// <summary>
    /// The control, and what the form sent before: naming meta with null writes SQL NULL, so a
    /// client that echoes a read null destroys the JSON null. The sparse update above is the fix.
    /// </summary>
    [SkippableFact]
    public async Task UpdateThatNamesTheColumnWithNull_WritesSqlNull()
    {
        var write = await ExecuteQueryAsync(
            "mutation($d: Update_json_note) { json_note(update: $d) }",
            new Dictionary<string, object?> { ["d"] = new Dictionary<string, object?> { ["id"] = 1, ["tag"] = "renamed", ["meta"] = null } });
        write.Errors.Should().BeNullOrEmpty();

        (await IsSqlNullAsync(1)).Should().Be("1");
    }

    /// <summary>The null probe's contract: <c>_null: true</c> is SQL NULL only.</summary>
    [SkippableFact]
    public async Task NullFilter_MatchesSqlNullAndNotJsonNull()
    {
        Ids(await ExecuteQueryAsync("query { json_note(filter: { meta: { _null: true } }) { data { id } } }"))
            .Should().Equal(2);
        Ids(await ExecuteQueryAsync("query { json_note(filter: { meta: { _null: false } }) { data { id } } }"))
            .Should().Equal(1, 3);
    }

    /// <summary>Both nulls read as null on the wire, which is why the editor has to ask.</summary>
    [SkippableFact]
    public async Task Read_ReturnsNullForBoth()
    {
        var result = await ExecuteQueryAsync("query { json_note(sort: [id_asc]) { data { id meta } } }");
        result.Errors.Should().BeNullOrEmpty();
        var root = (Dictionary<string, object?>)((RootExecutionNode)result.Data!).ToValue()!;
        var rows = ((System.Collections.IList)((Dictionary<string, object?>)root["json_note"]!)["data"]!)
            .Cast<Dictionary<string, object?>>().ToList();
        rows[0]["meta"].Should().BeNull();
        rows[1]["meta"].Should().BeNull();
        rows[2]["meta"].Should().NotBeNull();
    }
}

[Collection("JsonNullDistinctionPostgres")]
public sealed class PostgresJsonNullDistinctionTests : JsonNullDistinctionTestBase
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override IDbConnFactory Factory(string connectionString) => new PostgresDbConnFactory(connectionString);
    protected override string CreateTableSql => "CREATE TABLE json_note (id INT PRIMARY KEY, tag VARCHAR(40), meta JSONB NULL);";
    protected override string SeedSql => "INSERT INTO json_note (id, tag, meta) VALUES (1, 'a', 'null'::jsonb), (2, 'b', NULL), (3, 'c', '{\"k\": 1}'::jsonb);";
    protected override string IsJsonNullSql(int id) => $"SELECT CASE WHEN jsonb_typeof(meta) = 'null' THEN 1 ELSE 0 END FROM json_note WHERE id = {id}";
}

[Collection("JsonNullDistinctionMySql")]
public sealed class MySqlJsonNullDistinctionTests : JsonNullDistinctionTestBase
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override IDbConnFactory Factory(string connectionString) => new MySqlDbConnFactory(connectionString);
    protected override string CreateTableSql => "CREATE TABLE json_note (id INT PRIMARY KEY, tag VARCHAR(40), meta JSON NULL);";
    protected override string SeedSql => "INSERT INTO json_note (id, tag, meta) VALUES (1, 'a', CAST('null' AS JSON)), (2, 'b', NULL), (3, 'c', JSON_OBJECT('k', 1));";
    protected override string IsJsonNullSql(int id) => $"SELECT CASE WHEN JSON_TYPE(meta) = 'NULL' THEN 1 ELSE 0 END FROM json_note WHERE id = {id}";
}
