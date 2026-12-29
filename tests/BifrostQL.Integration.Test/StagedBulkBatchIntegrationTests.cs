using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using FluentAssertions;
using GraphQL;
using GraphQL.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Integration.Test;

/// <summary>
/// End-to-end parity coverage for the staged bulk batch fast path on PostgreSQL and MySQL
/// (temp-table staging + set-based DML inside a SQL-level BEGIN/COMMIT — see
/// <c>StagedBulkBatchExecutorBase</c>), mirroring <see cref="SqlServerBulkBatchIntegrationTests"/>:
/// the SAME GraphQL <c>_batch</c> mutation runs once with <c>bulk-batch-threshold: 1</c>
/// (fast path) and once with <c>0</c> (per-row loop), and the outcomes — returned total,
/// final table state, error surface — must be indistinguishable.
/// </summary>
public abstract class StagedBulkBatchIntegrationTestBase : IAsyncLifetime
{
    protected abstract TestEngine Engine { get; }
    protected abstract IDbConnFactory CreateConnFactory(string connectionString);
    protected abstract string SchemaDdl { get; }

    private TestDatabase? _db;
    private IDbConnFactory _connFactory = null!;

    protected bool Available => TestDatabases.IsConfigured(Engine);

    public async ValueTask InitializeAsync()
    {
        if (!Available) return;
        _db = await TestDatabases.CreateAsync(Engine, "staged_bulk");
        _connFactory = CreateConnFactory(_db.ConnectionString);
        await ExecuteSqlAsync(SchemaDdl);
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var conn = _connFactory.GetConnection();
        await conn.OpenAsync();
        foreach (var statement in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = statement + ";";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private async Task<List<string>> DumpAsync(string table)
    {
        await using var conn = _connFactory.GetConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {table} ORDER BY id";
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join("|", values.Select(v => string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}", v))));
        }
        return rows;
    }

    private async Task<IDbModel> LoadModelAsync(string bulkThreshold, Action<IDbModel>? configure = null)
    {
        var loader = new DbModelLoader(_connFactory, new MetadataLoader(Array.Empty<string>()));
        var model = await loader.LoadAsync();
        foreach (var table in new[] { "orders", "versioned", "coded" })
            model.GetTableFromDbName(table).Metadata[MetadataKeys.Batch.BulkThreshold] = bulkThreshold;
        configure?.Invoke(model);
        return model;
    }

    /// <summary>Every "BifrostQL.BulkBatch" log record from <see cref="ExecuteAsync"/>, so a
    /// test sees whether the staging load streamed.</summary>
    private readonly FakeLogCollector _bulkBatchLog = FakeLogCollector.Create(
        new FakeLogCollectorOptions { FilteredCategories = { "BifrostQL.BulkBatch" } });

    private async Task<ExecutionResult> ExecuteAsync(IDbModel model, string query, IDictionary<string, object?>? userContext = null)
    {
        var schema = DbSchema.FromModel(model);
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(new FakeLoggerProvider(_bulkBatchLog)));
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[]
            {
                new PolicyMutationTransformer(),
                new ConcurrencyMutationTransformer(),
            },
        });
        services.AddSingleton<IFilterTransformers>(new FilterTransformersWrap
        {
            Transformers = Array.Empty<IFilterTransformer>(),
        });
        await using var provider = services.BuildServiceProvider();

