using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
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
/// A delete may name columns beside its key to narrow the row it removes. Those columns follow
/// the caller's column read rules, as the filter of an ordinary query does: one the caller may
/// not read answers <c>ACCESS_DENIED</c>, and one they may read still narrows the delete.
/// </summary>
public sealed class DeleteColumnRuleTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Reader = "total_reader";
    private const string Masked = "policy-read-deny: total; policy-read-deny-roles: member; deny-mode: null";
    private const string Refused = "policy-read-deny: total; policy-read-deny-roles: member";
    private const string SoftDelete = "soft-delete: deleted_at; ";

    private readonly string _connectionString = $"Data Source=bifrost_delete_rules_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            """
            CREATE TABLE items (id INTEGER PRIMARY KEY, total INTEGER NOT NULL, version INTEGER NOT NULL, deleted_at TEXT NULL);
            INSERT INTO items VALUES (1, 10, 3, NULL), (2, 20, 3, NULL);
            """, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<long> LiveRowsAsync()
    {
        await using var cmd = new SqliteCommand("SELECT COUNT(*) FROM items WHERE deleted_at IS NULL", _keepAlive);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private Task<IDbModel> LoadModelAsync(string rule)
        => new DbModelLoader(
            new SqliteDbConnFactory(_connectionString),
            new MetadataLoader(new[] { $"main.items {{ policy-actions: read,delete; concurrency-token: version; {rule} }}" })).LoadAsync();

    private static ServiceProvider Services()
        => new ServiceCollection()
            .AddSingleton<IFilterTransformers>(new FilterTransformersWrap
            {
                Transformers = new IFilterTransformer[] { new PolicyFilterTransformer() },
            })
            .AddSingleton<IMutationTransformers>(MutationTransformers())
            .BuildServiceProvider();

    private static MutationTransformersWrap MutationTransformers() => new()
    {
        Transformers = new IMutationTransformer[] { new ConcurrencyMutationTransformer(), new SoftDeleteMutationTransformer() },
    };

    private static Dictionary<string, object?> UserContext(string role) => new()
    {
        ["user_id"] = "u1",
        ["roles"] = new[] { role },
    };

    private async Task<ExecutionResult> DeleteAsync(string rule, string role, string fields, bool batch)
    {
        var model = await LoadModelAsync(rule);
        var schema = DbSchema.FromModel(model);
        await using var services = Services();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = batch
                ? $"mutation {{ items_batch(actions: [{{ delete: {{ {fields} }} }}]) }}"
                : $"mutation {{ items(delete: {{ {fields} }}) }}";
            options.RequestServices = services;
            options.UserContext = UserContext(role);
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(_connectionString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

    [Theory]
    [CombinatorialRules]
    public async Task A_column_the_caller_may_not_read_is_refused_whether_or_not_the_value_matches(
        string rule, bool batch, int total)
    {
        var result = await DeleteAsync(rule, "member", $"id: 1, total: {total}", batch);

        result.Errors.Should().ContainSingle()
            .Which.Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await LiveRowsAsync()).Should().Be(2);
    }

    [Theory]
    [CombinatorialRules]
    public async Task A_column_the_caller_may_read_narrows_the_delete(string rule, bool batch, int total)
    {
        var result = await DeleteAsync(rule, Reader, $"id: 1, total: {total}", batch);

        result.Errors.Should().BeNullOrEmpty();
        (await LiveRowsAsync()).Should().Be(total == 10 ? 1 : 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delete_by_key_or_by_key_and_token_is_unchanged_for_every_caller(bool batch)
    {
        (await DeleteAsync(Masked, "member", "id: 1, version: 2", batch)).Errors.Should().BeNullOrEmpty();
        (await LiveRowsAsync()).Should().Be(2, "the token is stale");

        (await DeleteAsync(Masked, "member", "id: 1, version: 3", batch)).Errors.Should().BeNullOrEmpty();
        (await LiveRowsAsync()).Should().Be(1);

        (await DeleteAsync(Masked, "member", "id: 2", batch)).Errors.Should().BeNullOrEmpty();
        (await LiveRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_intent_follows_the_caller_s_rules_and_an_engine_write_keeps_its_own_predicate()
    {
        var model = await LoadModelAsync(Masked);
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["dbSchema"] = DbSchema.FromModel(model),
            ["connFactory"] = new SqliteDbConnFactory(_connectionString),
        })));
        await using var services = Services();
        var executor = new MutationIntentExecutor(endpoints, MutationTransformers(), services);
        MutationIntent Intent(HiddenColumnWrite? engine) => new()
        {
            Table = "items",
            Endpoint = EndpointPath,
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["total"] = 10 },
            PrimaryKey = new object?[] { 1 },
            UserContext = UserContext("member"),
            HiddenColumnWrite = engine,
        };

        var caller = () => executor.ExecuteAsync(Intent(engine: null));
        (await caller.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await LiveRowsAsync()).Should().Be(2);

        // The retention purge and the deferred undo re-check a column they chose themselves.
        (await executor.ExecuteAsync(Intent(HiddenColumnWrite.Granted))).AffectedRows.Should().Be(1);
        (await LiveRowsAsync()).Should().Be(1);
    }

    /// <summary>Hard and soft delete, masked and refused column, single row and batch, matching value and other value.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class CombinatorialRulesAttribute : Xunit.v3.DataAttribute
    {
        public override ValueTask<IReadOnlyCollection<ITheoryDataRow>> GetData(System.Reflection.MethodInfo testMethod, Xunit.Sdk.DisposalTracker disposalTracker)
            => new((from rule in new[] { Masked, Refused, SoftDelete + Masked, SoftDelete + Refused }
                    from batch in new[] { false, true }
                    from total in new[] { 10, 11 }
                    select new TheoryDataRow(rule, batch, total)).ToList());

        public override bool SupportsDiscoveryEnumeration() => true;
    }
}
