using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The tenant foreign-key check (<see cref="TenantForeignKeyMutationTransformer"/>) locks the
/// parents a write references so they cannot move to another tenant or vanish before it commits.
/// It used to take them <c>FOR UPDATE</c>, in the order the table's foreign keys enumerate.
/// Every row of a tenant references the tenant's one row, so one stalled write held up every
/// other write of the tenant, and two writes that reference the same account and person in
/// opposite orders deadlocked (an expense insert locks account then person, a time-entry update
/// person then account). Parents are now read under the weakest lock that keeps the check sound
/// (<c>FOR KEY SHARE</c> for the account, whose tenant column is its key; <c>FOR SHARE</c> for the
/// person) and in one order.
///
/// <para>Constraint names fix the enumeration order: <c>expenses</c> declares its account link
/// first (<c>e1_account</c>, <c>e2_person</c>), <c>time_entries</c> its person link first
/// (<c>t1_person</c>, <c>t2_account</c>), the shape of the deadlock found in production.</para>
/// </summary>
public sealed class PostgresTenantForeignKeyLockTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE accounts (id TEXT PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE people (
            id INT PRIMARY KEY,
            account_id TEXT NOT NULL,
            name TEXT NOT NULL,
            CONSTRAINT people_account FOREIGN KEY (account_id) REFERENCES accounts (id));
        CREATE TABLE expenses (
            id SERIAL PRIMARY KEY,
            account_id TEXT NOT NULL,
            person_id INT NOT NULL,
            amount INT NOT NULL,
            CONSTRAINT e1_account FOREIGN KEY (account_id) REFERENCES accounts (id),
            CONSTRAINT e2_person FOREIGN KEY (person_id) REFERENCES people (id));
        CREATE TABLE time_entries (
            id INT PRIMARY KEY,
            person_id INT NOT NULL,
            account_id TEXT NOT NULL,
            notes TEXT,
            CONSTRAINT t1_person FOREIGN KEY (person_id) REFERENCES people (id),
            CONSTRAINT t2_account FOREIGN KEY (account_id) REFERENCES accounts (id));
        INSERT INTO accounts VALUES ('acct-a', 'Studio');
        INSERT INTO people VALUES (1, 'acct-a', 'Mia');
        INSERT INTO time_entries SELECT g, 1, 'acct-a', 'start' FROM generate_series(1, 8) AS g;
        """;

    private static readonly string[] Metadata =
    {
        "public.accounts { tenant-filter: id }",
        "public.people { tenant-filter: account_id }",
        "public.expenses { tenant-filter: account_id }",
        "public.time_entries { tenant-filter: account_id }",
    };

    private readonly StallingExpenseHook _stall = new();
    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("tenant_fk_locks", Ddl, Metadata,
            services: s => s.AddSingleton<IInTransactionMutationHook>(_stall));
        // Load the schema before any fact times a write.
        PostgresGraphQlHost.AssertNoErrors(await AsMia("{ time_entries { data { id } } }"));
    }

    public async ValueTask DisposeAsync()
    {
        _stall.Release();
        if (_host is not null) await _host.DisposeAsync();
    }

    private async Task<JsonDocument> AsMia(string query)
    {
        var (_, body) = await _host!.SendAsync(query, ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"));
        return body;
    }

    private const string ExpenseInsert =
        """mutation { expenses(insert: { account_id: "acct-a", person_id: 1, amount: 5 }) }""";

    private static string EntryEdit(int id, string notes) =>
        $$"""mutation { time_entries(update: { id: {{id}}, person_id: 1, account_id: "acct-a", notes: "{{notes}}" }) }""";

    [Fact]
    public async Task A_write_held_open_in_its_transaction_does_not_stop_another_write_that_references_the_same_parents()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // The expense insert passes the tenant check (locking the account and the person), then
        // stalls inside its transaction, as a write waiting on some other row would.
        _stall.Arm();
        var held = AsMia(ExpenseInsert);
        try
        {
            await _stall.Entered.WaitAsync(TimeSpan.FromSeconds(30));

            var edit = AsMia(EntryEdit(1, "edited while an expense is open"));
            var finished = await Task.WhenAny(edit, Task.Delay(TimeSpan.FromSeconds(10)));

            finished.Should().BeSameAs(edit,
                "a time-entry edit references the account and person the open expense references, and must not queue behind it");
            PostgresGraphQlHost.AssertNoErrors(await edit);
        }
        finally
        {
            _stall.Release();
        }

        PostgresGraphQlHost.AssertNoErrors(await held);
        (await _host!.CountAsync("SELECT count(*) FROM time_entries WHERE id = 1 AND notes = 'edited while an expense is open'")).Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM expenses")).Should().Be(1);
    }

    [Fact]
    public async Task Expense_inserts_and_entry_edits_by_one_person_at_once_never_deadlock()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // Four workers, each alternating an expense insert (account, then person) with an edit of
        // its own time entries (person, then account), for a fixed number of rounds.
        const int workers = 4;
        const int rounds = 40;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, workers).Select(async worker =>
        {
            await start.Task;
            for (var round = 0; round < rounds; round++)
            {
                var query = round % 2 == 0 ? ExpenseInsert : EntryEdit(worker * 2 + 1 + (round / 2) % 2, $"w{worker} r{round}");
                using var reply = await AsMia(query);
                if (reply.RootElement.TryGetProperty("errors", out var errors))
                    failures.Enqueue(errors.GetRawText());
            }
        }).ToList();
        start.SetResult();
        await Task.WhenAll(tasks);

        failures.Should().BeEmpty(
            "no write here conflicts with another; a {0} here is two writes taking the same parents in opposite orders",
            BifrostExecutionError.SaveConflictCode);
        (await _host!.CountAsync("SELECT count(*) FROM expenses")).Should().Be(workers * rounds / 2);
    }

    [Fact]
    public async Task The_check_still_refuses_a_reference_to_another_tenants_parent()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        await using (var db = new Npgsql.NpgsqlConnection(_host!.ConnectionString))
        {
            await db.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand(
                "INSERT INTO accounts VALUES ('acct-b', 'Other'); INSERT INTO people VALUES (2, 'acct-b', 'Theirs');", db);
            await cmd.ExecuteNonQueryAsync();
        }

        var reply = await AsMia("""mutation { expenses(insert: { account_id: "acct-a", person_id: 2, amount: 5 }) }""");

        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString()
            .Should().Be(TenantForeignKeyMutationTransformer.RefusalMessage);
        (await _host.CountAsync("SELECT count(*) FROM expenses")).Should().Be(0);
    }

    /// <summary>
    /// After an expense is written, inside its transaction (so after the tenant check took its
    /// locks), waits until released when armed.
    /// </summary>
    private sealed class StallingExpenseHook : IInTransactionMutationHook
    {
        private volatile bool _armed;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Arm() => _armed = true;

        public void Release() => _released.TrySetResult();

        public bool AppliesTo(IDbTable table) => table.DbName == "expenses";

        public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
        {
            if (!_armed)
                return;
            _armed = false;
            _entered.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
    }
}
