using System.Text.Json;
using BifrostQL.Core.Modules;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test.SqlServer;

/// <summary>
/// What a write answers does not depend on the row count the driver reports, which NOCOUNT hides and a
/// trigger's own writes add to (#206).
/// </summary>
public sealed class SqlServerRowCountTests
{
    public enum Setup { Plain, NoCount, TriggerCopiesRows, TriggerAlwaysWrites }

    private const string Stale = "version: 9";
    private const string Current = "version: 1";

    public static TheoryData<Setup> Setups => new() { Setup.Plain, Setup.NoCount, Setup.TriggerCopiesRows, Setup.TriggerAlwaysWrites };

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task An_update_with_a_stale_token_is_a_conflict(Setup setup)
    {
        await using var host = await StartAsync(setup);
        await ConflictsAsync(host, $$"""mutation { contacts(update: { id: 1, name: "x", {{Stale}} }) }""");
    }

    // Only an update enforces the token. A delete takes it as one more column to match.
    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_delete_answers_the_rows_it_deleted(Setup setup)
    {
        await using var host = await StartAsync(setup);
        (await AnswerAsync(host, "contacts", "(delete: { id: 7 })")).Should().Be(0);
        (await AnswerAsync(host, "contacts", $"(delete: {{ id: 1, {Stale} }})")).Should().Be(0);
        (await NamesAsync(host)).Should().Equal("a", "b");
        (await AnswerAsync(host, "contacts", "(delete: { id: 1 })")).Should().Be(1);
        (await NamesAsync(host)).Should().Equal("b");
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_batch_written_per_row_with_a_stale_token_is_a_conflict(Setup setup)
    {
        await using var host = await StartAsync(setup);
        await ConflictsAsync(host, $$"""mutation { contacts_batch(actions: [{ update: { id: 1, name: "x", {{Current}} } }, { update: { id: 2, name: "y", {{Stale}} } }]) }""");
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_batch_written_as_a_set_with_a_stale_token_is_a_conflict(Setup setup)
    {
        await using var host = await StartAsync(setup, threshold: 2);
        await ConflictsAsync(host, $$"""mutation { contacts_batch(actions: [{ update: { id: 1, name: "x", {{Current}} } }, { update: { id: 2, name: "y", {{Stale}} } }]) }""");
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task An_update_that_changes_its_row_succeeds(Setup setup)
    {
        await using var host = await StartAsync(setup);
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync($$"""mutation { contacts(update: { id: 1, name: "x", {{Current}} }) }"""));
        (await NamesAsync(host)).Should().Equal("x", "b");
    }

    // The field answers the count where the key has several columns.
    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task An_update_answers_one_for_its_row(Setup setup)
    {
        await using var host = await StartAsync(setup);
        (await CountAsync(host, 1)).Should().Be(1);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task An_update_answers_zero_for_no_row(Setup setup)
    {
        await using var host = await StartAsync(setup);
        (await CountAsync(host, 7)).Should().Be(0);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_batch_answers_the_rows_it_changed(Setup setup)
    {
        const string actions = """(actions: [{ update: { a: 1, b: 1, name: "x" } }, { update: { a: 1, b: 7, name: "x" } }, { delete: { a: 1, b: 2 } }, { delete: { a: 1, b: 8 } }])""";
        await using (var perRow = await StartAsync(setup))
            (await AnswerAsync(perRow, "pairs_batch", actions)).Should().Be(2);
        await using (var asSet = await StartAsync(setup, threshold: 2))
            (await AnswerAsync(asSet, "pairs_batch", actions)).Should().Be(2);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_filtered_update_answers_the_rows_it_changed(Setup setup)
    {
        await using var host = await StartAsync(setup);
        (await AnswerAsync(host, "pairs", """(updateWhere: { set: { name: "x" }, where: { a: { _eq: 1 } } })""")).Should().Be(2);
        (await AnswerAsync(host, "pairs", """(updateWhere: { set: { name: "y" }, where: { a: { _eq: 7 } } })""")).Should().Be(0);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_soft_delete_answers_the_rows_it_marked(Setup setup)
    {
        await using var host = await StartAsync(setup);
        (await AnswerAsync(host, "docs", "(delete: { id: 1 })")).Should().Be(1);
        (await AnswerAsync(host, "docs", "(delete: { id: 1 })")).Should().Be(0, "it is marked already");
        (await AnswerAsync(host, "docs", "(delete: { id: 7 })")).Should().Be(0);
        (await host.ScalarAsync("SELECT COUNT(*) FROM docs WHERE deleted_at IS NULL")).Should().Be(1);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_batch_answers_the_rows_it_marked(Setup setup)
    {
        const string actions = "(actions: [{ delete: { id: 1 } }, { delete: { id: 7 } }])";
        await using (var perRow = await StartAsync(setup))
            (await AnswerAsync(perRow, "docs_batch", actions)).Should().Be(1);
        await using (var asSet = await StartAsync(setup, threshold: 2))
            (await AnswerAsync(asSet, "docs_batch", actions)).Should().Be(1);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_saved_tree_with_a_stale_token_is_a_conflict_and_changes_nothing(Setup setup)
    {
        await using var host = await StartAsync(setup);
        var stale = await host.PostAsync($$"""mutation { authors(sync: { id: 1, name: "x", books: [{ id: 1, title: "y", {{Stale}} }] }) }""");
        (await host.ScalarAsync("SELECT CONCAT(a.name, b.title) FROM authors a, books b")).Should().Be("ab");
        AssertConflict(stale);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_saved_tree_tells_hooks_of_the_rows_it_deleted(Setup setup)
    {
        var seen = new Recorder();
        await using var host = await StartAsync(setup, seen: seen);
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { authors(sync: { id: 1, name: "x", books: [] }) }"""));
        (await host.ScalarAsync("SELECT COUNT(*) FROM books")).Should().Be(0);
        seen.InTransaction.Should().BeEquivalentTo("authors Update 1", "books Delete 1");
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task Hooks_hear_the_count_and_observers_only_of_a_changed_row(Setup setup)
    {
        var seen = new Recorder();
        await using var host = await StartAsync(setup, seen: seen);
        await AnswerAsync(host, "pairs", """(update: { a: 1, b: 7, name: "x" })""");
        await AnswerAsync(host, "pairs", "(delete: { a: 1, b: 7 })");
        seen.InTransaction.Should().Equal("pairs Update 0", "pairs Delete 0");
        seen.Committed.Should().BeEmpty();
        seen.InTransaction.Clear();

        await AnswerAsync(host, "pairs", """(update: { a: 1, b: 1, name: "x" })""");
        await AnswerAsync(host, "pairs", "(delete: { a: 1, b: 1 })");
        await AnswerAsync(host, "people", """(insert: { name: "x" })""");
        var expected = new[] { "pairs Update 1", "pairs Delete 1", "people Insert 1" };
        seen.InTransaction.Should().Equal(expected);
        seen.Committed.Should().Equal(expected);
        seen.NoCount.Should().AllBeEquivalentTo(setup == Setup.NoCount, "control: the setup is in force on the write's connection, and stays so");
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task An_insert_answers_its_generated_key(Setup setup)
    {
        await using var host = await StartAsync(setup);
        (await AnswerAsync(host, "people", """(insert: { name: "x" })""")).Should().Be(100);
        (await AnswerAsync(host, "people", """(insert: { name: "y" })""")).Should().Be(101);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_state_transition_leaves_its_audit_row(Setup setup)
    {
        await using var host = await StartAsync(setup);
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }"""));
        (await host.ScalarAsync("SELECT status FROM tickets")).Should().Be("closed");
        (await host.ScalarAsync("SELECT COUNT(*) FROM audit_log")).Should().Be(1);
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_write_with_an_operation_id_is_recorded_and_runs_once(Setup setup)
    {
        await using var host = await StartAsync(setup);
        const string write = """(insert: { name: "x" }, _operationId: "op-1")""";
        (await AnswerAsync(host, "people", write)).Should().Be(100);
        (await AnswerAsync(host, "people", write)).Should().Be(100, "the second answer is the recorded one");
        (await host.ScalarAsync("SELECT COUNT(*) FROM people")).Should().Be(1);
        (await host.ScalarAsync("SELECT COUNT(*) FROM operation_ids WHERE result IS NOT NULL")).Should().Be(1);
    }

    [SkippableFact]
    public async Task A_result_set_a_trigger_returns_is_not_taken_for_the_count()
    {
        await using var host = await StartAsync(Setup.Plain, extra: "CREATE TRIGGER pairs_talks ON pairs AFTER UPDATE, DELETE AS SELECT 42; SELECT 43, N'x' WHERE 1 = 0;");
        (await CountAsync(host, 1)).Should().Be(1);
        (await CountAsync(host, 7)).Should().Be(0);
        (await AnswerAsync(host, "pairs", "(delete: { a: 1, b: 1 })")).Should().Be(1);
    }

    [SkippableFact]
    public async Task A_result_set_a_trigger_returns_is_not_taken_for_the_count_of_a_set()
    {
        await using var host = await StartAsync(Setup.Plain, threshold: 2, extra: "CREATE TRIGGER contacts_talks ON contacts AFTER UPDATE AS SELECT 42;");
        await ConflictsAsync(host, $$"""mutation { contacts_batch(actions: [{ update: { id: 1, name: "x", {{Current}} } }, { update: { id: 2, name: "y", {{Stale}} } }]) }""");
        (await AnswerAsync(host, "contacts_batch", $$"""(actions: [{ update: { id: 1, name: "x", {{Current}} } }, { update: { id: 2, name: "y", {{Current}} } }])""")).Should().Be(2);
    }

    // 512 is NOCOUNT's bit. The server's connections and this one are of one pool.
    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task The_next_user_of_a_pooled_connection_finds_the_default_setting(Setup setup)
    {
        await using var host = await StartAsync(setup, threshold: 2);
        var before = await host.ScalarAsync("SELECT @@OPTIONS & 512");
        foreach (var version in new[] { Current, Stale })
        {
            await host.PostAsync($$"""mutation { contacts(update: { id: 1, name: "x", {{version}} }) }""");
            await host.PostAsync($$"""mutation { contacts_batch(actions: [{ update: { id: 1, name: "x", {{version}} } }, { update: { id: 2, name: "y", {{version}} } }]) }""");
            (await host.ScalarAsync("SELECT @@OPTIONS & 512")).Should().Be(before);
        }
    }

    // RAISERROR of a trigger that does not roll back arrives after the statement's own results.
    [SkippableFact]
    public async Task An_error_a_trigger_raises_fails_the_write()
    {
        await using var host = await StartAsync(Setup.Plain,
            extra: "CREATE TRIGGER pairs_refuses ON pairs AFTER UPDATE AS SELECT 42; RAISERROR(N'refused', 16, 1);");
        var reply = await host.PostAsync("""mutation { pairs(update: { a: 1, b: 1, name: "x" }) }""");
        reply.RootElement.TryGetProperty("errors", out _).Should().BeTrue();
        (await host.ScalarAsync("SELECT name FROM pairs WHERE b = 1")).Should().Be("a");
    }

    // The statement's count is of the rows it matched, whatever the trigger then writes.
    [SkippableTheory, InlineData(false), InlineData(true)]
    public async Task An_instead_of_trigger_does_not_change_the_count(bool noCount)
    {
        await using var host = await StartAsync(noCount ? Setup.NoCount : Setup.Plain, extra: """
            CREATE TRIGGER pairs_instead ON pairs INSTEAD OF UPDATE AS
            INSERT INTO audit VALUES (N'1'), (N'2'), (N'3');
            UPDATE p SET name = i.name FROM pairs p JOIN inserted i ON i.a = p.a AND i.b = p.b;
            """);
        (await CountAsync(host, 1)).Should().Be(1);
        (await host.ScalarAsync("SELECT name FROM pairs WHERE b = 1")).Should().Be("x");
        (await CountAsync(host, 7)).Should().Be(0);
    }

    [SkippableFact]
    public async Task An_instead_of_trigger_that_drops_the_row_leaves_the_count()
    {
        await using var host = await StartAsync(Setup.Plain, extra: "CREATE TRIGGER pairs_drops ON pairs INSTEAD OF UPDATE AS SET NOCOUNT ON;");
        (await CountAsync(host, 1)).Should().Be(1);
        (await host.ScalarAsync("SELECT name FROM pairs WHERE b = 1")).Should().Be("a");
    }

    private static Task<int> CountAsync(SqlServerGraphQlHost host, int b) =>
        AnswerAsync(host, "pairs", $$"""(update: { a: 1, b: {{b}}, name: "x" })""");

    private static async Task<int> AnswerAsync(SqlServerGraphQlHost host, string field, string arguments)
    {
        var reply = await host.PostAsync($"mutation {{ {field}{arguments} }}");
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty(field).GetInt32();
    }

    private static async Task ConflictsAsync(SqlServerGraphQlHost host, string mutation)
    {
        var reply = await host.PostAsync(mutation);
        (await NamesAsync(host)).Should().Equal(new[] { "a", "b" }, "a stale write changes nothing");
        AssertConflict(reply);
    }

    private static void AssertConflict(JsonDocument reply)
    {
        reply.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue("the caller must hear of it, and heard {0}", reply.RootElement.GetRawText());
        errors[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be("CONFLICT", errors.GetRawText());
    }

    private static async Task<string?[]> NamesAsync(SqlServerGraphQlHost host)
    {
        var stored = await host.PostAsync("{ contacts(sort: [id_asc]) { data { name } } }");
        PostgresGraphQlHost.AssertNoErrors(stored);
        return stored.RootElement.GetProperty("data").GetProperty("contacts").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("name").GetString()).ToArray();
    }

    /// <summary>What the hooks were told, as "table verb rows".</summary>
    private sealed class Recorder : IInTransactionMutationHook, IMutationObserver
    {
        public List<string> InTransaction { get; } = new();
        public List<string> Committed { get; } = new();
        public List<bool> NoCount { get; } = new();

        public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
        {
            await Record(InTransaction, context);
            await using var command = context.Connection!.CreateCommand();
            command.Transaction = context.Transaction;
            command.CommandText = "SELECT @@OPTIONS & 512";
            NoCount.Add((int)(await command.ExecuteScalarAsync())! != 0);
        }

        public ValueTask OnMutationAsync(MutationObserverContext context) => Record(Committed, context);

        private static ValueTask Record(List<string> to, MutationObserverContext context)
        {
            to.Add($"{context.Table.DbName} {context.MutationType} {context.AffectedRows}");
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<SqlServerGraphQlHost> StartAsync(Setup setup, int threshold = 0, Recorder? seen = null, string? extra = null)
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        var batches = new List<string>
        {
            """
            CREATE TABLE contacts (id INT PRIMARY KEY, name NVARCHAR(20) NOT NULL, version INT NOT NULL);
            CREATE TABLE pairs (a INT NOT NULL, b INT NOT NULL, name NVARCHAR(20) NOT NULL, PRIMARY KEY (a, b));
            CREATE TABLE people (id INT IDENTITY(100, 1) PRIMARY KEY, name NVARCHAR(20) NOT NULL);
            CREATE TABLE docs (id INT PRIMARY KEY, name NVARCHAR(20) NOT NULL, deleted_at DATETIME2 NULL);
            CREATE TABLE tickets (id INT PRIMARY KEY, status NVARCHAR(20) NOT NULL);
            CREATE TABLE authors (id INT PRIMARY KEY, name NVARCHAR(20) NOT NULL);
            CREATE TABLE books (id INT PRIMARY KEY, author_id INT NOT NULL REFERENCES authors(id), title NVARCHAR(20) NOT NULL, version INT NOT NULL);
            CREATE TABLE audit (entry NVARCHAR(20) NOT NULL);
            CREATE TABLE audit_log (audit_id INT IDENTITY PRIMARY KEY, action NVARCHAR(100) NOT NULL, entity_type NVARCHAR(100) NOT NULL,
                entity_id NVARCHAR(100) NULL, actor_user_id NVARCHAR(100) NULL, tenant_id NVARCHAR(100) NULL,
                summary NVARCHAR(400) NULL, created_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME());
            CREATE TABLE operation_ids (tenant VARCHAR(100) NOT NULL, caller VARCHAR(100) NOT NULL, operation_id VARCHAR(100) NOT NULL,
                field_name VARCHAR(100) NOT NULL, table_name VARCHAR(100) NOT NULL, action VARCHAR(20) NOT NULL, target_key VARCHAR(400) NOT NULL,
                input_hash VARCHAR(100) NOT NULL, result VARCHAR(400) NULL, created_at DATETIME2 NOT NULL,
                PRIMARY KEY (tenant, caller, operation_id, field_name));
            INSERT INTO contacts VALUES (1, N'a', 1), (2, N'b', 1);
            INSERT INTO pairs VALUES (1, 1, N'a'), (1, 2, N'b');
            INSERT INTO docs VALUES (1, N'a', NULL), (2, N'b', NULL);
            INSERT INTO tickets VALUES (1, N'open');
            INSERT INTO authors VALUES (1, N'a');
            INSERT INTO books VALUES (1, 1, N'b', 1);
            """,
        };
        // Neither body says SET NOCOUNT ON, so what it writes is counted too.
        var body = setup switch
        {
            Setup.TriggerCopiesRows => "INSERT INTO audit SELECT N'copied' FROM deleted; INSERT INTO audit SELECT N'copied' FROM inserted",
            Setup.TriggerAlwaysWrites => "INSERT INTO audit VALUES (N'1'), (N'2'), (N'3')",
            _ => null,
        };
        if (body is not null)
            foreach (var table in new[] { "contacts", "pairs", "people", "docs", "tickets", "authors", "books", "audit_log", "operation_ids" })
                batches.Add($"CREATE TRIGGER {table}_audit ON {table} AFTER INSERT, UPDATE, DELETE AS {body}");
        if (extra is not null)
            batches.Add(extra);
        return await SqlServerGraphQlHost.StartAsync("row counts", batches,
            new[]
            {
                ":root { operation-id-store: operation_ids }",
                "dbo.operation_ids { visibility: hidden }",
                $"dbo.contacts {{ concurrency-token: version; bulk-batch-threshold: {threshold} }}",
                $"dbo.pairs {{ filtered-update: enabled; bulk-batch-threshold: {threshold} }}",
                "dbo.people { operation-id: optional }",
                "dbo.docs { soft-delete: deleted_at }",
                "dbo.books { concurrency-token: version }",
                "dbo.tickets { state-column: status; initial-state: open; states: open,closed; transitions: open->closed@ticket.closed; state-audit: in-transaction }",
            },
            noCount: setup == Setup.NoCount,
            services: seen is null ? null : services => services.AddSingleton<IInTransactionMutationHook>(seen).AddSingleton<IMutationObserver>(seen),
            user: "u-1");
    }
}
