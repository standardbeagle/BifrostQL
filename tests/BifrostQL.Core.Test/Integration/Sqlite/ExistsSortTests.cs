using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.Sqlite;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// Sorting by whether a row has a related row through a to-many relationship
/// (<c>pins__exists_desc</c> on <c>projects</c>), end to end through GraphQL on SQLite. The
/// related rows are scoped by the child table's read filters, so with a policy row scope on
/// <c>pins</c> (<c>person_id = {person_id}</c>) only the caller's own pins count: a grouped list
/// sorted <c>[clients__name_asc, pins__exists_desc, name_asc]</c> shows the caller's pinned rows
/// first within each client. A polymorphic link's discriminator is part of the test, so a pin on
/// a person whose id equals a project's id does not count for that project.
/// </summary>
public sealed class ExistsSortTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_exists_sort_test;Mode=Memory;Cache=Shared";

    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    private static readonly string[] Rules =
    {
        "main.pins { policy-actions: read, create, delete; policy-row-scope: person_id = {person_id}; polymorphic-type-column: entity_type; polymorphic-id-column: entity_id; polymorphic-map: project=projects, person=people }",
        "main.projects { soft-delete: deleted_at }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var t in new[] { "pins", "projects", "people", "clients" })
            await Exec($"DROP TABLE IF EXISTS {t}");
        await Exec("CREATE TABLE clients (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("CREATE TABLE projects (id INTEGER PRIMARY KEY, name TEXT NOT NULL, client_id INTEGER NOT NULL REFERENCES clients(id), deleted_at TEXT NULL)");
        await Exec("CREATE TABLE pins (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL, entity_type TEXT NOT NULL, entity_id INTEGER NOT NULL)");

        await Exec("INSERT INTO clients (id, name) VALUES (1, 'Acme'), (2, 'Zed'), (3, 'Idle')");
        await Exec("INSERT INTO people (id, name) VALUES (1, 'Pat'), (2, 'Kim'), (3, 'Lee')");
        await Exec("""
            INSERT INTO projects (id, name, client_id, deleted_at) VALUES
                (1, 'a-alpha', 1, NULL),
                (2, 'a-beta', 1, NULL),
                (3, 'a-gamma', 1, NULL),
                (4, 'z-delta', 2, NULL),
                (5, 'z-eps', 2, NULL),
                (6, 'gone', 3, '2026-01-01')
            """);
        // Pat (1) pins a-gamma and z-eps; Kim (2) pins a-alpha; Pat pins person 2, whose id is
        // also a-beta's: that pin is on a person, not on the project.
        await Exec("""
            INSERT INTO pins (id, person_id, entity_type, entity_id) VALUES
                (1, 1, 'project', 3),
                (2, 1, 'project', 5),
                (3, 2, 'project', 1),
                (4, 1, 'person', 2)
            """);

        _model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Rules)).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private static IFilterTransformers ReadTransformers() => new FilterTransformersWrap
    {
        Transformers = new IFilterTransformer[]
        {
            new TenantFilterTransformer(), new SoftDeleteFilterTransformer(), new PolicyFilterTransformer(),
        },
    };

    private static Dictionary<string, object?> Caller(int personId) => new()
    {
        ["user_id"] = $"user-{personId}",
        ["person_id"] = personId,
    };

    private async Task<JsonElement> QueryOk(string query, int personId = 1)
    {
        var result = await QueryAsync(query, personId);
        result.Errors.Should().BeNullOrEmpty();
        return JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement.GetProperty("data");
    }

    private async Task<ExecutionResult> QueryAsync(string query, int personId)
    {
        var schema = DbSchema.FromModel(_model);
        var transformerService = new QueryTransformerService(ReadTransformers());
        await using var provider = new ServiceCollection().BuildServiceProvider();

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = Caller(personId);
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, transformerService),
            });
        });
    }

    private static List<string> Names(JsonElement data, string field) =>
        data.GetProperty(field).GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("name").GetString()!).ToList();

    [Fact]
    public async Task GroupedList_PutsTheCallersPinnedRowsFirstInEachGroup()
    {
        const string query = "{ projects(sort: [clients__name_asc, pins__exists_desc, name_asc]) { data { name } } }";

        // Control: by group then name alone, no pin moves anything.
        Names(await QueryOk("{ projects(sort: [clients__name_asc, name_asc]) { data { name } } }"), "projects")
            .Should().Equal("a-alpha", "a-beta", "a-gamma", "z-delta", "z-eps");

        // Pat's pins (a-gamma, z-eps) lead their groups. Kim's pin on a-alpha does not count for
        // Pat, and Pat's pin on person 2 does not count for project 2 (a-beta).
        Names(await QueryOk(query, personId: 1), "projects")
            .Should().Equal("a-gamma", "a-alpha", "a-beta", "z-eps", "z-delta");

        // Kim sees her own pin only.
        Names(await QueryOk(query, personId: 2), "projects")
            .Should().Equal("a-alpha", "a-beta", "a-gamma", "z-delta", "z-eps");
    }

    [Fact]
    public async Task Ascending_PutsRowsWithoutARelatedRowFirst()
    {
        var data = await QueryOk("{ projects(sort: [pins__exists_asc, name_asc]) { data { name } } }");

        Names(data, "projects").Should().Equal("a-alpha", "a-beta", "z-delta", "a-gamma", "z-eps");
    }

    [Fact]
    public async Task ExistsSort_PagesWithTheKeyTieBreak()
    {
        var first = await QueryOk("{ projects(sort: [pins__exists_desc], limit: 3) { data { name } } }");
        var second = await QueryOk("{ projects(sort: [pins__exists_desc], limit: 3, offset: 3) { data { name } } }");

        var all = Names(first, "projects").Concat(Names(second, "projects")).ToList();
        all.Should().BeEquivalentTo(new[] { "a-alpha", "a-beta", "a-gamma", "z-delta", "z-eps" });
        all.Take(2).Should().BeEquivalentTo(new[] { "a-gamma", "z-eps" }, "the caller's pinned rows come first");
    }

    [Fact]
    public async Task PlainForeignKey_CountsOnlyChildRowsTheCallerCanRead()
    {
        // Idle's only project is soft-deleted: the projects table's own read filter hides it, so
        // Idle has no project the caller can read and sorts with the clients that have none.
        var data = await QueryOk("{ clients(sort: [projects__exists_desc, name_desc]) { data { name } } }");

        Names(data, "clients").Should().Equal("Zed", "Acme", "Idle");
    }

    [Fact]
    public void SortEnum_ListsAnExistsMemberPerToManyLink()
    {
        var projects = LinkSortColumns.ExistsFor(_model.GetTableFromDbName("projects")).Select(t => t.Name).ToList();
        projects.Should().Contain("pins__exists");
        var clients = LinkSortColumns.ExistsFor(_model.GetTableFromDbName("clients")).Select(t => t.Name).ToList();
        clients.Should().Contain("projects__exists");
        LinkSortColumns.ExistsFor(_model.GetTableFromDbName("pins")).Should().BeEmpty("pins has no to-many links");

        var sdl = DbSchema.FromModel(_model).Print();
        sdl.Should().Contain("pins__exists_desc").And.Contain("projects__exists_asc");
    }

    // ---- SQL per dialect ----

    private static ISqlDialect DialectNamed(string name) => name switch
    {
        "sqlserver" => SqlServerDialect.Instance,
        "postgres" => PostgresDialect.Instance,
        "mysql" => MySqlDialect.Instance,
        _ => SqliteDialect.Instance,
    };

    [Theory]
    [InlineData("sqlserver", "(CASE WHEN EXISTS (SELECT 1 FROM [main].[pins] [sortc] WHERE [sortc].[entity_id] = [projects].[id] AND ((([sortc].[entity_type] = @p0) AND ([sortc].[person_id] = @p1)))) THEN 1 ELSE 0 END)")]
    [InlineData("postgres", "(CASE WHEN EXISTS (SELECT 1 FROM \"main\".\"pins\" \"sortc\" WHERE \"sortc\".\"entity_id\" = \"projects\".\"id\" AND (((\"sortc\".\"entity_type\" = @p0) AND (\"sortc\".\"person_id\" = @p1)))) THEN 1 ELSE 0 END)")]
    [InlineData("mysql", "(CASE WHEN EXISTS (SELECT 1 FROM `main`.`pins` `sortc` WHERE `sortc`.`entity_id` = `projects`.`id` AND (((`sortc`.`entity_type` = @p0) AND (`sortc`.`person_id` = @p1)))) THEN 1 ELSE 0 END)")]
    [InlineData("sqlite", "(CASE WHEN EXISTS (SELECT 1 FROM \"main\".\"pins\" \"sortc\" WHERE \"sortc\".\"entity_id\" = \"projects\".\"id\" AND (((\"sortc\".\"entity_type\" = @p0) AND (\"sortc\".\"person_id\" = @p1)))) THEN 1 ELSE 0 END)")]
    public void RootSort_RendersAScopedExistsTest(string dialectName, string expected)
    {
        var dialect = DialectNamed(dialectName);
        var table = _model.GetTableFromDbName("projects");
        var query = new GqlObjectQuery
        {
            DbTable = table, TableName = table.DbName, GraphQlName = table.GraphQlName, SchemaName = table.TableSchema,
            Path = "projects", Sort = new List<string> { "pins__exists_desc" },
            ScalarColumns = new List<GqlObjectColumn> { new("id"), new("name") },
        };
        new QueryTransformerService(ReadTransformers()).ApplyTransformers(query, _model, Caller(1));

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();
        query.AddSqlParameterized(_model, dialect, sqls, parameters);
        var sql = sqls["projects"].Sql;

        sql.Should().Contain(expected + " desc, " + dialect.EscapeIdentifier("id") + " asc", sql);
        if (dialect is SqlServerDialect)
        {
            var declares = string.Concat(parameters.Parameters.Select(p => $"DECLARE {p.Name} nvarchar(100);\n"));
            var parser = new TSql160Parser(initialQuotedIdentifiers: true);
            using var reader = new StringReader(declares + sql);
            parser.Parse(reader, out var errors);
            errors.Should().BeEmpty(string.Join("; ", errors.Select(e => e.Message)) + "\n" + sql);
        }
    }
}
