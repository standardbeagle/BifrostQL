using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Workflows;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// A step's <c>table</c> on a database where two schemas define one name: <c>schema.name</c> or a
/// unique bare name. A real runner, executor and document pipeline over SQLite. SQLite has one
/// schema per database, so <c>sales</c> and <c>archive</c> are attached databases and the schema
/// read is written by hand (the SQLite reader answers <c>main</c> for every table).
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class WorkflowStepTableNameTests : IAsyncLifetime
{
    private readonly FakeLogger _log = new();
    private ILogger? _previousLog;
    private SqliteConnection _keepAlive = null!;
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        _previousLog = BifrostErrorSink.Logger;
        BifrostErrorSink.Logger = _log;

        var id = Guid.NewGuid().ToString("N");
        var factory = new TwoSchemaConnFactory(
            $"Data Source=workflow_step_table_{id};Mode=Memory;Cache=Shared",
            $"ATTACH DATABASE 'file:workflow_step_sales_{id}?mode=memory&cache=shared' AS sales;" +
            $"ATTACH DATABASE 'file:workflow_step_archive_{id}?mode=memory&cache=shared' AS archive");
        _keepAlive = (SqliteConnection)factory.GetConnection();
        await _keepAlive.OpenAsync();
        await ExecAsync(
            """
            CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL);
            CREATE TABLE archive.orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL);
            CREATE TABLE sales.labels (id INTEGER PRIMARY KEY, note TEXT NOT NULL);
            INSERT INTO sales.orders VALUES (1, 'open');
            INSERT INTO archive.orders VALUES (1, 'open');
            """);

        var read = new SchemaData(
            new Dictionary<ColumnRef, List<ColumnConstraintDto>>(),
            Array.Empty<ColumnDto>(),
            new List<IDbTable>
            {
                Table("sales", "orders", "status"),
                Table("archive", "orders", "status"),
                Table("sales", "labels", "note"),
            },
            Array.Empty<DbForeignKey>(),
            Array.Empty<DbIndex>());
        var profiles = new ProfileModelCache(
            new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())), read, Array.Empty<string>(), null, null);
        var (model, schema) = profiles.GetFor(null);
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["connFactory"] = factory,
            ["model"] = model,
            ["dbSchema"] = schema,
            ["profileModelCache"] = profiles,
        })));

        var filters = new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() };
        _services = new ServiceCollection()
            .AddSingleton(cache)
            .AddSingleton<IFilterTransformers>(filters)
            .AddSingleton<IMutationTransformers>(new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() })
            .AddSingleton<IQueryTransformerService>(new QueryTransformerService(filters))
            .BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        BifrostErrorSink.Logger = _previousLog;
        await _services.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }

    private async Task<WorkflowRunResult> RunAsync(string steps)
    {
        var workflows = WorkflowConfigCollector.FromJson(
            $$"""{ "workflows": [{ "name": "w", "trigger": { "type": "manual" }, "steps": [{{steps}}] }] }""");
        var executor = new BifrostWorkflowExecutor(
            new GraphQL.DocumentExecuter(), _services.GetRequiredService<PathCache<Inputs>>(), _services);
        return await new WorkflowRunner(workflows, executor)
            .RunAsync("w", new Dictionary<string, object?>(), new Dictionary<string, object?>());
    }

    [Fact]
    public async Task Steps_reach_the_table_their_schema_qualified_name_says()
    {
        var result = await RunAsync(
            """
            { "name": "read", "type": "query", "payload": { "table": "sales.orders", "id": 1, "required": true } },
            { "name": "pay", "type": "mutation", "payload": { "table": "sales.orders", "action": "update", "values": { "id": 1, "status": "paid" }, "required": true } },
            { "name": "shelve", "type": "transition", "payload": { "table": "archive.orders", "id": 1, "stateColumn": "status", "from": "open", "to": "shelved" } },
            { "name": "label", "type": "mutation", "payload": { "table": "labels", "action": "insert", "values": { "note": "bare" } } }
            """);

        result.Error.Should().BeNull();
        (await ScalarAsync("SELECT status FROM sales.orders")).Should().Be("paid");
        (await ScalarAsync("SELECT status FROM archive.orders")).Should().Be("shelved");
        (await ScalarAsync("SELECT note FROM sales.labels")).Should().Be("bare");
    }

    [Theory]
    [InlineData("orders", "Table name 'orders' is ambiguous: more than one schema defines a table named 'orders'.")]
    [InlineData("nothing", "failed table lookup on db name: nothing")]
    [InlineData("sales.nothing", "failed table lookup on db name: sales.nothing")]
    public async Task A_name_that_resolves_to_no_one_table_fails_the_step(string table, string logged)
    {
        var result = await RunAsync(
            $$"""
            { "name": "label", "type": "mutation", "payload": { "table": "labels", "action": "insert", "values": { "note": "before" } } },
            { "name": "read", "type": "query", "payload": { "table": "{{table}}", "id": 1 } }
            """);

        result.Error.Should().Be(new WorkflowRunError("step_failed", "Workflow step failed.", "read"));
        var record = _log.Collector.GetSnapshot().Should().ContainSingle(r => r.Level == LogLevel.Warning).Subject;
        record.Message.Should().Be("Workflow step 'read' (query) failed as step_failed.");
        record.Exception!.Message.Should().Contain(logged);
        TestContext.Current.TestOutputHelper!.WriteLine($"{record.Message} | {record.Exception.GetType().Name}: {record.Exception.Message}");
        (await ScalarAsync("SELECT count(*) FROM sales.labels")).Should().Be(0L);
    }

    private async Task ExecAsync(string sql)
    {
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private static DbTable Table(string schema, string name, string textColumn)
    {
        var columns = new[]
        {
            new ColumnDto
            {
                TableSchema = schema, TableName = name, ColumnName = "id", GraphQlName = "id", NormalizedName = "id",
                DataType = "INTEGER", IsPrimaryKey = true, IsIdentity = true, OrdinalPosition = 1,
            },
            new ColumnDto
            {
                TableSchema = schema, TableName = name, ColumnName = textColumn, GraphQlName = textColumn,
                NormalizedName = textColumn, DataType = "TEXT", OrdinalPosition = 2,
            },
        };
        return new DbTable
        {
            TableSchema = schema,
            DbName = name,
            GraphQlName = name,
            NormalizedName = name,
            TableType = "BASE TABLE",
            ColumnLookup = columns.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase),
            GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>ATTACH is per connection, so every connection handed out attaches both schemas as it opens.</summary>
    private sealed class TwoSchemaConnFactory(string connectionString, string attach) : IDbConnFactory
    {
        public ISqlDialect Dialect => SqliteDialect.Instance;
        public ISchemaReader SchemaReader => new SqliteSchemaReader();
        public ITypeMapper TypeMapper => SqliteTypeMapper.Instance;

        public DbConnection GetConnection()
        {
            var connection = new SqliteConnection(connectionString);
            connection.StateChange += (_, change) =>
            {
                if (change.CurrentState != ConnectionState.Open)
                    return;
                using var cmd = connection.CreateCommand();
                cmd.CommandText = attach;
                cmd.ExecuteNonQuery();
            };
            return connection;
        }
    }
}
