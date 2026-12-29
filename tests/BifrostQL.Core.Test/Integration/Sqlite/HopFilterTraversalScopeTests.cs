using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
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
/// A host filter transformer may scope a table through a relationship
/// (<c>team_members</c> visible only through a visible <c>orgs</c> row). The relationship
/// renders as a sub-query over the traversed table, which must carry that table's own read
/// filter (here <c>orgs { soft-delete: deleted_at }</c>), or a member passes through an org
/// the caller cannot see. A direct read of <c>team_members</c> scoped that traversal; the
/// same filter applied to a hop outside the node tree did not: the many-to-many junction
/// (<c>teams { people }</c>), an <c>_agg</c> hop (<c>teams { _agg(team_members) }</c>) and
/// a to-one sort's parent sub-query (<c>badges(sort: [team_members__id_desc])</c>).
/// Each fact compares a hop with the direct read.
/// </summary>
public sealed class HopFilterTraversalScopeTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_hop_traversal_scope_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    /// <summary>Scopes team_members to rows whose org is visible: a relationship-shaped filter.</summary>
    private sealed class MemberOrgScope : IFilterTransformer
    {
        public int Priority => 200;
        public bool AppliesTo(IDbTable table, QueryTransformContext context) => table.DbName == "team_members";
        public TableFilter? GetAdditionalFilter(IDbTable table, QueryTransformContext context) =>
            TableFilter.FromObject(new Dictionary<string, object?>
            {
                ["orgs"] = new Dictionary<string, object?>
                {
                    ["id"] = new Dictionary<string, object?> { ["_gt"] = 0 },
                },
            }, table);
    }

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("CREATE TABLE orgs (id INTEGER PRIMARY KEY, deleted_at TEXT NULL)");
        await Exec("CREATE TABLE teams (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec(
            """
            CREATE TABLE team_members (
                id INTEGER PRIMARY KEY,
                team_id INTEGER NOT NULL,
                person_id INTEGER NOT NULL,
                org_id INTEGER NOT NULL,
                FOREIGN KEY (team_id) REFERENCES teams(id),
                FOREIGN KEY (person_id) REFERENCES people(id),
                FOREIGN KEY (org_id) REFERENCES orgs(id)
            )
            """);
        // Org 2 is soft-deleted: member 2 (bob) is visible only through it.
        await Exec("INSERT INTO orgs(id, deleted_at) VALUES (1, NULL), (2, '2026-01-01T00:00:00Z')");
        await Exec("INSERT INTO teams(id, name) VALUES (1, 'core')");
        await Exec("INSERT INTO people(id, name) VALUES (10, 'ann'), (20, 'bob')");
        await Exec("INSERT INTO team_members(id, team_id, person_id, org_id) VALUES (1, 1, 10, 1), (2, 1, 20, 2)");
        await Exec(
            """
            CREATE TABLE badges (
                id INTEGER PRIMARY KEY,
                member_id INTEGER NOT NULL,
                FOREIGN KEY (member_id) REFERENCES team_members(id)
            )
            """);
        // Badge 1 -> member 1 (visible), badge 2 -> member 2 (visible only through the deleted org).
        await Exec("INSERT INTO badges(id, member_id) VALUES (1, 1), (2, 2)");

        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(new[]
        {
            "*.teams { many-to-many: people:team_members }",
            "*.orgs { soft-delete: deleted_at }",
        }));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<JsonDocument> RunAsync(string query)
    {
        var schema = DbSchema.FromModel(_model);
        var transformers = new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[] { new SoftDeleteFilterTransformer(), new MemberOrgScope() },
        };
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, new QueryTransformerService(transformers)),
            });
        });
        execution.Errors.Should().BeNullOrEmpty();
        return JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
    }

    [Fact]
    public async Task Control_DirectRead_ScopesTheTraversedOrg()
    {
        using var doc = await RunAsync("{ team_members(sort: [id_asc]) { data { id } } }");

        doc.RootElement.GetProperty("data").GetProperty("team_members").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32()).Should().Equal(1);
    }

    [Fact]
    public async Task JunctionHop_ScopesTheTraversedOrg()
    {
        using var doc = await RunAsync("{ teams { data { id people(sort: [id_asc]) { data { id } } } } }");

        doc.RootElement.GetProperty("data").GetProperty("teams").GetProperty("data")[0]
            .GetProperty("people").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32())
            .Should().Equal(new[] { 10 }, "bob's membership is visible only through a soft-deleted org");
    }

    [Fact]
    public async Task AggregateHop_ScopesTheTraversedOrg()
    {
        using var doc = await RunAsync(
            "{ teams { data { id n: _agg(value: { team_members: { column: id } } operation: Count) } } }");

        var n = doc.RootElement.GetProperty("data").GetProperty("teams").GetProperty("data")[0].GetProperty("n");
        double.Parse(n.ToString()).Should().Be(1, "bob's membership is visible only through a soft-deleted org");
    }

    [Fact]
    public async Task SortLinkHop_ScopesTheTraversedOrg()
    {
        var token = LinkSortColumns.For(_model.GetTableFromDbName("badges"))
            .Single(t => t.Link.ParentTable.DbName == "team_members" && t.Column.DbName == "id").Name;
        using var doc = await RunAsync($"{{ badges(sort: [{token}_desc]) {{ data {{ id }} }} }}");

        // Member 2 is not visible, so badge 2 sorts by NULL (last in a SQLite DESC), after
        // badge 1's member id 1. Unscoped, member 2's id 2 sorted badge 2 first.
        doc.RootElement.GetProperty("data").GetProperty("badges").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32()).Should().Equal(1, 2);
    }
}
