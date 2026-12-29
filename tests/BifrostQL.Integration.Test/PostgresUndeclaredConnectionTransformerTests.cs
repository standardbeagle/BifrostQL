using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A host's transformer that reads through <see cref="MutationTransformContext.Connection"/> without
/// declaring <see cref="IMutationTransformer.RequiresWriteTransaction"/> sees the rows its batch wrote
/// before the one it judges, on every path that otherwise judges a batch's rows together.
/// </summary>
public sealed class PostgresUndeclaredConnectionTransformerTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE accounts (id TEXT PRIMARY KEY);
        CREATE TABLE projects (id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id));
        CREATE TABLE plain_orders (id INT PRIMARY KEY, open BOOLEAN NOT NULL DEFAULT true, title TEXT);
        CREATE TABLE recorded_orders (LIKE plain_orders INCLUDING ALL);
        CREATE TABLE staged_orders (LIKE plain_orders INCLUDING ALL);
        CREATE TABLE transaction_orders (LIKE plain_orders INCLUDING ALL);
        CREATE TABLE hooked_orders (LIKE plain_orders INCLUDING ALL);
        CREATE TABLE free_orders (LIKE plain_orders INCLUDING ALL);
        CREATE TABLE free_staged_orders (LIKE plain_orders INCLUDING ALL);
        CREATE TABLE project_orders (
            LIKE plain_orders INCLUDING ALL, account_id TEXT NOT NULL REFERENCES accounts (id),
            project_id INT NOT NULL REFERENCES projects (id));
        CREATE TABLE plain_steps (id INT PRIMARY KEY, after INT);
        CREATE TABLE recorded_steps (LIKE plain_steps INCLUDING ALL);
        CREATE TABLE staged_steps (LIKE plain_steps INCLUDING ALL);
        CREATE TABLE change_history (
            id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL, op TEXT NOT NULL,
            actor TEXT NULL, changed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            before JSONB NULL, after JSONB NULL, changed_columns JSONB NULL);
        INSERT INTO accounts VALUES ('acct-a');
        INSERT INTO projects VALUES (1, 'acct-a');
        """;

    private static readonly string[] Metadata =
    {
        ":root { history-table: public.change_history; user-audit-key: user_id }",
        "public.accounts { tenant-filter: id }",
        "public.projects { tenant-filter: account_id }",
        "public.recorded_orders { history: enabled; bulk-batch-threshold: 2 }",
        "public.staged_orders { bulk-batch-threshold: 2 }",
        "public.free_staged_orders { bulk-batch-threshold: 2 }",
        "public.project_orders { tenant-filter: account_id; bulk-batch-threshold: 2 }",
        "public.recorded_steps { history: enabled }",
        "public.staged_steps { bulk-batch-threshold: 2 }",
    };

    private readonly CountingHook _hook = new();
    private PostgresGraphQlHost? _host;
    private NpgsqlStatements? _statements;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("undeclared_reads", Ddl, Metadata,
            services: s => s.AddSingleton<IBeforeCommitMutationHook>(_hook),
            bifrost: o => o.AddMutationTransformers(new IMutationTransformer[] { new AtMostTwoOpen(), new AfterAStoredStep() }));
        _statements = new NpgsqlStatements(new NpgsqlConnectionStringBuilder(_host.ConnectionString).Database!);
    }

    public async ValueTask DisposeAsync()
    {
        _statements?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("plain_orders", "")]
    [InlineData("recorded_orders", "")]
    [InlineData("staged_orders", "")]
    [InlineData("transaction_orders", "")]
    [InlineData("project_orders", ", project_id: 1")]
    public async Task An_insert_is_judged_after_the_batchs_earlier_inserts(string table, string columns)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await InsertAsync(table, columns, 1, 2));
        await _host!.RowsAsync($"DELETE FROM {table}");
        var reply = await InsertAsync(table, columns, 1, 2, 3, 4);

        ShouldRefuseTheThird(reply);
        (await _host.CountAsync($"SELECT count(*) FROM {table}")).Should().Be(0, "the batch is refused whole");
    }

    [Theory]
    [InlineData("recorded_orders")]
    [InlineData("staged_orders")]
    public async Task An_update_is_judged_after_the_batchs_earlier_updates(string table)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        await _host!.RowsAsync($"INSERT INTO {table} (id, open) SELECT i, false FROM generate_series(1, 4) i");

        PostgresGraphQlHost.AssertNoErrors(await OpenAsync(table, 1, 2));
        await _host.RowsAsync($"UPDATE {table} SET open = false");
        var reply = await OpenAsync(table, 1, 2, 3, 4);

        ShouldRefuseTheThird(reply);
        (await _host.CountAsync($"SELECT count(*) FROM {table} WHERE open")).Should().Be(0, "the batch is refused whole");
    }

    /// <summary>The first row reads nothing; the second reads it back and throws when it is not there yet.</summary>
    [Theory]
    [InlineData("plain_steps")]
    [InlineData("recorded_steps")]
    [InlineData("staged_steps")]
    public async Task A_row_may_rest_on_one_inserted_before_it(string table)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia(
            $"mutation {{ {table}_batch(actions: [{{ insert: {{ id: 1 }} }}, {{ insert: {{ id: 2, after: 1 }} }}, {{ insert: {{ id: 3, after: 2 }} }}]) }}"));

        (await _host!.CountAsync($"SELECT count(*) FROM {table}")).Should().Be(3);
    }

    /// <summary>The rows judged before the first read keep their shared statement, and no row's hook runs twice.</summary>
    [Fact]
    public async Task A_read_in_the_middle_of_a_run_runs_no_hook_twice()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { hooked_orders_batch(actions: [
                { insert: { id: 1, open: false } }, { insert: { id: 2, open: false } },
                { insert: { id: 3, open: true } }, { insert: { id: 4, open: true } }]) }
            """));

        (await _host!.CountAsync("SELECT count(*) FROM hooked_orders")).Should().Be(4);
        _hook.Ids.Should().Equal(1, 2, 3, 4);
        _statements!.Count("INSERT INTO", "\"hooked_orders\"").Should().Be(3);
    }

    [Theory]
    [InlineData("free_orders")]
    [InlineData("free_staged_orders")]
    public async Task A_transformer_that_reads_nothing_keeps_the_shared_statement(string table)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await InsertAsync(table, "", 1, 2, 3, 4));

        (await _host!.CountAsync($"SELECT count(*) FROM {table}")).Should().Be(4);
        _statements!.Count("INSERT INTO", $"\"{table}\"").Should().Be(1);
    }

    private static void ShouldRefuseTheThird(JsonDocument reply)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Contain(AtMostTwoOpen.Refusal);
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(2);
    }

    private Task<JsonDocument> InsertAsync(string table, string columns, params int[] ids)
        => AsMia($"mutation {{ {table}_batch(actions: [{string.Join(",", ids.Select(id => $"{{ insert: {{ id: {id}, open: true{columns} }} }}"))}]) }}");

    private Task<JsonDocument> OpenAsync(string table, params int[] ids)
        => AsMia($"mutation {{ {table}_batch(actions: [{string.Join(",", ids.Select(id => $"{{ update: {{ id: {id}, open: true }} }}"))}]) }}");

    private async Task<JsonDocument> AsMia(string query)
        => (await _host!.SendAsync(query, ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"))).Body;

    /// <summary>A host's rule that never declares its read. On <c>free_</c> tables it reads nothing.</summary>
    private sealed class AtMostTwoOpen : IMutationTransformer
    {
        public const string Refusal = "At most two orders may be open.";

        public int Priority => 250;

        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
            => table.DbName.EndsWith("_orders", StringComparison.Ordinal);

        public async ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            var judged = data.TryGetValue("open", out var open) && open is true
                && !table.DbName.StartsWith("free_", StringComparison.Ordinal);
            var errors = judged && await CountOpenAsync(table, context) >= 2 ? new[] { Refusal } : Array.Empty<string>();
            return new MutationTransformResult { MutationType = mutationType, Data = data, Errors = errors };
        }

        private static async Task<long> CountOpenAsync(IDbTable table, MutationTransformContext context)
        {
            var viaTransaction = table.DbName == "transaction_orders";
            var transaction = context.Transaction;
            if ((viaTransaction ? transaction?.Connection : context.Connection) is not { } connection)
                return 0;
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"SELECT count(*) FROM {table.DbName} WHERE open";
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(context.CancellationToken));
        }
    }

    /// <summary>A host's rule that throws its refusal: the step a row names must be stored.</summary>
    private sealed class AfterAStoredStep : IMutationTransformer
    {
        public int Priority => 251;

        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
            => table.DbName.EndsWith("_steps", StringComparison.Ordinal);

        public async ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            if (data.TryGetValue("after", out var after) && after is not null
                && await context.LoadRowForUpdateAsync(table, new[] { "id" }, new Dictionary<string, object?> { ["id"] = after }) is null)
                throw new BifrostExecutionError("The step before is not stored.");
            return new MutationTransformResult { MutationType = mutationType, Data = data };
        }
    }

    private sealed class CountingHook : IBeforeCommitMutationHook
    {
        public List<int> Ids { get; } = new();

        public bool AppliesTo(IDbTable table) => table.DbName == "hooked_orders";

        public ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
        {
            Ids.Add(Convert.ToInt32(context.Data["id"]));
            return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }
    }
}
