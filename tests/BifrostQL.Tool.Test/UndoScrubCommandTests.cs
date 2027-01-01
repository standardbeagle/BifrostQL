using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
using BifrostQL.Tool.Commands;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Tool.Test;

/// <summary><c>bifrost undo-scrub</c>: clears what the undo store holds of rows the history calls erased.</summary>
public sealed class UndoScrubCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bifrost-undo-scrub-{Guid.NewGuid():N}");
    private string Connection => $"Data Source={Path.Combine(_dir, "app.db")}";

    public UndoScrubCommandTests()
    {
        Directory.CreateDirectory(_dir);
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        Scalar("""
            CREATE TABLE people (id INTEGER PRIMARY KEY, email TEXT NOT NULL, version INTEGER NOT NULL);
            CREATE TABLE history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL);
            CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL);
            CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, "table" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL);
            INSERT INTO history (entity, entity_id, op, changed_at) VALUES ('main.people', '{"id":1}', 'erase', '2026-02-01');
            INSERT INTO change_set_deltas (change_set_id, "table", pk, op, inverse_op, after_image, created_at) VALUES
                (1, 'main.people', '{"id":1}', 'insert', 'delete', '{"id":1,"email":"ann@example.com"}', '2026-01-01'),
                (2, 'main.people', '{"id":2}', 'insert', 'delete', '{"id":2,"email":"bob@example.com"}', '2026-01-01');
            """);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task ClearsTheErasedRow_AndSaysHowMany()
    {
        var (exit, json) = await RunAsync("undo-scrub", "--config", Config("main.people { deferrable: enabled; undo-window: 90d; concurrency-token: version; history: enabled }", ":root { history-table: main.history }"));

        exit.Should().Be(0, json.ToString());
        json.GetProperty("cleared").GetInt32().Should().Be(1);
        Scalar("SELECT COUNT(*) FROM change_set_deltas WHERE after_image LIKE '%ann%'").Should().Be(0L);
        Scalar("SELECT COUNT(*) FROM change_set_deltas WHERE after_image LIKE '%bob%'").Should().Be(1L);
    }

    [Theory]
    [InlineData("UNIQUEIDENTIFIER", "'0f8fad5b-d9cb-469f-a165-70867728950e'", "'7c9e6679-7425-40de-944b-e07fc1f90ae7'")]
    [InlineData("DATETIME", "'2026-01-01 00:00:00'", "'2026-01-02 00:00:00'")]
    [InlineData("TEXT", "'left'", "'gone'")]
    public async Task ClearsARowThatWentWithAnErasedOne_NotOneThatIsStillThere(string type, string left, string gone)
    {
        string Delta(string id) => $"(3, 'main.visits', '{{\"id\":{id.Replace('\'', '"')}}}', 'insert', 'delete', '{{\"id\":{id.Replace('\'', '"')},\"person_id\":1}}', '2026-01-01')";
        Scalar($"""
            PRAGMA foreign_keys = OFF;
            CREATE TABLE visits (id {type} PRIMARY KEY, person_id INTEGER NOT NULL REFERENCES people(id) ON DELETE CASCADE, version INTEGER NOT NULL);
            INSERT INTO visits VALUES ({left}, 1, 1);
            INSERT INTO change_set_deltas (change_set_id, "table", pk, op, inverse_op, after_image, created_at) VALUES {Delta(left)}, {Delta(gone)};
            """);
        const string deferrable = "{ deferrable: enabled; undo-window: 90d; concurrency-token: version; history: enabled }";

        var (exit, json) = await RunAsync("undo-scrub", "--config", Config($"main.people {deferrable}", $"main.visits {deferrable}", ":root { history-table: main.history }"));

        exit.Should().Be(0, json.ToString());
        json.GetProperty("cleared").GetInt32().Should().Be(2);
        Scalar($"SELECT COUNT(*) FROM change_set_deltas WHERE after_image LIKE '%' || {left} || '%'").Should().Be(1L);
        Scalar($"SELECT COUNT(*) FROM change_set_deltas WHERE after_image LIKE '%' || {gone} || '%'").Should().Be(0L);
    }

    [Fact]
    public async Task WithoutTheServersRules_ItRefuses()
    {
        var (exit, json) = await RunAsync("undo-scrub", "--config", Config());

        exit.Should().Be(1);
        json.GetProperty("error").GetString().Should().Contain("deferrable");
    }

    [Fact]
    public async Task AnUnknownOption_StopsIt()
    {
        var (exit, json) = await RunAsync("undo-scrub", "--dry-run", "--connection-string", Connection);

        exit.Should().Be(1);
        json.GetProperty("error").GetString().Should().Contain("--dry-run");
    }

    private string Config(params string[] rules)
    {
        var path = Path.Combine(_dir, "bifrostql.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            ConnectionStrings = new { bifrost = Connection },
            BifrostQL = new { Path = "/graphql", Metadata = rules },
        }));
        return path;
    }

    private static async Task<(int Exit, JsonElement Json)> RunAsync(params string[] args)
    {
        var writer = new StringWriter();
        var exit = await new CommandRouter().Register(new UndoScrubCommand())
            .ExecuteAsync(ToolConfig.Parse([.. args, "--json"]), new OutputFormatter(writer, jsonMode: true));
        return (exit, JsonDocument.Parse(writer.ToString()).RootElement);
    }

    private object? Scalar(string sql)
    {
        using var connection = new SqliteConnection(Connection);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
