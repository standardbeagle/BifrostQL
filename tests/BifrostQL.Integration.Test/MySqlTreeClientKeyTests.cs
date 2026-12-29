using System.Text.Json;
using BifrostQL.Integration.Test.FullIntegration;
using BifrostQL.MySql;
using FluentAssertions;
using GraphQL.SystemTextJson;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A <c>save</c> whose new parents carry the key the caller gave them, on MySQL, where
/// <c>LAST_INSERT_ID()</c> says nothing about such a key: each child takes the key from its own
/// parent's row, also below a parent that shares its key with the row above it.
/// </summary>
[Collection("MySqlTreeClientKey")]
public sealed class MySqlTreeClientKeyTests : FullIntegrationTestBase, IAsyncLifetime
{
    private const string Doc = "6f1d2c1e-0000-4000-8000-000000000001";

    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql))
            return;

        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "tree_client_key");
        await base.InitializeAsync(new MySqlDbConnFactory(_db.ConnectionString), conn => ExecAsync(conn,
            "CREATE TABLE docs (id VARCHAR(36) PRIMARY KEY, name VARCHAR(50) NOT NULL)",
            """
            CREATE TABLE details (doc_id VARCHAR(36) PRIMARY KEY, name VARCHAR(50) NOT NULL,
                CONSTRAINT fk_details_docs FOREIGN KEY (doc_id) REFERENCES docs(id))
            """,
            """
            CREATE TABLE detail_lines (id INT AUTO_INCREMENT PRIMARY KEY, detail_id VARCHAR(36) NOT NULL, name VARCHAR(50) NOT NULL,
                CONSTRAINT fk_lines_details FOREIGN KEY (detail_id) REFERENCES details(doc_id))
            """), _ => Task.CompletedTask);
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Fact]
    public async Task Save_LinksEachLevelToTheKeyTheCallerGave()
    {
        Assert.SkipWhen(_db is null, "BIFROST_TEST_MYSQL not set");

        await RunAsync($"mutation {{ docs(save: {{ _op: insert, id: \"{Doc}\", name: \"d\", details: [{{ name: \"x\", detail_lines: [{{ name: \"l\" }}] }}] }}) }}");

        var json = await RunAsync("{ detail_lines { data { detail_id } } }");
        json.GetProperty("data").GetProperty("detail_lines").GetProperty("data").EnumerateArray()
            .Select(line => line.GetProperty("detail_id").GetString()).Should().Equal(Doc);
    }

    private async Task<JsonElement> RunAsync(string query)
    {
        var json = JsonDocument.Parse(new GraphQLSerializer().Serialize(await ExecuteQueryAsync(query))).RootElement;
        json.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());
        return json;
    }

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, params string[] statements)
    {
        foreach (var sql in statements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
