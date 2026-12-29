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
/// Sorting by a to-one relationship's column (<c>clients__name_asc</c> on <c>projects</c>),
/// end to end through GraphQL on SQLite. The parent read is scoped by the parent table's own
/// read filters (tenant, soft-delete, policy): a parent row the caller cannot see sorts as
/// NULL, exactly as the link field reads null. A masked parent column is refused as a sort
/// input, like an own masked column.
/// </summary>
public sealed class LinkSortTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_link_sort_test;Mode=Memory;Cache=Shared";

    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    private static readonly string[] Rules =
    {
        "main.clients { tenant-filter: tenant_id; soft-delete: deleted_at; policy-actions: read }",
        "main.clients.secret_code { read-requires: clients.view_secret }",
        "main.projects { tenant-filter: tenant_id }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var t in new[] { "tasks", "projects", "people", "clients" })
            await Exec($"DROP TABLE IF EXISTS {t}");
        await Exec("CREATE TABLE clients (id INTEGER PRIMARY KEY, name TEXT NOT NULL, secret_code TEXT NOT NULL, tenant_id TEXT NOT NULL, deleted_at TEXT NULL)");
        await Exec("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("""
            CREATE TABLE projects (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                tenant_id TEXT NOT NULL,
                client_id INTEGER NOT NULL REFERENCES clients(id),
                owner_id INTEGER NOT NULL REFERENCES people(id)
            )
            """);
        // `projects__name` is an own column whose name a link member would also produce.
        await Exec("CREATE TABLE tasks (id INTEGER PRIMARY KEY, project_id INTEGER NOT NULL REFERENCES projects(id), projects__name TEXT NOT NULL)");

        await Exec("""
            INSERT INTO clients (id, name, secret_code, tenant_id, deleted_at) VALUES
                (1, 'Zeta', 's3', 'A', NULL),
                (2, 'Alpha', 's1', 'A', NULL),
                (3, 'Beta', 's2', 'A', '2026-01-01'),
                (4, 'Aaa other tenant', 's0', 'B', NULL)
            """);
        await Exec("INSERT INTO people (id, name) VALUES (1, 'Pat'), (2, 'Kim')");
        await Exec("""
            INSERT INTO projects (id, name, tenant_id, client_id, owner_id) VALUES
                (1, 'p-z', 'A', 1, 1),
                (2, 'p-a2', 'A', 2, 2),
                (3, 'p-a1', 'A', 2, 1),
                (4, 'p-b', 'A', 3, 2),
                (5, 'p-x', 'A', 4, 1)
            """);
        await Exec("INSERT INTO tasks (id, project_id, projects__name) VALUES (1, 1, 'b-own'), (2, 2, 'a-own')");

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

    private async Task<JsonElement> QueryOk(string query)
    {
        var result = await QueryAsync(query);
        result.Errors.Should().BeNullOrEmpty();
        return JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement.GetProperty("data");
    }

    private async Task<ExecutionResult> QueryAsync(string query)
    {
        var schema = DbSchema.FromModel(_model);
        var transformerService = new QueryTransformerService(ReadTransformers());
        await using var provider = new ServiceCollection().BuildServiceProvider();

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>
            {
                ["user_id"] = "user-1",
                ["tenant_id"] = "A",
            };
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
    public async Task SortByParentColumn_ThenOwnColumn()
    {
        var data = await QueryOk("{ projects(sort: [clients__name_asc, name_asc]) { data { name } } }");

        // p-b's client is soft-deleted and p-x's client belongs to another tenant: the caller
        // cannot see either parent, so both sort as NULL (first in SQLite's ascending order).
        // Unscoped, p-x would sort first by 'Aaa other tenant' and p-b by 'Beta' before 'Zeta'.
        Names(data, "projects").Should().Equal("p-b", "p-x", "p-a1", "p-a2", "p-z");
    }

    [Fact]
    public async Task SortByParentColumn_Descending()
    {
        var data = await QueryOk("{ projects(sort: [clients__name_desc, name_desc]) { data { name } } }");

        Names(data, "projects").Should().Equal("p-z", "p-a2", "p-a1", "p-x", "p-b");
    }

    [Fact]
    public async Task SortByParentColumn_PagesWithTheKeyTieBreak()
    {
        // Two pages over a sort whose values tie (two Alpha projects, two hidden parents):
        // the key tie-break makes the pages disjoint and complete.
        var first = await QueryOk("{ projects(sort: [clients__name_asc], limit: 3) { data { name } } }");
        var second = await QueryOk("{ projects(sort: [clients__name_asc], limit: 3, offset: 3) { data { name } } }");

        Names(first, "projects").Concat(Names(second, "projects"))
            .Should().Equal("p-b", "p-x", "p-a2", "p-a1", "p-z");
    }

    [Fact]
    public async Task NestedCollection_SortsByItsOwnLink()
    {
        var data = await QueryOk("{ clients(sort: [id_asc]) { data { id projects(sort: [people__name_asc, id_asc]) { data { name } } } } }");

        var alpha = data.GetProperty("clients").GetProperty("data").EnumerateArray()
            .Single(c => c.GetProperty("id").GetInt32() == 2);
        // p-a2 is Kim's, p-a1 is Pat's.
        Names(alpha, "projects").Should().Equal("p-a2", "p-a1");
    }

    [Fact]
    public async Task MaskedParentColumn_IsRefusedAsSort()
    {
        // Control: the column is selectable (masked to null) and the parent's other columns sort.
        (await QueryAsync("{ clients { data { secret_code } } }")).Errors.Should().BeNullOrEmpty();
        (await QueryAsync("{ projects(sort: [clients__name_asc]) { data { name } } }")).Errors.Should().BeNullOrEmpty();

        var result = await QueryAsync("{ projects(sort: [clients__secret_code_asc]) { data { name } } }");

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors![0].Message.Should().Contain("not permitted by authorization policy");
    }

    [Fact]
    public async Task OwnMaskedColumn_IsRefusedAsSort_TheSameWay()
    {
        var result = await QueryAsync("{ clients(sort: [secret_code_asc]) { data { name } } }");

        result.Errors![0].Message.Should().Contain("not permitted by authorization policy");
    }

    [Fact]
    public void SortEnum_ListsLinkMembers_AndOwnColumnWinsACollision()
    {
        var projects = LinkSortColumns.For(_model.GetTableFromDbName("projects")).Select(t => t.Name).ToList();
        projects.Should().Contain(new[] { "clients__name", "clients__secret_code", "people__name" });

        var tasks = LinkSortColumns.For(_model.GetTableFromDbName("tasks")).Select(t => t.Name).ToList();
        tasks.Should().Contain("projects__id", "control: the link's other columns are members");
        tasks.Should().NotContain("projects__name", "the own column projects__name keeps the token");

        var sdl = DbSchema.FromModel(_model).Print();
        sdl.Should().Contain("clients__name_asc").And.Contain("people__name_desc");
    }

    [Fact]
    public async Task OwnColumnCollision_SortsByTheOwnColumn()
    {
        var data = await QueryOk("{ tasks(sort: [projects__name_asc]) { data { id } } }");

        data.GetProperty("tasks").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32()).Should().Equal(2, 1);
    }

    // ---- SQL per dialect ----

    private GqlObjectQuery ProjectsQuery(params string[] sort)
    {
        var table = _model.GetTableFromDbName("projects");
        return new GqlObjectQuery
        {
            DbTable = table, TableName = table.DbName, GraphQlName = table.GraphQlName, SchemaName = table.TableSchema,
            Path = "projects", Sort = sort.ToList(),
            ScalarColumns = new List<GqlObjectColumn> { new("id"), new("name") },
        };
    }

    private static ISqlDialect DialectNamed(string name) => name switch
    {
        "sqlserver" => SqlServerDialect.Instance,
        "postgres" => PostgresDialect.Instance,
        "mysql" => MySqlDialect.Instance,
        _ => SqliteDialect.Instance,
    };

    /// <summary>The ORDER BY sub-query, cut at its own closing parenthesis.</summary>
    private static string SortSubquery(string sql, string open)
    {
        var start = sql.IndexOf(open, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, sql);
        var depth = 0;
        for (var i = start; i < sql.Length; i++)
        {
            if (sql[i] == '(') depth++;
            else if (sql[i] == ')' && --depth == 0)
                return sql[start..(i + 1)];
        }
        throw new InvalidOperationException(sql);
    }

    [Theory]
    [InlineData("sqlserver", "(SELECT [sortp].[name] FROM [main].[clients] [sortp] WHERE [sortp].[id] = [projects].[client_id] AND ((([sortp].[tenant_id] = @p1) AND ([sortp].[deleted_at] IS NULL))))")]
    [InlineData("postgres", "(SELECT \"sortp\".\"name\" FROM \"main\".\"clients\" \"sortp\" WHERE \"sortp\".\"id\" = \"projects\".\"client_id\" AND (((\"sortp\".\"tenant_id\" = @p1) AND (\"sortp\".\"deleted_at\" IS NULL))))")]
    [InlineData("mysql", "(SELECT `sortp`.`name` FROM `main`.`clients` `sortp` WHERE `sortp`.`id` = `projects`.`client_id` AND (((`sortp`.`tenant_id` = @p1) AND (`sortp`.`deleted_at` IS NULL))))")]
    [InlineData("sqlite", "(SELECT \"sortp\".\"name\" FROM \"main\".\"clients\" \"sortp\" WHERE \"sortp\".\"id\" = \"projects\".\"client_id\" AND (((\"sortp\".\"tenant_id\" = @p1) AND (\"sortp\".\"deleted_at\" IS NULL))))")]
    public void RootSort_RendersAScopedCorrelatedSubquery(string dialectName, string expected)
    {
        var dialect = DialectNamed(dialectName);
        var query = ProjectsQuery("clients__name_desc");
        new QueryTransformerService(ReadTransformers()).ApplyTransformers(query, _model,
            new Dictionary<string, object?> { ["user_id"] = "user-1", ["tenant_id"] = "A" });

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();
        query.AddSqlParameterized(_model, dialect, sqls, parameters);
        var sql = sqls["projects"].Sql;

        var sub = SortSubquery(sql, "(SELECT " + dialect.EscapeIdentifier("sortp"));
        sub.Should().Be(expected);
        // Descending, then the key tie-break: a total order for the row window.
        sql[(sql.IndexOf(sub, StringComparison.Ordinal) + sub.Length)..].Should().StartWith($" desc, {dialect.EscapeIdentifier("id")} asc");
        if (dialect is SqlServerDialect)
            AssertTSql(sql, parameters);
    }

    [Fact]
    public void NestedPagedCollection_SqlServerWindowOrder_ParsesAsTSql()
    {
        var clients = _model.GetTableFromDbName("clients");
        var root = new GqlObjectQuery
        {
            DbTable = clients, TableName = clients.DbName, GraphQlName = clients.GraphQlName, SchemaName = clients.TableSchema,
            Path = "clients", Sort = new List<string> { "id_asc" },
            ScalarColumns = new List<GqlObjectColumn> { new("id") },
        };
        var projects = ProjectsQuery("people__name_asc");
        projects.GraphQlName = "projects";
        projects.IncludeResult = true;
        projects.Limit = 2;
        root.Links.Add(projects);
        root.ConnectLinks(_model);
        new QueryTransformerService(ReadTransformers()).ApplyTransformers(root, _model,
            new Dictionary<string, object?> { ["user_id"] = "user-1", ["tenant_id"] = "A" });

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();
        root.AddSqlParameterized(_model, SqlServerDialect.Instance, sqls, parameters);
        var joinSql = sqls[root.Joins.Single().JoinName].Sql;

        SortSubquery(joinSql, "(SELECT [sortp]").Should()
            .Be("(SELECT [sortp].[name] FROM [main].[people] [sortp] WHERE [sortp].[id] = [b].[owner_id])");
        AssertTSql(string.Join(";\n", sqls.Values.Select(v => v.Sql)), parameters);
    }

    private static void AssertTSql(string sql, SqlParameterCollection parameters)
    {
        var declares = string.Concat(parameters.Parameters.Select(p => $"DECLARE {p.Name} nvarchar(100);\n"));
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(declares + sql);
        parser.Parse(reader, out var errors);
        errors.Should().BeEmpty(string.Join("; ", errors.Select(e => e.Message)) + "\n" + sql);
    }
}
