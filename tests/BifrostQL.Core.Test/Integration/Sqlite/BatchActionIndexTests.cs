using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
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

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A <c>_batch</c> refusal names the action that caused it: <c>extensions.actionIndex</c> is the
/// action's 0-based position in the <c>actions</c> list the client sent.
///
/// <para>One fact per way an action fails: a database constraint on an insert and on an
/// update, a transformer refusal on an update and on an insert, a malformed action, and
/// a duplicate key under <c>batch-duplicate-policy: reject</c>. Positions are the CLIENT's: a
/// collapsed duplicate earlier in the batch shortens the list the pipeline runs, and the index
/// must not shift with it. A batch-wide refusal (too many actions) carries no index.</para>
///
/// <para>Fixture: two tenants; <c>contacts.email</c> is unique; <c>contacts.account_id</c>
/// references a tenant-filtered parent, so naming tenant 2's account is refused with
/// <c>ACCESS_DENIED</c>.</para>
/// </summary>
public sealed class BatchActionIndexTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_batch_action_index_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private static readonly string[] Rules =
    {
        "main.accounts { tenant-filter: tenant_id }",
        "main.contacts { tenant-filter: tenant_id; batch-max-size: 6 }",
        "main.tags { batch-duplicate-policy: reject }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var drop in new[] { "tags", "contacts", "accounts" })
            await Exec($"DROP TABLE IF EXISTS {drop}");
        await Exec("CREATE TABLE accounts (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, name TEXT NOT NULL)");
        await Exec(
            """
            CREATE TABLE contacts (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                account_id INTEGER NULL REFERENCES accounts(id),
                email TEXT NOT NULL CONSTRAINT contacts_email_unique UNIQUE
            )
            """);
        await Exec("CREATE TABLE tags (id INTEGER PRIMARY KEY, label TEXT NOT NULL)");
        await Exec("INSERT INTO accounts(id, tenant_id, name) VALUES (1, 1, 'mine'), (2, 2, 'theirs')");
        await Exec("INSERT INTO contacts(id, tenant_id, account_id, email) VALUES (10, 1, 1, 'taken@example.com'), (11, 1, 1, 'b@example.com')");
        await Exec("INSERT INTO tags(id, label) VALUES (1, 'one'), (2, 'two')");
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task UniqueViolation_OnTheThirdInsert_NamesIt()
    {
        // SQLite inserts row by row (only PostgreSQL shares the statement; see
        // PostgresBatchActionIndexTests); the third insert breaks the index.
        var result = await ExecuteAsync(
            """
            mutation { contacts_batch(actions: [
              { insert: { email: "n1@example.com" } },
              { insert: { email: "n2@example.com" } },
              { insert: { email: "taken@example.com" } }]) }
            """);

        AssertActionError(result, BifrostExecutionError.ConflictCode, 2);
        (await CountAsync("contacts", "email LIKE 'n%'")).Should().Be(0, "the batch is one transaction");
    }

    [Fact]
    public async Task UniqueViolation_OnAnUpdate_NamesTheUpdate()
    {
        var result = await ExecuteAsync(
            """
            mutation { contacts_batch(actions: [
              { insert: { email: "u1@example.com" } },
              { update: { id: 11, email: "taken@example.com" } },
              { delete: { id: 10 } }]) }
            """);

        AssertActionError(result, BifrostExecutionError.ConflictCode, 1);
    }

    [Fact]
    public async Task TransformerRefusal_OnThePerRowPath_NamesTheAction()
    {
        var result = await ExecuteAsync(
            """
            mutation { contacts_batch(actions: [
              { update: { id: 10, email: "x@example.com" } },
              { update: { id: 11, account_id: 2 } }]) }
            """);

        AssertActionError(result, BifrostExecutionError.AccessDeniedCode, 1);
    }

    [Fact]
    public async Task TransformerRefusal_OnTheThirdInsert_NamesIt()
    {
        var result = await ExecuteAsync(
            """
            mutation { contacts_batch(actions: [
              { insert: { email: "r1@example.com", account_id: 1 } },
              { insert: { email: "r2@example.com", account_id: 1 } },
              { insert: { email: "r3@example.com", account_id: 2 } }]) }
            """);

        AssertActionError(result, BifrostExecutionError.AccessDeniedCode, 2);
    }

    [Fact]
    public async Task IndexIsTheClientsPosition_AfterAnEarlierDuplicateCollapses()
    {
        // Actions 0 and 1 update one row and collapse to one: the pipeline runs three actions,
        // and the failing insert is its third, but the client sent it fourth.
        var result = await ExecuteAsync(
            """
            mutation { contacts_batch(actions: [
              { update: { id: 11, email: "c1@example.com" } },
              { update: { id: 11, email: "c2@example.com" } },
              { delete: { id: 99 } },
              { insert: { email: "taken@example.com" } }]) }
            """);

        AssertActionError(result, BifrostExecutionError.ConflictCode, 3);
    }

    [Fact]
    public async Task MalformedAction_NamesItsPosition()
    {
        var result = await ExecuteAsync(
            """
            mutation { contacts_batch(actions: [
              { insert: { email: "m1@example.com" } },
              { insert: { email: "m2@example.com" }, delete: { id: 10 } }]) }
            """);

        AssertActionError(result, MutationActionSelector.InvalidBatchActionCode, 1);
    }

    [Fact]
    public async Task DuplicateKey_UnderRejectPolicy_NamesTheLaterDuplicate()
    {
        var result = await ExecuteAsync(
            """
            mutation { tags_batch(actions: [
              { update: { id: 1, label: "a" } },
              { update: { id: 2, label: "b" } },
              { update: { id: 1, label: "c" } }]) }
            """);

        result.Errors.Should().ContainSingle();
        result.Errors![0].Extensions!["actionIndex"].Should().Be(2);
    }

    [Fact]
    public async Task BatchWideRefusal_CarriesNoIndex()
    {
        var result = await ExecuteAsync(
            """
            mutation { contacts_batch(actions: [
              { delete: { id: 91 } }, { delete: { id: 92 } }, { delete: { id: 93 } }, { delete: { id: 94 } },
              { delete: { id: 95 } }, { delete: { id: 96 } }, { delete: { id: 97 } }]) }
            """);

        result.Errors.Should().ContainSingle();
        result.Errors![0].Message.Should().Contain("exceeds maximum");
        (result.Errors[0].Extensions?.ContainsKey("actionIndex") ?? false).Should().BeFalse();
    }

    // ---- harness -------------------------------------------------------------

    private static void AssertActionError(ExecutionResult result, string code, int index)
    {
        result.Errors.Should().ContainSingle(
            $"errors: {string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>())}");
        var error = result.Errors![0];
        error.Code.Should().Be(code, error.Message);
        error.Extensions.Should().NotBeNull();
        error.Extensions!["actionIndex"].Should().Be(index);
    }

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

    private static async Task<ExecutionResult> ExecuteAsync(string mutation)
    {
        var model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Rules)).LoadAsync();
        var schema = DbSchema.FromModel(model);
        await using var provider = BuildProductionServices();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?> { ["tenant_id"] = 1 };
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
