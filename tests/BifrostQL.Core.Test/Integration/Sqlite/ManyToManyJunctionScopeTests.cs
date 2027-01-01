using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A many-to-many collection walks source -> junction -> target. The junction is a
/// table with its own read filters: a soft-deleted junction row (a revoked membership)
/// is not a live association, so the target it pointed to must not appear in the
/// collection, on the paged and the flat shape alike. Only the TARGET's filter used
/// to be applied; the junction was joined bare.
/// </summary>
public sealed class ManyToManyJunctionScopeTests : IAsyncLifetime
{
    private readonly string ConnString = $"Data Source=bifrost_m2m_junction_scope_test_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("CREATE TABLE teams (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec(
            """
            CREATE TABLE team_members (
                id INTEGER PRIMARY KEY,
                team_id INTEGER NOT NULL,
                person_id INTEGER NOT NULL,
                deleted_at TEXT NULL,
                FOREIGN KEY (team_id) REFERENCES teams(id),
                FOREIGN KEY (person_id) REFERENCES people(id)
            )
            """);
        await Exec("INSERT INTO teams(id, name) VALUES (1, 'core'), (2, 'ops')");
        await Exec("INSERT INTO people(id, name) VALUES (10, 'ann'), (20, 'bob'), (30, 'cy')");
        // Team 1: ann live, bob revoked. Team 2: cy live.
        await Exec(
            """
            INSERT INTO team_members(id, team_id, person_id, deleted_at) VALUES
                (1, 1, 10, NULL),
                (2, 1, 20, '2026-01-01T00:00:00Z'),
                (3, 2, 30, NULL)
            """);

        var factory = new SqliteDbConnFactory(ConnString);
        var loader = new DbModelLoader(factory, new MetadataLoader(new[]
        {
            "*.teams { many-to-many: people:team_members }",
            "*.team_members { soft-delete: deleted_at }",
        }));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<Dictionary<int, List<int>>> MembersByTeamAsync(string peopleSelection)
    {
        var schema = DbSchema.FromModel(_model);
        var factory = new SqliteDbConnFactory(ConnString);
        var filterTransformers = new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[] { new SoftDeleteFilterTransformer() },
        };
        var execManager = new SqlExecutionManager(_model, schema, new QueryTransformerService(filterTransformers));
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query =
                $$"""
                {
                  teams(sort: [id_asc]) {
                    data { id {{peopleSelection}} }
                  }
                }
                """;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = _model,
                ["tableReaderFactory"] = execManager,
            });
        });

        execution.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
        var result = new Dictionary<int, List<int>>();
        foreach (var team in doc.RootElement.GetProperty("data").GetProperty("teams").GetProperty("data").EnumerateArray())
        {
            var people = team.GetProperty("people");
            var rows = people.ValueKind == JsonValueKind.Array ? people : people.GetProperty("data");
            result[team.GetProperty("id").GetInt32()] = rows.EnumerateArray()
                .Select(p => p.GetProperty("id").GetInt32()).OrderBy(i => i).ToList();
        }
        return result;
    }

    [Fact]
    public void Fixture_JunctionIsAManyToManyBridge()
    {
        _model.GetTableFromDbName("teams").ManyToManyLinks.Should().ContainKey("people");
    }

    [Fact]
    public async Task PagedCollection_ExcludesTargetsBehindSoftDeletedJunctionRows()
    {
        var members = await MembersByTeamAsync("people(sort: [id_asc]) { total data { id } }");

        members[1].Should().Equal(new[] { 10 }, "bob's membership in team 1 is soft-deleted");
        members[2].Should().Equal(new[] { 30 });
    }
}
