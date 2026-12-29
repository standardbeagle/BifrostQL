using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Modules.History;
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
/// The generated trail read field (<c>&lt;table&gt;History</c>): it exists only for
/// history-enabled tables, always narrows a shared history table to the tracked table's
/// own rows (the entity discriminator is server-side and cannot be widened by client
/// filters), authorizes tenant-scoped trails fail-closed by the materialized scope
/// column, and passes recorded before/after images through the same decrypt/mask
/// policy as base-table reads — never raw ciphertext, never plaintext beyond the
/// caller's rights.
/// </summary>
public sealed class HistoryTrailReadTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_history_read_test;Mode=Memory;Cache=Shared";
    private const string KeyRef = "config:pii";
    private const string Plaintext = "123-45-6789";
    private SqliteConnection _keepAlive = null!;
    private EnvelopeKeyManager _keyManager = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        foreach (var drop in new[]
                 {
                     "orders", "gadgets", "widgets", "tenant_docs", "secrets", "gizmos", "gizmosHistory",
                     "audit_trail", "scoped_history",
                 })
            await Exec($"DROP TABLE IF EXISTS {drop}");

        await Exec("CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NULL, cost_rate INTEGER NULL)");
        await Exec("CREATE TABLE gadgets (id INTEGER PRIMARY KEY, name TEXT NULL)");
        await Exec("CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NULL)");
        await Exec("CREATE TABLE tenant_docs (id INTEGER PRIMARY KEY, body TEXT NULL, tenant_id INTEGER NULL)");
        await Exec("CREATE TABLE secrets (id INTEGER PRIMARY KEY, ssn TEXT NULL)");
        // A real table whose generated query field collides with gizmos' trail read field.
        await Exec("CREATE TABLE gizmos (id INTEGER PRIMARY KEY, name TEXT NULL)");
        await Exec("CREATE TABLE gizmosHistory (id INTEGER PRIMARY KEY, name TEXT NULL)");
        await Exec(HistoryDdl("audit_trail"));
        await Exec(HistoryDdl("scoped_history", extraColumns: ",\n    tenant_id INTEGER NULL"));

        await Exec("INSERT INTO orders(id, status) VALUES (1, 'packing')");
        await Exec("INSERT INTO gadgets(id, name) VALUES (1, 'sprocket')");

        _keyManager = new EnvelopeKeyManager(
            new ConfigRootKeyProvider(FixedRootKey()), new InMemoryDataEncryptionKeyStore());
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private static string HistoryDdl(string table, string extraColumns = "") =>
        $"""
        CREATE TABLE {table} (
            id              INTEGER PRIMARY KEY,
            entity          TEXT NOT NULL,
            entity_id       TEXT NOT NULL,
            op              TEXT NOT NULL,
            actor           TEXT NULL,
            changed_at      TEXT NOT NULL,
            before          TEXT NULL,
            after           TEXT NULL,
            changed_columns TEXT NULL{extraColumns}
        )
        """;

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<IDbModel> LoadModelAsync(params string[] metadata) =>
        await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(metadata)).LoadAsync();

    private static byte[] FixedRootKey()
    {
        var key = new byte[FieldCipher.KeySize];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
        return key;
    }

    private async Task<ExecutionResult> ExecuteMutationAsync(
        string mutation, IDbModel model, IDictionary<string, object?>? userContext = null)
    {
        var schema = DbSchema.FromModel(model);

        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new EncryptOnWriteMutationTransformer() },
        });
        services.AddSingleton(_keyManager);
        services.AddSingleton<HistoryMutationHook>();
        services.AddSingleton<IBeforeCommitMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
        services.AddSingleton<IInTransactionMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
        services.AddSingleton<BeforeCommitMutationHooks>(sp => new BeforeCommitMutationHooks(
            sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
        services.AddSingleton<InTransactionMutationHooks>(sp => new InTransactionMutationHooks(
            sp.GetServices<IInTransactionMutationHook>().ToArray()));
        await using var provider = services.BuildServiceProvider();

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = userContext ?? new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }

    private async Task<ExecutionResult> ExecuteQueryAsync(
        string query, IDbModel model, IDictionary<string, object?>? userContext = null)
    {
        var schema = DbSchema.FromModel(model);

        var services = new ServiceCollection();
        services.AddSingleton(_keyManager);
        await using var provider = services.BuildServiceProvider();

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = userContext ?? new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }

    private static JsonElement Data(ExecutionResult result, string field)
    {
        result.Errors.Should().BeNullOrEmpty();
        var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        return doc.RootElement.GetProperty("data").GetProperty(field).Clone();
    }

    private static List<JsonElement> Rows(ExecutionResult result, string field) =>
        Data(result, field).GetProperty("data").EnumerateArray().ToList();

    // ---------------------------------------------------------------------------
    // Field generation
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task HistoryField_IsGeneratedOnlyForHistoryEnabledTables()
    {
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            ":root { history-table: main.audit_trail }");

        var enabled = await ExecuteQueryAsync("query { ordersHistory { total } }", model);
        enabled.Errors.Should().BeNullOrEmpty("orders records history, so its trail read field exists");

        var disabled = await ExecuteQueryAsync("query { widgetsHistory { total } }", model);
        disabled.Errors.Should().NotBeNullOrEmpty("widgets records no history, so no trail read field is generated");
        disabled.Errors!.Single().Message.Should().Contain("widgetsHistory");
    }

    [Fact]
    public async Task RawHistoryTable_HasNoRootQueryField_SharedAndDedicatedTargets()
    {
        // Epic decision D2: a history target is a system table. The only data path
        // is the generated `<table>History` field with its forced predicates.
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            "main.tenant_docs { history: enabled; tenant-filter: tenant_id; history-table: main.scoped_history }",
            ":root { history-table: main.audit_trail }");

        foreach (var field in new[] { "audit_trail", "scoped_history" })
        {
            var result = await ExecuteQueryAsync($"query {{ {field} {{ total }} }}", model);
            result.Errors.Should().NotBeNullOrEmpty($"the history target '{field}' must not be a root query field");
            result.Errors!.Single().Message.Should().Contain($"Cannot query field '{field}'");
        }
    }

    [Fact]
    public async Task RawHistoryTable_HasNoMutationField()
    {
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            ":root { history-table: main.audit_trail }");

        foreach (var field in new[] { "audit_trail", "audit_trail_batch" })
        {
            var result = await ExecuteMutationAsync(
                $"mutation {{ {field}(delete: {{ id: 1 }}) }}", model);
            result.Errors.Should().NotBeNullOrEmpty($"the history target must not expose mutation field '{field}'");
            result.Errors!.Single().Message.Should().Contain($"Cannot query field '{field}'");
        }
    }

    [Fact]
    public async Task QueryIntent_TargetingAHistoryTable_IsRejectedFailClosed()
    {
        // The adapter read seam must not bypass the trail field's forced
        // entity/tenant predicates and crypto projection.
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            ":root { history-table: main.audit_trail }");
        var manager = new SqlExecutionManager(model, DbSchema.FromModel(model), BifrostQL.Core.Modules.NullQueryTransformerService.Instance);
        var target = model.GetTableFromDbName("audit_trail");

        var intent = new GqlObjectQuery
        {
            DbTable = target,
            TableName = target.DbName,
            SchemaName = target.TableSchema,
            GraphQlName = target.GraphQlName,
            ScalarColumns = { new GqlObjectColumn("id") },
        };

        var act = async () => await manager.ExecuteIntentAsync(
            intent, new Dictionary<string, object?>(), new SqliteDbConnFactory(ConnString));

        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Contain("change-history table").And.Contain("History");
    }

    [Fact]
    public async Task MutationIntent_TargetingAHistoryTable_IsRejectedFailClosed()
    {
        // The trail writer inserts via direct SQL inside the tracked write's
        // transaction, never through the mutation pipeline — so the pipeline can
        // reject every client write against a history target: an adapter must not
        // be able to forge or edit trail rows.
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader("/graphql", async () =>
        {
            var factory = new SqliteDbConnFactory(ConnString);
            var model = await new DbModelLoader(factory, new MetadataLoader(new[]
            {
                "main.orders { history: enabled }",
                ":root { history-table: main.audit_trail }",
            })).LoadAsync();
            return new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model,
                ["connFactory"] = factory,
            });
        });
        var executor = new MutationIntentExecutor(
            pathCache, new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() });

        var act = async () => await executor.ExecuteAsync(new MutationIntent
        {
            Table = "audit_trail",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?>
            {
                ["entity"] = "main.orders",
                ["entity_id"] = "{\"id\":1}",
                ["op"] = "update",
                ["changed_at"] = "2026-01-01",
                ["changed_columns"] = "[]",
            },
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Contain("change-history table").And.Contain("not writable");
        (await RowCountAsync("audit_trail")).Should().Be(0, "no forged trail row may land");
    }

    private async Task<long> RowCountAsync(string table)
    {
        await using var cmd = new SqliteCommand($"SELECT COUNT(*) FROM {table}", _keepAlive);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task FieldNameCollision_WithARealTable_FailsModelLoadNamingBoth()
    {
        var act = async () => await LoadModelAsync(
            "main.gizmos { history: enabled }",
            ":root { history-table: main.audit_trail }");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("gizmosHistory", "the error must name the generated field / colliding table")
            .And.Contain("main.gizmos", "the error must name the history-enabled table");
    }

    // ---------------------------------------------------------------------------
    // Row shape, filters, sort, paging
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task TrailRows_CarryTheHistoryContract_AndTheEntityDiscriminator()
    {
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            ":root { history-table: main.audit_trail }");

        (await ExecuteMutationAsync("mutation { orders(update: { id: 1, status: \"shipped\" }) }", model))
            .Errors.Should().BeNullOrEmpty();

        var result = await ExecuteQueryAsync(
            "query { ordersHistory { total data { id entity entity_id op actor changed_at before after changed_columns } } }",
            model);

        var rows = Rows(result, "ordersHistory");
        rows.Should().ContainSingle();
        var row = rows[0];
        row.GetProperty("entity").GetString().Should().Be("main.orders");
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.GetProperty("entity_id").GetString()!)!
            ["id"].GetInt64().Should().Be(1);
        row.GetProperty("op").GetString().Should().Be("update");
        row.GetProperty("actor").ValueKind.Should().Be(JsonValueKind.Null);
        row.GetProperty("changed_at").GetString().Should().NotBeNullOrEmpty();
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.GetProperty("before").GetString()!)!
            ["status"].GetString().Should().Be("packing");
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.GetProperty("after").GetString()!)!
            ["status"].GetString().Should().Be("shipped");
        JsonSerializer.Deserialize<string[]>(row.GetProperty("changed_columns").GetString()!)
            .Should().Contain("status");
    }

    [Fact]
    public async Task Filters_EntityIdEquality_OpEquality_AndChangedAtRange_Narrow()
    {
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            ":root { history-table: main.audit_trail }");

        foreach (var mutation in new[]
                 {
                     "mutation { orders(insert: { status: \"new\" }) }", // becomes id 2
                     "mutation { orders(update: { id: 1, status: \"shipped\" }) }",
                     "mutation { orders(update: { id: 2, status: \"packing\" }) }",
                 })
            (await ExecuteMutationAsync(mutation, model)).Errors.Should().BeNullOrEmpty();

        var byOp = await ExecuteQueryAsync(
            "query { ordersHistory(filter: { op: { _eq: \"update\" } }) { total data { op } } }", model);
        Rows(byOp, "ordersHistory").Should().HaveCount(2)
            .And.OnlyContain(r => r.GetProperty("op").GetString() == "update");

        var byEntityId = await ExecuteQueryAsync(
            """query { ordersHistory(filter: { entity_id: { _eq: "{\"id\":2}" } }) { data { entity_id op } } }""",
            model);
        Rows(byEntityId, "ordersHistory").Should().HaveCount(2)
            .And.OnlyContain(r => r.GetProperty("entity_id").GetString() == "{\"id\":2}");

        var inRange = await ExecuteQueryAsync(
            "query { ordersHistory(filter: { changed_at: { _gte: \"2000-01-01\" } }) { total } }", model);
        Data(inRange, "ordersHistory").GetProperty("total").GetInt32().Should().Be(3);

        var outOfRange = await ExecuteQueryAsync(
            "query { ordersHistory(filter: { changed_at: { _lt: \"2000-01-01\" } }) { total } }", model);
        Data(outOfRange, "ordersHistory").GetProperty("total").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task SortAndPaging_WorkLikeAnyGeneratedTableField()
    {
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            ":root { history-table: main.audit_trail }");

        foreach (var status in new[] { "a", "b", "c" })
            (await ExecuteMutationAsync($"mutation {{ orders(update: {{ id: 1, status: \"{status}\" }}) }}", model))
                .Errors.Should().BeNullOrEmpty();

        var result = await ExecuteQueryAsync(
            "query { ordersHistory(sort: [id_desc], limit: 2, offset: 1) { total offset limit data { id } } }",
            model);

        var payload = Data(result, "ordersHistory");
        payload.GetProperty("total").GetInt32().Should().Be(3);
        payload.GetProperty("offset").GetInt32().Should().Be(1);
        payload.GetProperty("limit").GetInt32().Should().Be(2);
        var ids = payload.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
        ids.Should().HaveCount(2).And.BeInDescendingOrder();
    }

    // ---------------------------------------------------------------------------
    // Entity discriminator on a shared history table
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task SharedHistoryTable_EachTablesField_ReturnsOnlyItsOwnRows()
    {
        var model = await LoadModelAsync(
            "main.orders { history: enabled }",
            "main.gadgets { history: enabled }",
            ":root { history-table: main.audit_trail }");

        (await ExecuteMutationAsync("mutation { orders(update: { id: 1, status: \"shipped\" }) }", model))
            .Errors.Should().BeNullOrEmpty();
        (await ExecuteMutationAsync("mutation { gadgets(update: { id: 1, name: \"cog\" }) }", model))
            .Errors.Should().BeNullOrEmpty();

        var orders = await ExecuteQueryAsync("query { ordersHistory { data { entity } } }", model);
        Rows(orders, "ordersHistory").Should().ContainSingle()
            .Which.GetProperty("entity").GetString().Should().Be("main.orders");

        var gadgets = await ExecuteQueryAsync("query { gadgetsHistory { data { entity } } }", model);
        Rows(gadgets, "gadgetsHistory").Should().ContainSingle()
            .Which.GetProperty("entity").GetString().Should().Be("main.gadgets");

        // The discriminator is ANDed server-side: a client filter can narrow but never
        // widen it to another table's trail rows.
        var crossEntity = await ExecuteQueryAsync(
            "query { ordersHistory(filter: { entity: { _eq: \"main.gadgets\" } }) { total } }", model);
        Data(crossEntity, "ordersHistory").GetProperty("total").GetInt32().Should().Be(0);
    }

    // ---------------------------------------------------------------------------
    // Tenant authorization (fail-closed)
    // ---------------------------------------------------------------------------

    private async Task<IDbModel> LoadTenantModelAsync() =>
        await LoadModelAsync(
            "main.tenant_docs { history: enabled; tenant-filter: tenant_id; history-table: main.scoped_history }");

    private async Task SeedTenantTrailAsync(IDbModel model)
    {
        foreach (var mutation in new[]
                 {
                     "mutation { tenant_docs(insert: { body: \"a\", tenant_id: 42 }) }",
                     "mutation { tenant_docs(insert: { body: \"b\", tenant_id: 7 }) }",
                 })
            (await ExecuteMutationAsync(mutation, model)).Errors.Should().BeNullOrEmpty();

        // A legacy trail row that predates the scope column: NULL scope.
        await Exec(
            "INSERT INTO scoped_history(entity, entity_id, op, changed_at, after, changed_columns, tenant_id) " +
            "VALUES ('main.tenant_docs', '{\"id\":99}', 'insert', '2001-01-01', '{\"body\":\"legacy\"}', '[\"body\"]', NULL)");
    }

    [Fact]
    public async Task TenantScopedTrail_IsInvisibleAcrossTenants_InBothDirections()
    {
        var model = await LoadTenantModelAsync();
        await SeedTenantTrailAsync(model);

        var tenant42 = await ExecuteQueryAsync(
            "query { tenant_docsHistory { total data { after } } }", model,
            new Dictionary<string, object?> { ["tenant_id"] = 42 });
        var rows42 = Rows(tenant42, "tenant_docsHistory");
        rows42.Should().ContainSingle().Which.GetProperty("after").GetString().Should().Contain("\"a\"");

        var tenant7 = await ExecuteQueryAsync(
            "query { tenant_docsHistory { total data { after } } }", model,
            new Dictionary<string, object?> { ["tenant_id"] = 7 });
        var rows7 = Rows(tenant7, "tenant_docsHistory");
        rows7.Should().ContainSingle().Which.GetProperty("after").GetString().Should().Contain("\"b\"");
    }

    [Fact]
    public async Task CallerWithNoTenantClaim_SeesZeroRows_FailClosed()
    {
        var model = await LoadTenantModelAsync();
        await SeedTenantTrailAsync(model);

        var result = await ExecuteQueryAsync(
            "query { tenant_docsHistory { total data { id } } }", model);

        var payload = Data(result, "tenant_docsHistory");
        payload.GetProperty("total").GetInt32().Should().Be(0);
        payload.GetProperty("data").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task NullScopeLegacyRows_AreInvisibleToScopedCallers()
    {
        var model = await LoadTenantModelAsync();
        await SeedTenantTrailAsync(model);

        var result = await ExecuteQueryAsync(
            "query { tenant_docsHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["tenant_id"] = 42 });

        Rows(result, "tenant_docsHistory").Should().OnlyContain(
            r => !r.GetProperty("after").GetString()!.Contains("legacy"),
            "a NULL-scope row's tenant is unknown, so it fails closed for scoped callers");
    }

    // ---------------------------------------------------------------------------
    // Policy row scope (fail-fast at model load)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task PolicyRowScopedTable_EnablingHistory_FailsModelLoad()
    {
        var act = async () => await LoadModelAsync(
            "main.orders { history: enabled; policy-row-scope: status = {status} }",
            ":root { history-table: main.audit_trail }");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("policy-row-scope").And.Contain("history")
            .And.Contain("main.orders");
    }

    // ---------------------------------------------------------------------------
    // Encrypted images (decrypt/mask per caller policy)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task ReadRequires_IsAppliedInsideBeforeAndAfterImages()
    {
        var model = await LoadModelAsync(
            "main.orders.cost_rate { read-requires: rates.view_cost; writable-values: 125 }",
            "main.orders { history: enabled; policy-actions: read,create,update,delete }",
            ":root { history-table: main.audit_trail }");

        (await ExecuteMutationAsync("mutation { orders(insert: { status: \"new\", cost_rate: 125 }) }", model))
            .Errors.Should().BeNullOrEmpty();

        var member = await ExecuteQueryAsync(
            "query { ordersHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["roles"] = Array.Empty<string>() });
        var memberImage = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            Rows(member, "ordersHistory").Single().GetProperty("after").GetString()!)!;
        memberImage["cost_rate"].ValueKind.Should().Be(JsonValueKind.Null);

        var holder = await ExecuteQueryAsync(
            "query { ordersHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["permissions"] = new[] { "rates.view_cost" } });
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            Rows(holder, "ordersHistory").Single().GetProperty("after").GetString()!)!["cost_rate"]
            .GetInt64().Should().Be(125);
    }

    [Fact]
    public async Task TableReadDeny_OnTheTrackedTable_RefusesItsTrail_AndAGrantHolderReadsIt()
    {
        var model = await LoadModelAsync(
            "main.orders { history: enabled; policy-actions: read[orders.audit],create }",
            ":root { history-table: main.audit_trail }");
        (await ExecuteMutationAsync("mutation { orders(insert: { status: \"secret-status\" }) }", model))
            .Errors.Should().BeNullOrEmpty();

        var denied = await ExecuteQueryAsync(
            "query { ordersHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["user_id"] = "u-1", ["roles"] = new[] { "member" } });
        var holder = await ExecuteQueryAsync(
            "query { ordersHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["user_id"] = "u-2", ["permissions"] = new[] { "orders.audit" } });

        denied.Errors.Should().NotBeNullOrEmpty("a caller denied read on orders may not read its before/after images");
        denied.Errors![0].Message.Should().Be("Access denied by authorization policy.");
        new GraphQLSerializer().Serialize(denied).Should().NotContain("secret-status");
        Rows(holder, "ordersHistory").Single().GetProperty("after").GetString().Should().Contain("secret-status");
    }

    [Fact]
    public async Task ReadRequires_RefuseAndLegacyDeny_OmitImageKey_AndKeepDiskValue()
    {
        var model = await LoadModelAsync(
            "main.orders.cost_rate { read-requires: rates.view_cost; deny-mode: refuse; writable-values: 125 }",
            "main.orders { history: enabled; policy-read-deny: status; policy-actions: read,create,update,delete }",
            ":root { history-table: main.audit_trail }");

        (await ExecuteMutationAsync("mutation { orders(insert: { status: \"new\", cost_rate: 125 }) }", model))
            .Errors.Should().BeNullOrEmpty();

        var result = await ExecuteQueryAsync(
            "query { ordersHistory { data { before after } } }", model,
            new Dictionary<string, object?> { ["roles"] = Array.Empty<string>() });
        var image = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            Rows(result, "ordersHistory").Single().GetProperty("after").GetString()!)!;
        image.Should().NotContainKey("cost_rate");
        image.Should().NotContainKey("status");
        result.Errors.Should().BeNullOrEmpty();

        await using var cmd = new SqliteCommand("SELECT after FROM audit_trail", _keepAlive);
        var raw = (string)(await cmd.ExecuteScalarAsync())!;
        raw.Should().Contain("cost_rate").And.Contain("125");
    }

    [Fact]
    public async Task ReadRequires_AdminSeesValue_AndDeleteBeforeImageIsProjected()
    {
        var model = await LoadModelAsync(
            "main.orders.cost_rate { read-requires: rates.view_cost; writable-values: 125 }",
            "main.orders { history: enabled; policy-actions: read,create,update,delete }",
            ":root { history-table: main.audit_trail; policy-admin-role: admin }");
        (await ExecuteMutationAsync("mutation { orders(insert: { status: \"new\", cost_rate: 125 }) }", model))
            .Errors.Should().BeNullOrEmpty();
        // The fixture seeds orders(id 1, cost_rate NULL); the row inserted above is id 2.
        // Deleting id 1 would capture a before-image whose cost_rate is null on disk and
        // make every projection assertion below vacuous.
        (await ExecuteMutationAsync("mutation { orders(delete: { id: 2 }) }", model))
            .Errors.Should().BeNullOrEmpty();

        await using var cmd = new SqliteCommand("SELECT before FROM audit_trail WHERE before IS NOT NULL", _keepAlive);
        var raw = (string)(await cmd.ExecuteScalarAsync())!;
        raw.Should().Contain("cost_rate").And.Contain("125", "the delete before-image is complete on disk");

        var admin = await ExecuteQueryAsync(
            "query { ordersHistory { data { before } } }", model,
            new Dictionary<string, object?> { ["roles"] = new[] { "admin" } });
        DeleteBeforeImage(admin)["cost_rate"].GetInt64().Should().Be(125,
            "the trail is an audit artefact and an admin bypasses the read policy inside images as on the row");

        var member = await ExecuteQueryAsync(
            "query { ordersHistory { data { before } } }", model,
            new Dictionary<string, object?> { ["roles"] = Array.Empty<string>() });
        DeleteBeforeImage(member)["cost_rate"].ValueKind.Should().Be(JsonValueKind.Null,
            "the delete before-image is projected through the same disposition as the after-image");
    }

    private static Dictionary<string, JsonElement> DeleteBeforeImage(ExecutionResult result)
    {
        var rows = Rows(result, "ordersHistory");
        rows.Should().HaveCount(2, "one insert row and one delete row");
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            rows[1].GetProperty("before").GetString()!)!;
    }

    [Fact]
    public async Task EncryptedAndReadGatedImageValue_PolicyWins_BeforeAnyDecrypt()
    {
        var model = await LoadModelAsync(
            "main.secrets.ssn { encrypt: aes-256-gcm; key-ref: config:pii; mask: last4; unmask-role: compliance; read-requires: rates.view_cost }",
            "main.secrets { history: enabled; policy-actions: read,create,update,delete }",
            ":root { history-table: main.audit_trail }");
        (await ExecuteMutationAsync($"mutation {{ secrets(insert: {{ ssn: \"{Plaintext}\" }}) }}", model))
            .Errors.Should().BeNullOrEmpty();
        await using var cmd = new SqliteCommand("SELECT ssn FROM secrets WHERE id = 1", _keepAlive);
        var ciphertext = (string)(await cmd.ExecuteScalarAsync())!;

        static Dictionary<string, JsonElement> Image(ExecutionResult result) =>
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                Rows(result, "secretsHistory").Single().GetProperty("after").GetString()!)!;

        var member = Image(await ExecuteQueryAsync(
            "query { secretsHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["roles"] = Array.Empty<string>() }));
        member["ssn"].ValueKind.Should().Be(JsonValueKind.Null,
            "read-requires masks to null before the crypto mask is consulted");

        var unmaskWithoutGrant = Image(await ExecuteQueryAsync(
            "query { secretsHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["roles"] = new[] { "compliance" } }));
        unmaskWithoutGrant["ssn"].ValueKind.Should().Be(JsonValueKind.Null,
            "the unmask role does not stand in for the read grant");

        var holder = Image(await ExecuteQueryAsync(
            "query { secretsHistory { data { after } } }", model,
            new Dictionary<string, object?>
            {
                ["roles"] = new[] { "compliance" },
                ["permissions"] = new[] { "rates.view_cost" },
            }));
        holder["ssn"].GetString().Should().Be(Plaintext);

        var grantWithoutUnmask = Image(await ExecuteQueryAsync(
            "query { secretsHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["permissions"] = new[] { "rates.view_cost" } }));
        grantWithoutUnmask["ssn"].GetString().Should().Be("••••6789",
            "the read grant alone yields the crypto mask, never plaintext");

        foreach (var image in new[] { member, unmaskWithoutGrant, holder, grantWithoutUnmask })
            image["ssn"].ToString().Should().NotBe(ciphertext);
    }

    private async Task<(IDbModel Model, string Ciphertext)> SeedEncryptedTrailAsync()
    {
        var model = await LoadModelAsync(
            "main.secrets.ssn { encrypt: aes-256-gcm; key-ref: config:pii; mask: last4; unmask-role: compliance }",
            "main.secrets { history: enabled }",
            ":root { history-table: main.audit_trail }");

        (await ExecuteMutationAsync($"mutation {{ secrets(insert: {{ ssn: \"{Plaintext}\" }}) }}", model))
            .Errors.Should().BeNullOrEmpty();

        await using var cmd = new SqliteCommand("SELECT ssn FROM secrets WHERE id = 1", _keepAlive);
        var ciphertext = (string)(await cmd.ExecuteScalarAsync())!;
        return (model, ciphertext);
    }

    private static string ImageSsn(ExecutionResult result)
    {
        var rows = Rows(result, "secretsHistory");
        rows.Should().ContainSingle();
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            rows[0].GetProperty("after").GetString()!)!["ssn"].GetString()!;
    }

    [Fact]
    public async Task EncryptedImageValue_DecryptsForUnmaskRoleHolder()
    {
        var (model, _) = await SeedEncryptedTrailAsync();

        var result = await ExecuteQueryAsync(
            "query { secretsHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["roles"] = new[] { "compliance" } });

        ImageSsn(result).Should().Be(Plaintext);
    }

    [Fact]
    public async Task EncryptedImageValue_IsMaskedForOtherCallers_AndNeverCiphertext()
    {
        var (model, ciphertext) = await SeedEncryptedTrailAsync();

        var result = await ExecuteQueryAsync(
            "query { secretsHistory { data { after } } }", model,
            new Dictionary<string, object?> { ["roles"] = Array.Empty<string>() });

        var value = ImageSsn(result);
        value.Should().Be("••••6789", "mask: last4 applies inside the image exactly as on a base-table read");
        value.Should().NotBe(Plaintext).And.NotBe(ciphertext);
    }
}
