using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Resolvers.BulkBatch;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using BatchAction = BifrostQL.Core.Resolvers.BatchMutationPipeline.BatchAction;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A write may not point a foreign key at another tenant's row.
///
/// <para><see cref="TenantMutationTransformer"/> pins a row's OWN tenant column but never
/// looked at the values it REFERENCES, so a tenant-1 caller could insert a contact whose
/// <c>account_id</c> named tenant 2's account (the FK constraint knows nothing of
/// tenants). <see cref="TenantForeignKeyMutationTransformer"/> refuses that on every
/// write path — a closed set, one fact per path: single insert, single update, upsert,
/// batch, bulk batch (gated off the fast path), tree-sync, filtered update.</para>
///
/// <para>The fixture is what makes these facts able to fail: TWO tenants, a child and a
/// parent that are both tenant-filtered, a shared untenanted parent, and a composite FK
/// whose first column alone matches a row in the CALLER's tenant (so a check that reads
/// only the first FK column passes the cross-tenant reference). Built on the production
/// <c>AddBifrostQL</c> container, so the transformer is the one every host registers.</para>
/// </summary>
public sealed class TenantForeignKeyWriteTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_tenant_fk_write_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private static readonly string[] Rules =
    {
        "main.accounts { tenant-filter: tenant_id }",
        "main.contacts { tenant-filter: tenant_id }",
        "main.projects { tenant-filter: tenant_id }",
        "main.tasks { tenant-filter: tenant_id }",
        "main.memos { tenant-filter: tenant_id }",
        "main.subtasks { tenant-filter: tenant_id }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var drop in new[] { "pins", "trail", "subtasks", "memos", "tasks", "projects", "contacts", "countries", "accounts" })
            await Exec($"DROP TABLE IF EXISTS {drop}");
        await Exec("CREATE TABLE accounts (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, name TEXT NOT NULL)");
        await Exec("CREATE TABLE countries (code TEXT PRIMARY KEY, name TEXT NOT NULL)");
        await Exec(
            """
            CREATE TABLE contacts (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                account_id INTEGER NULL REFERENCES accounts(id),
                country_code TEXT NULL REFERENCES countries(code),
                name TEXT NOT NULL
            )
            """);
        await Exec(
            """
            CREATE TABLE projects (
                org INTEGER NOT NULL,
                code TEXT NOT NULL,
                tenant_id INTEGER NOT NULL,
                title TEXT NOT NULL,
                PRIMARY KEY (org, code)
            )
            """);
        await Exec(
            """
            CREATE TABLE tasks (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                project_org INTEGER NULL,
                project_code TEXT NULL,
                title TEXT NOT NULL,
                FOREIGN KEY (project_org, project_code) REFERENCES projects(org, code)
            )
            """);
        // Foreign keys whose database DEFAULT names tenant 2's parent: an insert that omits
        // the column still writes a reference, so the check cannot treat "omitted" as NULL.
        await Exec(
            """
            CREATE TABLE memos (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                account_id INTEGER NOT NULL DEFAULT 2 REFERENCES accounts(id),
                title TEXT NOT NULL
            )
            """);
        await Exec(
            """
            CREATE TABLE subtasks (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                project_org INTEGER NULL,
                project_code TEXT NOT NULL DEFAULT 'B',
                title TEXT NOT NULL,
                FOREIGN KEY (project_org, project_code) REFERENCES projects(org, code)
            )
            """);
        // A history table with a tenant column, and an ordinary table that references it.
        await Exec("CREATE TABLE trail (id INTEGER PRIMARY KEY, tenant_id INTEGER NULL, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL)");
        await Exec("CREATE TABLE pins (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, trail_id INTEGER NULL REFERENCES trail(id), note TEXT NOT NULL)");
        await Exec("INSERT INTO trail(id, tenant_id, entity, entity_id, op, changed_at) VALUES (1, 1, 'main.countries', 'US', 'update', '2026-01-01'), (2, 2, 'main.countries', 'US', 'update', '2026-01-01')");
        await Exec("INSERT INTO accounts(id, tenant_id, name) VALUES (1, 1, 'mine'), (2, 2, 'theirs')");
        await Exec("INSERT INTO countries(code, name) VALUES ('US', 'United States')");
        await Exec("INSERT INTO contacts(id, tenant_id, account_id, country_code, name) VALUES (10, 1, 1, NULL, 'alice'), (20, 2, 2, NULL, 'bob')");
        // (1,'A') is the caller's; (1,'B') is tenant 2's and shares the first FK column.
        await Exec("INSERT INTO projects(org, code, tenant_id, title) VALUES (1, 'A', 1, 'ours'), (1, 'B', 2, 'theirs')");
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string table, string where)
    {
        await using var cmd = new SqliteCommand($"SELECT COUNT(*) FROM {table} WHERE {where}", _keepAlive);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    // ---- single-row insert ---------------------------------------------------

    [Fact]
    public async Task SingleInsert_SameTenantParent_Succeeds()
    {
        // Positive control: without it, "refuse every FK" would pass the refusals below.
        var result = await ExecuteAsync("mutation { contacts(insert: { name: \"c\", account_id: 1 }) }");

        ShouldSucceed(result);
        (await CountAsync("contacts", "name = 'c' AND account_id = 1 AND tenant_id = 1")).Should().Be(1);
    }

    [Fact]
    public async Task SingleInsert_OtherTenantParent_IsRefused()
    {
        var result = await ExecuteAsync("mutation { contacts(insert: { name: \"c\", account_id: 2 }) }");

        ShouldBeRefused(result);
        (await CountAsync("contacts", "name = 'c'")).Should().Be(0);
    }

    [Fact]
    public async Task SingleInsert_OmittedForeignKeyWhoseDefaultIsAnotherTenantsParent_IsRefused()
    {
        var omitted = await ExecuteAsync("mutation { memos(insert: { title: \"m\" }) }");
        var explicitOwn = await ExecuteAsync("mutation { memos(insert: { title: \"own\", account_id: 1 }) }");

        ShouldBeRefused(omitted);
        (await CountAsync("memos", "title = 'm'")).Should().Be(0,
            "the default writes account 2, tenant 2's row, though the client sent no reference");
        ShouldSucceed(explicitOwn);
    }

    [Fact]
    public async Task SingleInsert_PartialCompositeForeignKeyWithDefaultedRest_IsRefused()
    {
        // project_code defaults to 'B', so (1, default) is tenant 2's project (1,'B').
        var partial = await ExecuteAsync("mutation { subtasks(insert: { title: \"s\", project_org: 1 }) }");
        var nullFirst = await ExecuteAsync("mutation { subtasks(insert: { title: \"n\" }) }");

        ShouldBeRefused(partial);
        (await CountAsync("subtasks", "title = 's'")).Should().Be(0);
        ShouldSucceed(nullFirst);
        (await CountAsync("subtasks", "title = 'n' AND project_org IS NULL")).Should().Be(1,
            "a NULL member means the composite references nothing, default or not");
    }

    [Fact]
    public async Task SingleInsert_NullForeignKey_Passes()
    {
        var result = await ExecuteAsync("mutation { contacts(insert: { name: \"c\", account_id: null }) }");

        ShouldSucceed(result);
        (await CountAsync("contacts", "name = 'c' AND account_id IS NULL")).Should().Be(1);
    }

    [Fact]
    public async Task SingleInsert_SharedUntenantedParent_Passes()
    {
        var result = await ExecuteAsync("mutation { contacts(insert: { name: \"c\", country_code: \"US\" }) }");

        ShouldSucceed(result);
        (await CountAsync("contacts", "name = 'c' AND country_code = 'US'")).Should().Be(1);
    }

    [Fact]
    public async Task MissingParent_And_OtherTenantParent_AnswerByteIdentically()
    {
        // Invariant 9: a different answer for "no such account" and "an account you may not
        // see" lets a caller enumerate other tenants' keys.
        var otherTenant = Describe(await ExecuteAsync("mutation { contacts(insert: { name: \"c\", account_id: 2 }) }"));
        var missing = Describe(await ExecuteAsync("mutation { contacts(insert: { name: \"c\", account_id: 9999 }) }"));

        otherTenant.Should().Be(missing);
        otherTenant.Should().Contain("A referenced row is not available.");
    }

    // ---- the other write paths ----------------------------------------------

    [Fact]
    public async Task SingleUpdate_RepointToOtherTenantParent_IsRefused()
    {
        var result = await ExecuteAsync("mutation { contacts(update: { id: 10, name: \"alice\", account_id: 2 }) }");

        ShouldBeRefused(result);
        (await CountAsync("contacts", "id = 10 AND account_id = 1")).Should().Be(1);
    }

    [Fact]
    public async Task SingleUpdate_RepointToSameTenantParent_Succeeds()
    {
        await Exec("INSERT INTO accounts(id, tenant_id, name) VALUES (3, 1, 'mine too')");

        var result = await ExecuteAsync("mutation { contacts(update: { id: 10, name: \"alice\", account_id: 3 }) }");

        ShouldSucceed(result);
        (await CountAsync("contacts", "id = 10 AND account_id = 3")).Should().Be(1);
    }

    [Fact]
    public async Task Upsert_OtherTenantParent_IsRefused()
    {
        var result = await ExecuteAsync("mutation { contacts(upsert: { id: 11, name: \"c\", account_id: 2 }) }");

        ShouldBeRefused(result);
        (await CountAsync("contacts", "id = 11")).Should().Be(0);
    }

    [Fact]
    public async Task Batch_OtherTenantParent_IsRefused_AndTheBatchRollsBack()
    {
        var result = await ExecuteAsync(
            "mutation { contacts_batch(actions: [ { insert: { name: \"ok\", account_id: 1 } }, " +
            "{ insert: { name: \"bad\", account_id: 2 } } ]) }");

        ShouldBeRefused(result);
        (await CountAsync("contacts", "name IN ('ok', 'bad')")).Should().Be(0);
    }

    [Fact]
    public async Task FilteredUpdate_SetToOtherTenantParent_IsRefused()
    {
        var result = await ExecuteAsync(
            "mutation { contacts(updateWhere: { set: { account_id: 2 }, where: { name: { _eq: \"alice\" } } }) }",
            filteredUpdate: true);

        ShouldBeRefused(result);
        (await CountAsync("contacts", "id = 10 AND account_id = 1")).Should().Be(1);
    }

    [Fact]
    public async Task TreeSync_ChildOfAParentInsertedEarlierInTheTree_Passes()
    {
        var result = await ExecuteAsync(
            "mutation { accounts(sync: { name: \"new\", contacts: [ { name: \"child\" } ] }) }");

        ShouldSucceed(result);
        (await CountAsync("contacts c JOIN accounts a ON a.id = c.account_id",
            "c.name = 'child' AND a.name = 'new' AND a.tenant_id = 1 AND c.tenant_id = 1")).Should().Be(1);
    }

    [Fact]
    public async Task TreeSync_OtherTenantParent_IsRefused()
    {
        var result = await ExecuteAsync("mutation { contacts(sync: { name: \"c\", account_id: 2 }) }");

        ShouldBeRefused(result);
        (await CountAsync("contacts", "name = 'c'")).Should().Be(0);
    }

    [Fact]
    public async Task BulkBatch_TableWithTenantScopedForeignKey_IsPlannedInsideTheWriteTransaction()
    {
        // The FK check reads and locks the parent through the write's transaction, so the fast
        // path may take such a table only with its plan built inside that transaction, while a
        // table without a tenant-scoped FK is planned before it (applicability, not registration).
        var model = await LoadModelAsync();
        await using var provider = BuildProductionServices();
        var transformers = provider.GetRequiredService<IMutationTransformers>();
        var contacts = model.GetTableFromDbName("contacts");
        var countries = model.GetTableFromDbName("countries");
        contacts.Metadata[MetadataKeys.Batch.BulkThreshold] = "1";
        countries.Metadata[MetadataKeys.Batch.BulkThreshold] = "1";
        var ctx = new MutationPipelineContext
        {
            Model = model,
            ConnFactory = new SqliteDbConnFactory(ConnString),
            Transformers = transformers,
            UserContext = TenantContext(),
            Services = provider,
        };
        var actions = new[] { new BatchAction(MutationAction.Insert, new Dictionary<string, object?> { ["name"] = "x" }) };

        BulkBatchPlanBuilder.IsEligible(contacts, actions, ctx, out var reason).Should().BeTrue(reason);
        BulkBatchPlanBuilder.PlansInTransaction(contacts, ctx).Should().BeTrue(
            "the parent check has no connection outside the write's transaction");
        BulkBatchPlanBuilder.IsEligible(countries, actions, ctx, out _).Should().BeTrue(
            "a table with no tenant-scoped foreign key keeps the fast path");
        BulkBatchPlanBuilder.PlansInTransaction(countries, ctx).Should().BeFalse();
    }

    // ---- composite foreign key ----------------------------------------------

    [Fact]
    public async Task CompositeForeignKey_SameTenantParent_Succeeds()
    {
        var result = await ExecuteAsync("mutation { tasks(insert: { title: \"t\", project_org: 1, project_code: \"A\" }) }");

        ShouldSucceed(result);
        (await CountAsync("tasks", "title = 't'")).Should().Be(1);
    }

    [Fact]
    public async Task CompositeForeignKey_OtherTenantParent_IsRefused_EvenWhenTheFirstColumnMatchesOurs()
    {
        var result = await ExecuteAsync("mutation { tasks(insert: { title: \"t\", project_org: 1, project_code: \"B\" }) }");

        ShouldBeRefused(result);
        (await CountAsync("tasks", "title = 't'")).Should().Be(0);
    }

    // ---- hidden parent -------------------------------------------------------

    // A hidden parent has no link field, but the column still references its row.
    [Theory]
    [InlineData("main.accounts { visibility: hidden }")]
    [InlineData("main.projects { visibility: hidden }")]
    public async Task HiddenParent_IsCheckedLikeAPublishedOne(string hide)
    {
        var (table, ours, theirs) = hide.Contains("accounts")
            ? ("contacts", "name: \"c\", account_id: 1", "name: \"c\", account_id: 2")
            : ("tasks", "title: \"c\", project_org: 1, project_code: \"A\"", "title: \"c\", project_org: 1, project_code: \"B\"");
        var column = table == "contacts" ? "name" : "title";

        ShouldBeRefused(await ExecuteAsync($"mutation {{ {table}(insert: {{ {theirs} }}) }}", extraRules: hide));
        ShouldBeRefused(await ExecuteAsync(
            $"mutation {{ {table}_batch(actions: [{{ insert: {{ {theirs} }} }}]) }}", extraRules: hide));
        (await CountAsync(table, $"{column} = 'c'")).Should().Be(0);

        ShouldSucceed(await ExecuteAsync($"mutation {{ {table}(insert: {{ {ours} }}) }}", extraRules: hide));
        (await CountAsync(table, $"{column} = 'c'")).Should().Be(1);
        var child = (await LoadModelAsync(false, hide)).GetTableFromDbName(table);
        child.SingleLinks.Values.Should().NotContain(link => hide.Contains(link.ParentTable.DbName));
    }

    // The rule may come from a wildcard; a table without the column holds no tenant's rows.
    [Fact]
    public async Task HiddenParent_WithoutTheTenantColumn_IsNotTenantChecked()
    {
        ShouldSucceed(await ExecuteAsync(
            "mutation { contacts(insert: { name: \"c\", country_code: \"US\" }) }",
            extraRules: "main.countries { tenant-filter: tenant_id; visibility: hidden }"));
        (await CountAsync("contacts", "name = 'c' AND country_code = 'US'")).Should().Be(1);
    }

    // No field follows a link to a history table, and a write that references its row is checked.
    [Theory]
    [InlineData("")]
    [InlineData("; visibility: hidden")]
    public async Task HistoryTableParent_IsChecked(string hide)
    {
        var rules = new[]
        {
            $"main.countries {{ history: enabled; history-table: main.trail{hide} }}",
            "main.trail { tenant-filter: tenant_id }",
            "main.pins { tenant-filter: tenant_id }",
        };

        ShouldBeRefused(await ExecuteAsync("mutation { pins(insert: { note: \"p\", trail_id: 2 }) }", extraRules: rules));
        ShouldSucceed(await ExecuteAsync("mutation { pins(insert: { note: \"p\", trail_id: 1 }) }", extraRules: rules));
        (await CountAsync("pins", "trail_id = 1")).Should().Be(1);
        (await LoadModelAsync(false, rules)).GetTableFromDbName("pins").SingleLinks.Should().BeEmpty();
    }

    // ---- harness -------------------------------------------------------------

    private static IDictionary<string, object?> TenantContext() =>
        new Dictionary<string, object?> { ["tenant_id"] = 1 };

    private static void ShouldSucceed(ExecutionResult result) =>
        result.Errors.Should().BeNullOrEmpty(
            $"errors: {string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>())}");

    private static void ShouldBeRefused(ExecutionResult result)
    {
        result.Errors.Should().NotBeNullOrEmpty();
        var error = BifrostErrorOf(result.Errors![0]);
        error.Message.Should().Be("A referenced row is not available.");
        error.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    private static BifrostExecutionError BifrostErrorOf(ExecutionError error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
            if (e is BifrostExecutionError bifrost)
                return bifrost;
        throw new InvalidOperationException($"not a Bifrost error: {error.Message}");
    }

    /// <summary>The whole observable answer: GraphQL message and code, and the carried error.</summary>
    private static string Describe(ExecutionResult result) =>
        string.Join(" | ", result.Errors?.Select(e =>
        {
            var inner = BifrostErrorOf(e);
            return $"{e.Code}:{e.Message}:{inner.GetType().FullName}:{inner.ErrorCode}:{inner.Message}";
        }) ?? new[] { "<no errors>" });

    private static async Task<IDbModel> LoadModelAsync(bool filteredUpdate = false, params string[] extraRules)
    {
        var model = await new DbModelLoader(
            new SqliteDbConnFactory(ConnString), new MetadataLoader(Rules.Concat(extraRules).ToArray())).LoadAsync();
        if (filteredUpdate)
            model.GetTableFromDbName("contacts").Metadata[MetadataKeys.FilteredUpdate.Enabled] = FilteredUpdateConfig.EnabledValue;
        return model;
    }

    private static async Task<ExecutionResult> ExecuteAsync(string mutation, bool filteredUpdate = false, params string[] extraRules)
    {
        var model = await LoadModelAsync(filteredUpdate, extraRules);
        var schema = DbSchema.FromModel(model);
        await using var provider = BuildProductionServices();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = TenantContext();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

    private static ServiceProvider BuildProductionServices()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBifrostQL(o => o
            .BindConfiguration(config.GetSection("Bifrost"))
            .BindConnectionString(ConnString)
            .BindProvider("sqlite"));
        return services.BuildServiceProvider();
    }
}
