using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// <see cref="QueryPhase.BeforeExecute"/> was declared, and the server's query logger
/// subscribed to it, but <see cref="SqlExecutionManager"/> raised only Parsed, Transformed
/// and AfterExecute, so no observer ever saw it. Both read paths (a GraphQL table field and
/// a protocol-adapter intent) now raise it with the statement text before the statement runs.
///
/// Revert-proof: removing the <c>beforeExecute</c> callback from either call site leaves
/// that path's phase list without BeforeExecute.
/// </summary>
public sealed class QueryBeforeExecutePhaseTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_before_execute_phase_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await using (var cmd = new SqliteCommand(
            "DROP TABLE IF EXISTS widgets; CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL); " +
            "INSERT INTO widgets(id, name) VALUES (1, 'a'), (2, 'b');", _keepAlive))
            await cmd.ExecuteNonQueryAsync();

        _model = await new DbModelLoader(new SqliteDbConnFactory(ConnString),
            new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task GraphQlTableRead_RaisesBeforeExecute_WithTheSql_BeforeAfterExecute()
    {
        var observer = new RecordingObserver();
        var schema = DbSchema.FromModel(_model);
        var manager = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance,
            new QueryObserversWrap { Observers = new IQueryObserver[] { observer } });

        await using var provider = new ServiceCollection().BuildServiceProvider();
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "{ widgets { data { id name } } }";
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = manager,
            });
        });

        result.Errors.Should().BeNullOrEmpty();
        AssertBeforeExecute(observer);
    }

    [Fact]
    public async Task IntentRead_RaisesBeforeExecute_WithTheSql_BeforeAfterExecute()
    {
        var observer = new RecordingObserver();
        var manager = new SqlExecutionManager(_model, DbSchema.FromModel(_model), NullQueryTransformerService.Instance,
            new QueryObserversWrap { Observers = new IQueryObserver[] { observer } });
        var table = _model.GetTableFromDbName("main", "widgets");

        var result = await manager.ExecuteIntentAsync(new GqlObjectQuery
        {
            DbTable = table,
            TableName = table.DbName,
            SchemaName = table.TableSchema,
            GraphQlName = table.GraphQlName,
            ScalarColumns = { new GqlObjectColumn("id"), new GqlObjectColumn("name") },
        }, new Dictionary<string, object?>(), new SqliteDbConnFactory(ConnString));

        result.Rows.Should().HaveCount(2);
        AssertBeforeExecute(observer);
    }

    private static void AssertBeforeExecute(RecordingObserver observer)
    {
        observer.Phases.Should().Contain(QueryPhase.BeforeExecute);
        observer.Phases.IndexOf(QueryPhase.BeforeExecute).Should().BeLessThan(
            observer.Phases.IndexOf(QueryPhase.AfterExecute), "BeforeExecute fires before the statement runs");
        observer.Phases.Count(p => p == QueryPhase.BeforeExecute).Should().Be(1);
        observer.BeforeSql.Should().NotBeNullOrEmpty();
        observer.BeforeSql.Should().Contain("widgets");
        observer.BeforeSql.Should().Be(observer.AfterSql, "the SQL observed before execution is the SQL that ran");
        observer.BeforeRowCount.Should().BeNull("no rows exist before execution");
    }

    private sealed class RecordingObserver : IQueryObserver
    {
        public List<QueryPhase> Phases { get; } = new();
        public string? BeforeSql { get; private set; }
        public int? BeforeRowCount { get; private set; }
        public string? AfterSql { get; private set; }

        QueryPhase[] IQueryObserver.Phases { get; } = Enum.GetValues<QueryPhase>();

        public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
        {
            Phases.Add(phase);
            if (phase == QueryPhase.BeforeExecute)
            {
                BeforeSql = context.Sql;
                BeforeRowCount = context.RowCount;
            }
            if (phase == QueryPhase.AfterExecute)
                AfterSql = context.Sql;
            return ValueTask.CompletedTask;
        }
    }
}
