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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// <c>change_set_deltas</c> holds full before/after images of every deferrable table's rows,
/// with no tenant column and outside those tables' policies. When the model has a deferrable
/// table, every API read of it is refused, whatever filter transformers the host composed, and
/// <c>change_sets</c> is readable where a rule names it. A model with no deferrable table serves neither; a same-named
/// table without the store's columns is an ordinary table there.
/// </summary>
public sealed class DeferredDeltaStoreReadTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_deferred_delta_store_read_test;Mode=Memory;Cache=Shared";
    private const string EndpointPath = "/graphql";
    private const string Image = "tenant-2-private-image";
    private SqliteConnection _keepAlive = null!;

    private static readonly string[] DeferredRules =
    {
        "main.widgets { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }",
        ":root { history-table: main.__history }",
        "main.change_sets { policy-actions: read }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var table in new[] { "__history", "widgets", "change_set_deltas", "change_sets" })
            await Exec($"DROP TABLE IF EXISTS {table}");
        await Exec("CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NULL, version INTEGER NULL DEFAULT 1)");
        await Exec("CREATE TABLE __history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL)");
        await Exec("CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL)");
        await Exec("CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL)");
        await Exec("INSERT INTO change_sets VALUES (7, 'held', '2099-01-01T00:00:00Z', 'u-2', 'tenant-2', '[\"main.widgets\"]', '2026-07-20T00:00:00Z', NULL, NULL)");
        await Exec($"INSERT INTO change_set_deltas VALUES (70, 7, 'main.widgets', '{{\"id\":1}}', 'update', 'restore', '{{\"name\":\"{Image}\"}}', NULL, '2026-07-20T00:00:00Z')");
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task<IDbModel> LoadAsync(string[] rules) =>
        new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(rules)).LoadAsync();

    // The production transformer service with NO transformers composed: the refusal must not
    // depend on the host registering a policy transformer.
    private static QueryTransformerService Transformers() =>
        new(new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() });

    private static async Task<string> QueryAsync(IDbModel model, string query)
    {
        var schema = DbSchema.FromModel(model);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?> { ["user_id"] = "u-1", ["tenant_id"] = "tenant-1" };
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, Transformers()),
            });
        });
        return new GraphQLSerializer().Serialize(result);
    }

    [Fact]
    public async Task GraphQlRead_OfTheDeltaStore_IsRefused_AndChangeSetsStayReadable()
    {
        var model = await LoadAsync(DeferredRules);

        var deltas = await QueryAsync(model, "{ change_set_deltas { data { id before_image } } }");
        var changeSets = await QueryAsync(model, "{ change_sets { data { id state } } }");

        deltas.Should().NotContain(Image, "the delta store holds other tenants' full row images");
        deltas.Should().Contain("Access denied by authorization policy.");
        changeSets.Should().Contain("\"held\"").And.NotContain("errors");
    }

    // Hiding the tables a store serves does not turn the store into an ordinary table.
    [Fact]
    public async Task Stores_StayClosed_WhenTheTableTheyServeIsHidden()
    {
        var model = await LoadAsync(DeferredRules.Append("main.widgets { visibility: hidden }").ToArray());

        (await QueryAsync(model, "{ change_set_deltas { data { id before_image } } }"))
            .Should().Contain("Access denied by authorization policy.").And.NotContain(Image);
        var trail = model.Tables.Single(t => t.DbName == "__history");
        HistorySurface.IsHistoryTarget(model, trail).Should().BeTrue();
        DbSchema.FromModel(model).Query.Fields.Should().NotContain(f => f.Name == trail.GraphQlName)
            .And.Contain(f => f.Name == "change_sets");
    }

    [Fact]
    public async Task IntentRead_OfTheDeltaStore_IsRefused()
    {
        var model = await LoadAsync(DeferredRules);
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["dbSchema"] = DbSchema.FromModel(model),
            ["connFactory"] = new SqliteDbConnFactory(ConnString),
        })));
        var executor = new QueryIntentExecutor(pathCache, Transformers());
        var store = model.GetTableFromDbName("change_set_deltas");

        var act = () => executor.ExecuteAsync(new QueryIntent
        {
            Query = new GqlObjectQuery
            {
                DbTable = store,
                SchemaName = store.TableSchema,
                TableName = store.DbName,
                GraphQlName = store.GraphQlName,
                Path = store.GraphQlName,
                ScalarColumns = { new GqlObjectColumn("id"), new GqlObjectColumn("before_image") },
            },
            UserContext = new Dictionary<string, object?> { ["user_id"] = "u-1" },
            Endpoint = EndpointPath,
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    [Fact]
    public async Task AModelWithNoDeferrableTable_ServesNeitherTable()
    {
        await Exec("ALTER TABLE change_set_deltas ADD COLUMN app_note TEXT NULL");
        var model = await LoadAsync(Array.Empty<string>());

        (await QueryAsync(model, "{ widgets { data { id } } }")).Should().NotContain("errors", "control");
        (await QueryAsync(model, "{ change_set_deltas { data { id before_image } } }"))
            .Should().Contain("errors").And.NotContain(Image);
        (await QueryAsync(model, "{ change_sets { data { id state } } }"))
            .Should().Contain("errors").And.NotContain("held");
    }

    [Fact]
    public async Task SameNamedTable_WithoutTheStoresColumns_IsAnOrdinaryTable()
    {
        await Exec("ALTER TABLE change_set_deltas DROP COLUMN inverse_op");
        var model = await LoadAsync(Array.Empty<string>());

        var deltas = await QueryAsync(model, "{ change_set_deltas { data { id before_image } } }");

        deltas.Should().Contain(Image).And.NotContain("errors");
    }
}