        var executor = new SqlExecutionManager(model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance);
        var extensions = new Dictionary<string, object?>
        {
            { "connFactory", _connFactory },
            { "model", model },
            { "tableReaderFactory", executor },
        };

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.Extensions = new Inputs(extensions);
            options.RequestServices = provider;
            options.UserContext = userContext ?? new Dictionary<string, object?>();
        });
    }

    private static int BatchTotal(ExecutionResult result, string field)
    {
        result.Errors.Should().BeNullOrEmpty(
            $"batch must succeed. Errors: {string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>())}");
        var json = System.Text.Json.JsonDocument.Parse(new GraphQL.SystemTextJson.GraphQLSerializer().Serialize(result));
        return json.RootElement.GetProperty("data").GetProperty(field).GetInt32();
    }

    // ---- parity: mixed insert/update/delete ----

    private const string MixedBatchMutation = """
        mutation {
            orders_batch(actions: [
                { insert: { id: 10, tenant_id: 1, status: "a", total: 1.5 } },
                { insert: { id: 11, tenant_id: 1, status: "b", total: 2.5 } },
                { update: { id: 2, tenant_id: 1, status: "paid", total: 20.0 } },
                { delete: { id: 3 } }
            ])
        }
        """;

    private async Task SeedOrdersAsync()
        => await ExecuteSqlAsync("""
            DELETE FROM orders;
            INSERT INTO orders (id, tenant_id, status, total) VALUES (1, 1, 'new', 10.0), (2, 1, 'new', 20.0), (3, 1, 'old', 30.0)
            """);

    [Fact]
    public async Task MixedBatch_FastAndSlowPaths_ProduceIdenticalOutcomes()
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");

        await SeedOrdersAsync();
        var fastResult = await ExecuteAsync(await LoadModelAsync(bulkThreshold: "1"), MixedBatchMutation);
        var fastTotal = BatchTotal(fastResult, "orders_batch");
        var fastState = await DumpAsync("orders");

        await SeedOrdersAsync();
        var slowResult = await ExecuteAsync(await LoadModelAsync(bulkThreshold: "0"), MixedBatchMutation);
        var slowTotal = BatchTotal(slowResult, "orders_batch");
        var slowState = await DumpAsync("orders");

        fastTotal.Should().Be(slowTotal);
        fastState.Should().Equal(slowState);
        fastTotal.Should().Be(4);
        fastState.Should().HaveCount(4);
        fastState.Should().Contain(r => r.StartsWith("2|") && r.Contains("paid"));
        fastState.Should().NotContain(r => r.StartsWith("3|"));
    }

    [Fact]
    public async Task FastPath_StreamsTheStagingLoad_WithoutFallingBackToChunkedInserts()
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");

        await SeedOrdersAsync();
        BatchTotal(await ExecuteAsync(await LoadModelAsync(bulkThreshold: "1"), MixedBatchMutation), "orders_batch")
            .Should().Be(4);

        // The chunked load writes the same rows, so only the log tells the two apart. A test
        // database that cannot stream (MySQL without local_infile) fails here instead of
        // silently testing the fallback.
        var records = _bulkBatchLog.GetSnapshot();
        records.Should().Contain(r => r.Level == LogLevel.Debug && r.Message.StartsWith("Bulk batch for orders streamed 4 rows"),
            "the staging load must stream; log: {0}", string.Join(" | ", records.Select(r => $"{r.Level}: {r.Message}")));
        records.Should().NotContain(r => r.Level == LogLevel.Warning);
    }

    // ---- parity: a later row of a verb depends on another verb's row between them ----

    private const string InsertDeleteInsertMutation = """
        mutation {
            orders_batch(actions: [
                { insert: { id: 10, tenant_id: 1, status: "a", total: 1.5 } },
                { delete: { id: 3 } },
                { insert: { id: 3, tenant_id: 1, status: "reused", total: 2.5 } }
            ])
        }
        """;

    [Fact]
    public async Task InsertDeleteInsert_ReusingTheFreedKey_ProducesIdenticalOutcomes()
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");

        await SeedOrdersAsync();
        var fastResult = await ExecuteAsync(await LoadModelAsync(bulkThreshold: "1"), InsertDeleteInsertMutation);
        var fastTotal = BatchTotal(fastResult, "orders_batch");
        var fastState = await DumpAsync("orders");

        await SeedOrdersAsync();
        var slowResult = await ExecuteAsync(await LoadModelAsync(bulkThreshold: "0"), InsertDeleteInsertMutation);
        var slowTotal = BatchTotal(slowResult, "orders_batch");
        var slowState = await DumpAsync("orders");

        fastTotal.Should().Be(slowTotal);
        fastTotal.Should().Be(3);
        fastState.Should().Equal(slowState);
        fastState.Should().Contain(r => r.StartsWith("3|") && r.Contains("reused"));
    }

    // ---- parity: duplicate keys collapse deterministically BEFORE the database ----

    [Fact]
    public async Task DuplicateKeys_CollapseToSequentialNetEffect_OnBothPaths()
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");

        // Row 1 is updated twice (per-column merge, later wins) and row 2 is updated then
        // deleted (the delete absorbs the update). The default last-wins policy collapses
        // these in Core, so BOTH paths see one action per row and report identical totals.
        const string mutation = """
            mutation {
                orders_batch(actions: [
                    { update: { id: 1, tenant_id: 1, status: "first", total: 111.0 } },
                    { update: { id: 2, tenant_id: 1, status: "moot", total: 222.0 } },
                    { update: { id: 1, tenant_id: 1, status: "second", total: 111.0 } },
                    { delete: { id: 2 } }
                ])
            }
            """;

        async Task<(int Total, List<string> State)> RunAsync(string threshold)
        {
            await SeedOrdersAsync();
            var result = await ExecuteAsync(await LoadModelAsync(threshold), mutation);
            return (BatchTotal(result, "orders_batch"), await DumpAsync("orders"));
        }

        var fast = await RunAsync("1");
        var slow = await RunAsync("0");

        fast.Total.Should().Be(slow.Total);
        fast.State.Should().Equal(slow.State);
        fast.Total.Should().Be(2, "the four actions collapse to one update and one delete");
        fast.State.Should().Contain(r => r.StartsWith("1|") && r.Contains("second"));
        fast.State.Should().NotContain(r => r.StartsWith("2|"));
    }

    // ---- parity: tenant/row-scope veto is silent and per-row ----

    [Fact]
    public async Task OutOfScopeRow_IsSilentlyUntouched_OnBothPaths()
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");

        var user = new Dictionary<string, object?>
        {
            ["user_id"] = "user-1",
            ["roles"] = new[] { "user" },
            ["tenant_id"] = 1,
        };
        const string mutation = """
            mutation {
                orders_batch(actions: [
                    { update: { id: 1, tenant_id: 1, status: "mine", total: 10.0 } },
                    { update: { id: 2, tenant_id: 2, status: "theirs", total: 20.0 } }
                ])
            }
            """;

        async Task<(int Total, List<string> State)> RunAsync(string threshold)
        {
            await ExecuteSqlAsync("""
                DELETE FROM orders;
                INSERT INTO orders (id, tenant_id, status, total) VALUES (1, 1, 'new', 10.0), (2, 2, 'new', 20.0)
                """);
            var model = await LoadModelAsync(threshold, m =>
            {
                var orders = m.GetTableFromDbName("orders");
                orders.Metadata[MetadataKeys.Policy.Actions] = "read,create,update,delete";
                orders.Metadata[MetadataKeys.Policy.RowScope] = "tenant_id = {tenant_id}";
            });
            var result = await ExecuteAsync(model, mutation, user);
            return (BatchTotal(result, "orders_batch"), await DumpAsync("orders"));
        }

        var fast = await RunAsync("1");
        var slow = await RunAsync("0");

        fast.Total.Should().Be(slow.Total);
        fast.State.Should().Equal(slow.State);
        fast.Total.Should().Be(1);
        fast.State.Should().Contain(r => r.StartsWith("1|") && r.Contains("mine"));
        fast.State.Should().Contain(r => r.StartsWith("2|") && r.Contains("new"));
    }

    // ---- parity: stale concurrency token rolls back the WHOLE batch ----

    [Fact]
    public async Task StaleConcurrencyToken_RollsBackWholeBatch_OnBothPaths()
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");

        // Both updates carry version 1 (homogeneous filter → the fast path engages),
        // but row 2 was bumped out-of-band, so its guarded update matches nothing.
        const string mutation = """
            mutation {
                versioned_batch(actions: [
                    { update: { id: 1, status: "changed", version: 1 } },
                    { update: { id: 2, status: "changed", version: 1 } }
                ])
            }
            """;

        async Task<(string? Error, List<string> State)> RunAsync(string threshold)
        {
            await ExecuteSqlAsync("""
                DELETE FROM versioned;
                INSERT INTO versioned (id, status, version) VALUES (1, 'new', 1), (2, 'new', 5)
                """);
            var model = await LoadModelAsync(threshold, m =>
                m.GetTableFromDbName("versioned").Metadata[MetadataKeys.Concurrency.Token] = "version");
            var result = await ExecuteAsync(model, mutation);
            var error = result.Errors?.FirstOrDefault()?.Message;
            return (error, await DumpAsync("versioned"));
        }

        var fast = await RunAsync("1");
        var slow = await RunAsync("0");

        fast.Error.Should().NotBeNull("a stale token must CONFLICT the batch");
        fast.Error.Should().Be(slow.Error);
        fast.Error.Should().Contain("concurrency token no longer matches");
        fast.State.Should().Equal(slow.State);
        fast.State.Should().Contain("1|new|1").And.Contain("2|new|5");
    }

    // ---- parity: two spellings the key column's collation takes for one key ----

    /// <summary>
    /// Both updates name the one stored row, under a collation that ignores case. A joined UPDATE
    /// writes that row once, with whichever staged row the engine picks, while both staged rows
    /// count as matched: one update was lost with no error. In document order the second one wins.
    /// </summary>
    [Theory]
    [InlineData("update: { id: \"abc\", status: \"first\", total: 1 }", "update: { id: \"ABC\", status: \"second\", total: 2 }")]
    [InlineData("update: { id: \"ABC\", status: \"first\", total: 1 }", "update: { id: \"abc\", status: \"second\", total: 2 }")]
    [InlineData("delete: { id: \"abc\" }", "delete: { id: \"ABC\" }")]
    public async Task TwoSpellingsOfOneKey_ApplyInOrder_OnBothPaths(string first, string second)
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");
        var mutation = $"mutation {{ coded_batch(actions: [{{ {first} }}, {{ {second} }}, {{ update: {{ id: \"other\", status: \"kept\", total: 3 }} }}]) }}";

        async Task<(int Total, List<string> State)> RunAsync(string threshold)
        {
            await ExecuteSqlAsync("DELETE FROM coded; INSERT INTO coded (id, status, total) VALUES ('abc', 'new', 0), ('other', 'new', 0)");
            return (BatchTotal(await ExecuteAsync(await LoadModelAsync(threshold), mutation), "coded_batch"), await DumpAsync("coded"));
        }

        var fast = await RunAsync("1");
        var slow = await RunAsync("0");

        slow.State.Should().Equal(first.StartsWith("delete", StringComparison.Ordinal)
            ? new[] { "other|kept|3" }
            : new[] { "abc|second|2", "other|kept|3" });
        fast.State.Should().Equal(slow.State);
        fast.Total.Should().Be(slow.Total);
    }

    /// <summary>The check above must not cost a text-keyed batch with distinct keys its shared statements.</summary>
    [Fact]
    public async Task DistinctTextKeys_StillTakeTheFastPath()
    {
        Assert.SkipWhen(!Available, "test database environment variable not set");
        await ExecuteSqlAsync("DELETE FROM coded; INSERT INTO coded (id, status, total) VALUES ('abc', 'new', 0), ('other', 'new', 0)");

        BatchTotal(await ExecuteAsync(await LoadModelAsync("1"), """
            mutation { coded_batch(actions: [
                { update: { id: "abc", status: "a", total: 1 } },
                { update: { id: "other", status: "b", total: 2 } }
            ]) }
            """), "coded_batch").Should().Be(2);

        var records = _bulkBatchLog.GetSnapshot();
        records.Should().Contain(r => r.Message.StartsWith("Bulk batch for coded streamed 2 rows"));
        records.Should().NotContain(r => r.Level == LogLevel.Warning);
    }
}

