using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// One adapter read is one model. An adapter builds its query against the model
/// <see cref="IQueryIntentExecutor.GetModelAsync(string?, IDictionary{string, object?}?)"/> returns and then calls
/// <see cref="IQueryIntentExecutor.ExecuteAsync"/>, which resolves the endpoint again. A reload
/// that lands between the two swapped in a model whose tables carry new metadata; the read then
/// ran the OLD table (its tenant, policy and soft-delete metadata, which the transformers read)
/// under the new model, so a request served after a tightening reload ran under the old rules.
/// The reload is placed between the two calls on purpose, so the race is deterministic.
/// </summary>
public sealed class IntentModelSnapshotTests
{
    private const string Seed =
        "CREATE TABLE documents (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, title TEXT NOT NULL);" +
        "INSERT INTO documents VALUES (1, 'a', 'mine'), (2, 'b', 'theirs');";

    private static Dictionary<string, object?> TenantA() => new()
    {
        ["user_id"] = "u1",
        ["tenant_id"] = "a",
    };

    [Fact]
    public async Task A_read_built_before_a_tightening_reload_is_refused_not_run_under_the_old_rules()
    {
        var source = new SwitchableMetadataSource();
        await using var host = await SchemaReloadHost.StartAsync(
            Seed, Array.Empty<string>(), bifrost: o => o.AddMetadataSources(new[] { source }));
        var reads = host.Services.GetRequiredService<IQueryIntentExecutor>();

        // The adapter's half before the gate: resolve the model and build the query on it.
        var stale = Query(await reads.GetModelAsync());

        // The reload lands before the adapter executes: documents becomes tenant-filtered.
        source.Tables = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase)
        {
            ["main.documents"] = new Dictionary<string, object?> { [MetadataKeys.Security.TenantFilter] = "tenant_id" },
        };
        (await host.Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync()).Succeeded.Should().BeTrue();

        var act = () => reads.ExecuteAsync(new QueryIntent { Query = stale, UserContext = TenantA() });

        var refusal = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        refusal.Message.Should().Be(QueryIntentExecutor.StaleModelMessage);
        refusal.ErrorCode.Should().Be(QueryIntentExecutor.StaleModelCode, "adapters answer the refusal as retryable by its code");

        // Control: the same read built against the reloaded model runs, under the new rule.
        var fresh = await reads.ExecuteAsync(new QueryIntent
        {
            Query = Query(await reads.GetModelAsync()),
            UserContext = TenantA(),
        });
        fresh.Rows.Select(r => r["title"]).Should().Equal("mine");
    }

    [Fact]
    public async Task A_read_built_and_run_on_one_model_is_served()
    {
        await using var host = await SchemaReloadHost.StartAsync(Seed, Array.Empty<string>());
        var reads = host.Services.GetRequiredService<IQueryIntentExecutor>();

        var result = await reads.ExecuteAsync(new QueryIntent
        {
            Query = Query(await reads.GetModelAsync()),
            UserContext = TenantA(),
        });

        result.Rows.Should().HaveCount(2, "no tenant filter is declared");
    }

    private static GqlObjectQuery Query(IDbModel model)
    {
        model.TryGetTableFromDbName("main", "documents", out var table).Should().BeTrue();
        var query = new GqlObjectQuery
        {
            DbTable = table!,
            SchemaName = table!.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
        };
        query.ScalarColumns.Add(new GqlObjectColumn("id"));
        query.ScalarColumns.Add(new GqlObjectColumn("title"));
        return query;
    }

    private sealed class SwitchableMetadataSource : IMetadataSource
    {
        public IDictionary<string, IDictionary<string, object?>> Tables { get; set; } =
            new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

        public int Priority => 100;

        public Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync() => Task.FromResult(Tables);
    }
}
