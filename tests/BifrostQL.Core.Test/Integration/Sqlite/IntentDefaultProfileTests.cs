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
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A protocol adapter stamps no profile on its intents. Its reads and writes must then run
/// under the system default profile, exactly as a GraphQL request that names no profile does:
/// security modules run, named application-band modules (priority 200 and up) are off. The
/// intent executors used to run every named application module for an unstamped intent.
/// </summary>
public sealed class IntentDefaultProfileTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_intent_default_profile_test;Mode=Memory;Cache=Shared";
    private const string EndpointPath = "/graphql";
    private const string Module = "archive-view";

    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    /// <summary>An opt-in application module: shows only row 1.</summary>
    private sealed class OnlyRowOne : IFilterTransformer, IModuleNamed
    {
        public string ModuleName => Module;
        public int Priority => BifrostProfile.ApplicationPriorityFloor;
        public bool AppliesTo(IDbTable table, QueryTransformContext context) => true;
        public TableFilter? GetAdditionalFilter(IDbTable table, QueryTransformContext context)
            => TableFilter.FromObject(new Dictionary<string, object?>
            {
                ["id"] = new Dictionary<string, object?> { ["_eq"] = 1 },
            }, table);
    }

    /// <summary>An opt-in application module on writes: upper-cases the name.</summary>
    private sealed class UpperCaseName : IMutationTransformer, IModuleNamed
    {
        public string ModuleName => Module;
        public int Priority => BifrostProfile.ApplicationPriorityFloor;
        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
            => mutationType == MutationType.Insert;
        public ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            data["name"] = ((string)data["name"]!).ToUpperInvariant();
            return ValueTask.FromResult(new MutationTransformResult { MutationType = mutationType, Data = data });
        }
    }

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await using (var cmd = _keepAlive.CreateCommand())
        {
            cmd.CommandText =
                "DROP TABLE IF EXISTS widgets;" +
                "CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL);" +
                "INSERT INTO widgets VALUES (1, 'one'), (2, 'two');";
            await cmd.ExecuteNonQueryAsync();
        }
        _model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private PathCache<Inputs> Endpoints()
    {
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model,
            ["dbSchema"] = DbSchema.FromModel(_model),
            ["connFactory"] = new SqliteDbConnFactory(ConnString),
        })));
        return pathCache;
    }

    private static Dictionary<string, object?> Stamped(params string[] modules) => new()
    {
        [BifrostProfile.UserContextKey] = new BifrostProfile { Name = "archive", Modules = modules },
    };

    private async Task<List<long>> ReadIdsAsync(Dictionary<string, object?> userContext)
    {
        var executor = new QueryIntentExecutor(Endpoints(), new QueryTransformerService(
            new FilterTransformersWrap { Transformers = new IFilterTransformer[] { new OnlyRowOne() } }));
        var widgets = _model.GetTableFromDbName("widgets");
        var result = await executor.ExecuteAsync(new QueryIntent
        {
            Query = new GqlObjectQuery
            {
                DbTable = widgets,
                SchemaName = widgets.TableSchema,
                TableName = widgets.DbName,
                GraphQlName = widgets.GraphQlName,
                Path = widgets.GraphQlName,
                ScalarColumns = { new GqlObjectColumn("id") },
            },
            UserContext = userContext,
            Endpoint = EndpointPath,
        });
        return result.Rows.Select(r => Convert.ToInt64(r["id"])).OrderBy(id => id).ToList();
    }

    private async Task<string> InsertAndReadNameAsync(long id, Dictionary<string, object?> userContext)
    {
        var executor = new MutationIntentExecutor(Endpoints(),
            new MutationTransformersWrap { Transformers = new IMutationTransformer[] { new UpperCaseName() } });
        await executor.ExecuteAsync(new MutationIntent
        {
            Table = "widgets",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["id"] = id, ["name"] = "fresh" },
            UserContext = userContext,
            Endpoint = EndpointPath,
        });
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = $"SELECT name FROM widgets WHERE id = {id}";
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task UnstampedIntentRead_RunsUnderTheDefaultProfile_WithoutTheOptInModule()
    {
        (await ReadIdsAsync(new Dictionary<string, object?>())).Should().Equal(1L, 2L);
        // Control: a profile that enables the module applies it on the same seam.
        (await ReadIdsAsync(Stamped(Module))).Should().Equal(1L);
    }

    [Fact]
    public async Task UnstampedIntentWrite_RunsUnderTheDefaultProfile_WithoutTheOptInModule()
    {
        (await InsertAndReadNameAsync(10, new Dictionary<string, object?>())).Should().Be("fresh");
        // Control: a profile that enables the module applies it on the same seam.
        (await InsertAndReadNameAsync(11, Stamped(Module))).Should().Be("FRESH");
    }
}