public sealed class PostgresBulkBatchIntegrationTests : StagedBulkBatchIntegrationTestBase
{
    protected override TestEngine Engine => TestEngine.Postgres;

    protected override IDbConnFactory CreateConnFactory(string connectionString)
        => new BifrostQL.Ngsql.PostgresDbConnFactory(connectionString);

    protected override string SchemaDdl => """
        CREATE TABLE orders (
            id INT NOT NULL PRIMARY KEY,
            tenant_id INT NOT NULL,
            status VARCHAR(50) NOT NULL,
            total NUMERIC(18,2) NOT NULL
        );
        CREATE TABLE versioned (
            id INT NOT NULL PRIMARY KEY,
            status VARCHAR(50) NOT NULL,
            version INT NOT NULL
        );
        CREATE COLLATION ignore_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
        CREATE TABLE coded (
            id VARCHAR(50) COLLATE ignore_case NOT NULL PRIMARY KEY,
            status VARCHAR(50) NOT NULL,
            total INT NOT NULL
        )
        """;
}

public sealed class MySqlBulkBatchIntegrationTests : StagedBulkBatchIntegrationTestBase
{
    protected override TestEngine Engine => TestEngine.MySql;

    protected override IDbConnFactory CreateConnFactory(string connectionString)
        => new BifrostQL.MySql.MySqlDbConnFactory(connectionString);

    protected override string SchemaDdl => """
        CREATE TABLE orders (
            id INT NOT NULL PRIMARY KEY,
            tenant_id INT NOT NULL,
            status VARCHAR(50) NOT NULL,
            total DECIMAL(18,2) NOT NULL
        );
        CREATE TABLE versioned (
            id INT NOT NULL PRIMARY KEY,
            status VARCHAR(50) NOT NULL,
            version INT NOT NULL
        );
        CREATE TABLE coded (
            id VARCHAR(50) NOT NULL PRIMARY KEY,
            status VARCHAR(50) NOT NULL,
            total INT NOT NULL
        )
        """;
}
