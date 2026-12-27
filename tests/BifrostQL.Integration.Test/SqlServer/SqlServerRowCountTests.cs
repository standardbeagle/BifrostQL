using System.Globalization;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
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

    // The driver throws on reading a decimal that .NET's cannot hold, and nothing here needs it read.
    private const string UnreadableResult = "SELECT CAST(REPLICATE('9', 38) AS DECIMAL(38, 0)) FROM (VALUES (1), (2)) t(n);";

    [SkippableTheory, InlineData(0), InlineData(2)]
    public async Task A_result_a_trigger_returns_need_not_be_readable(int threshold)
    {
        await using (var pairs = await StartAsync(Setup.Plain, threshold, extra: $"CREATE TRIGGER pairs_talks ON pairs AFTER UPDATE, DELETE AS {UnreadableResult}"))
        {
            (await CountAsync(pairs, 1)).Should().Be(1);
            (await AnswerAsync(pairs, "pairs_batch", """(actions: [{ update: { a: 1, b: 1, name: "y" } }, { delete: { a: 1, b: 2 } }])""")).Should().Be(2);
        }
        await using var people = await StartAsync(Setup.Plain, threshold, extra: $"CREATE TRIGGER people_talks ON people AFTER INSERT AS {UnreadableResult}");
        (await AnswerAsync(people, "people", """(insert: { name: "x" })""")).Should().Be(100);
        (await AnswerAsync(people, "people_batch", """(actions: [{ insert: { name: "y" } }, { insert: { name: "z" } }])""")).Should().Be(2);
    }

    // The error comes after the first row of a set nobody reads.
    [SkippableFact]
    public async Task An_error_inside_a_result_a_trigger_returns_fails_the_write()
    {
        await using var host = await StartAsync(Setup.Plain, extra: "CREATE TRIGGER pairs_breaks ON pairs AFTER UPDATE AS SELECT 1 / n FROM (VALUES (1), (0)) t(n);");
        var reply = await host.PostAsync("""mutation { pairs(update: { a: 1, b: 1, name: "x" }) }""");
        reply.RootElement.TryGetProperty("errors", out _).Should().BeTrue();
        (await host.ScalarAsync("SELECT name FROM pairs WHERE b = 1")).Should().Be("a");
    }

    private const string TalkingOwners = "CREATE TRIGGER owners_talks ON owners AFTER INSERT AS SELECT 42;";

    [SkippableFact]
    public async Task A_batch_insert_hands_hooks_the_key_the_row_got()
    {
        var seen = new Recorder();
        await using var host = await StartAsync(Setup.Plain, seen: seen, extra: TalkingOwners);
        (await AnswerAsync(host, "owners_batch", """(actions: [{ insert: { name: "x" } }, { insert: { name: "y" } }])""")).Should().Be(2);
        seen.InsertedKeys.Should().Equal("100", "101");
    }

    // Owner 42 is another person's, so a check of that row refuses the write.
    [SkippableFact]
    public async Task A_batch_insert_is_judged_by_the_row_it_wrote()
    {
        await using var host = await StartAsync(Setup.Plain, extra: TalkingOwners, scopeOwners: true);
        (await AnswerAsync(host, "owners_batch", """(actions: [{ insert: { name: "x", person: "u-1" } }, { insert: { name: "y", person: "u-1" } }])""")).Should().Be(2);
        var refused = await host.PostAsync("""mutation { owners_batch(actions: [{ insert: { name: "z", person: "u-2" } }]) }""");
        refused.RootElement.TryGetProperty("errors", out _).Should().BeTrue("control: the scope is in force");
    }

    [SkippableTheory, InlineData(0), InlineData(2)]
    public async Task A_row_the_database_drops_from_a_batch_is_not_counted_and_raises_no_event(int threshold)
    {
        var seen = new Recorder();
        await using var host = await StartAsync(Setup.Plain, threshold, seen, committedOnly: threshold > 0);
        (await AnswerAsync(host, "codes_batch", """(actions: [{ insert: { code: "taken" } }, { insert: { code: "free" } }])""")).Should().Be(1);
        (await host.ScalarAsync("SELECT COUNT(*) FROM codes")).Should().Be(2);
        seen.Committed.Should().Equal("codes Insert 1");
        seen.CommittedCodes.Should().Equal("free");
        if (threshold == 0)
            seen.InTransaction.Should().Equal("codes Insert 0", "codes Insert 1");
    }

    [SkippableFact]
    public async Task A_saved_tree_puts_children_under_the_parent_it_wrote()
    {
        await using var host = await StartAsync(Setup.Plain, extra: TalkingOwners);
        (await AnswerAsync(host, "owners", """(sync: { name: "x", pets: [{ name: "p" }, { name: "q" }] })""")).Should().Be(100);
        (await host.ScalarAsync("SELECT COUNT(*) FROM pets WHERE owner_id = 100")).Should().Be(2);
        (await host.ScalarAsync("SELECT COUNT(*) FROM pets")).Should().Be(3, "the third is the one owner 42 had");
    }

    // The first drops the row and says so. The second says one row and gives no key.
    [SkippableTheory]
    [InlineData("CREATE UNIQUE INDEX owners_names ON owners(name) WITH (IGNORE_DUP_KEY = ON);")]
    [InlineData("CREATE TRIGGER owners_drops ON owners INSTEAD OF INSERT AS SET NOCOUNT ON;")]
    public async Task A_saved_tree_whose_parent_was_not_stored_fails_and_changes_nothing(string drops)
    {
        await using var host = await StartAsync(Setup.Plain, extra: drops);
        var reply = await host.PostAsync("""mutation { owners(sync: { name: "taken", pets: [{ name: "p" }] }) }""");
        (await host.ScalarAsync("SELECT COUNT(*) FROM pets")).Should().Be(1);
        (await host.ScalarAsync("SELECT COUNT(*) FROM owners")).Should().Be(1);
        reply.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue();
        errors[0].GetProperty("message").GetString().Should().Contain("nothing was saved");
    }

    [SkippableFact]
    public async Task A_saved_tree_does_not_link_to_a_key_the_caller_chose_for_a_dropped_parent()
    {
        await using var host = await StartAsync(Setup.Plain, extra: "CREATE UNIQUE INDEX authors_names ON authors(name) WITH (IGNORE_DUP_KEY = ON);");
        var reply = await host.PostAsync("""mutation { authors(sync: { id: 5, name: "a", books: [{ id: 2, title: "x", version: 1 }] }) }""");
        reply.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue();
        errors[0].GetProperty("message").GetString().Should().Contain("nothing was saved");
        (await host.ScalarAsync("SELECT COUNT(*) FROM books")).Should().Be(1);
    }

    [SkippableFact]
    public async Task A_saved_tree_goes_on_without_a_childless_row_the_database_dropped()
    {
        var seen = new Recorder();
        await using var host = await StartAsync(Setup.Plain, seen: seen, extra: "CREATE UNIQUE INDEX pets_names ON pets(name) WITH (IGNORE_DUP_KEY = ON);");
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { owners(sync: { name: "x", pets: [{ name: "rex" }, { name: "p" }] }) }"""));
        (await host.ScalarAsync("SELECT COUNT(*) FROM pets")).Should().Be(2);
        seen.InTransaction.Should().Equal("owners Insert 1", "pets Insert 0", "pets Insert 1");
    }

    /// <summary>A host's own resolver gets the driver's count of whatever SQL it runs.</summary>
    private abstract class HostResolver : DatabaseResolverBase
    {
        public static ValueTask<int> RunAsync(IDbConnFactory factory, string sql) => ExecuteNonQueryAsync(factory, sql, new());
    }

    [SkippableTheory]
    [InlineData("UPDATE pairs SET name = N'x'; UPDATE contacts SET name = N'x' WHERE id = 1;", 3)]
    [InlineData("UPDATE pairs SET name = N'x'; RETURN", 2)]
    public async Task A_resolver_of_a_host_is_told_what_the_driver_counts(string sql, int expected)
    {
        await using var host = await StartAsync(Setup.Plain);
        (await HostResolver.RunAsync(new BifrostQL.SqlServer.SqlServerDbConnFactory(host.ConnectionString), sql)).Should().Be(expected);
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
        public List<string?> InsertedKeys { get; } = new();
        public List<object?> CommittedCodes { get; } = new();

        public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
        {
            await Record(InTransaction, context);
            if (context.MutationType == MutationType.Insert)
                InsertedKeys.Add(Convert.ToString(context.Result, CultureInfo.InvariantCulture));
            await using var command = context.Connection!.CreateCommand();
            command.Transaction = context.Transaction;
            command.CommandText = "SELECT @@OPTIONS & 512";
            NoCount.Add((int)(await command.ExecuteScalarAsync())! != 0);
        }

        public ValueTask OnMutationAsync(MutationObserverContext context)
        {
            CommittedCodes.Add(context.Data.TryGetValue("code", out var code) ? code : null);
            return Record(Committed, context);
        }

        private static ValueTask Record(List<string> to, MutationObserverContext context)
        {
            to.Add($"{context.Table.DbName} {context.MutationType} {context.AffectedRows}");
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<SqlServerGraphQlHost> StartAsync(Setup setup, int threshold = 0, Recorder? seen = null, string? extra = null, bool committedOnly = false, bool scopeOwners = false)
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
            CREATE TABLE owners (id INT IDENTITY(100, 1) PRIMARY KEY, name NVARCHAR(20) NOT NULL, person NVARCHAR(20) NULL);
            CREATE TABLE pets (id INT IDENTITY(100, 1) PRIMARY KEY, owner_id INT NULL REFERENCES owners(id), name NVARCHAR(20) NOT NULL);
            CREATE TABLE codes (id INT IDENTITY(100, 1) PRIMARY KEY, code NVARCHAR(20) NOT NULL);
            CREATE UNIQUE INDEX codes_once ON codes(code) WITH (IGNORE_DUP_KEY = ON);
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
            INSERT INTO codes VALUES (N'taken');
            SET IDENTITY_INSERT owners ON;
            INSERT INTO owners (id, name, person) VALUES (42, N'taken', N'u-2');
            SET IDENTITY_INSERT owners OFF;
            DBCC CHECKIDENT ('owners', RESEED, 100) WITH NO_INFOMSGS;
            INSERT INTO pets VALUES (42, N'rex');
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
            foreach (var table in new[] { "contacts", "pairs", "people", "docs", "tickets", "authors", "books", "owners", "pets", "codes", "audit_log", "operation_ids" })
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
                $"dbo.people {{ operation-id: optional; bulk-batch-threshold: {threshold} }}",
                $"dbo.codes {{ bulk-batch-threshold: {threshold} }}",
                scopeOwners ? "dbo.owners { policy-write-scope: person = {user_id} }" : "dbo.owners { bulk-batch-threshold: 0 }",
                "dbo.docs { soft-delete: deleted_at }",
                "dbo.books { concurrency-token: version }",
                "dbo.tickets { state-column: status; initial-state: open; states: open,closed; transitions: open->closed@ticket.closed; state-audit: in-transaction }",
            },
            noCount: setup == Setup.NoCount,
            services: seen is null ? null : services =>
            {
                services.AddSingleton<IMutationObserver>(seen);
                // A hook that wants every row keeps a batch from being written as a set.
                if (!committedOnly)
                    services.AddSingleton<IInTransactionMutationHook>(seen);
            },
            user: "u-1");
    }
}
