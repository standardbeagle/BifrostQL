using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>policy-write-when</c> end to end on PostgreSQL and SQL Server, behind the production
/// registrar: a stored row that fails the condition is refused with the declared code on the
/// single-row, <c>_batch</c> and <c>save</c> doors, admins included, and a row the caller cannot
/// reach never answers with it. ann is an admin of acct-a.
/// <para><c>item_types</c>: #1 protected, #2 open, #3 another tenant's protected row, #4 whose
/// flag is NULL. <c>entries</c> judges updates and deletes on a NULL test, <c>notes</c> judges
/// only deletes, on a table that soft-deletes.</para>
/// </summary>
public sealed class WriteWhenIntegrationTests
{
    private const string Refused = "This record can no longer be changed this way.";
    private static readonly Caller Ann = new("ann", "ann@example.com");

    private static string[] Metadata(string schema) => new[]
    {
        $":root {{ user-context-function: {schema}.sign_in_context; policy-admin-role: admin }}",
        $"{schema}.item_types {{ tenant-filter: account_id; policy-write-when: is_protected = false; " +
        "policy-write-when-code: protected_item_type; policy-write-when-actions: update,delete }",
        $"{schema}.entries {{ policy-write-when: locked_at is null AND status <> 'billed'; policy-write-when-code: entry_locked }}",
        $"{schema}.notes {{ soft-delete: deleted_at; policy-write-when: pinned = false; policy-write-when-code: note_pinned; " +
        "policy-write-when-actions: delete }",
    };

    private const string PgDdl =
        """
        CREATE TABLE people (subject text PRIMARY KEY, email text NOT NULL, account_id text NOT NULL, role text NOT NULL);
        INSERT INTO people VALUES ('ann', 'ann@example.com', 'acct-a', 'admin');
        CREATE TABLE item_types (id int PRIMARY KEY, account_id text NOT NULL, name text NOT NULL, is_protected boolean NULL);
        INSERT INTO item_types VALUES (1, 'acct-a', 'one', true), (2, 'acct-a', 'two', false), (3, 'acct-b', 'three', true),
          (4, 'acct-a', 'four', NULL);
        CREATE TABLE sheets (id int PRIMARY KEY, name text NOT NULL);
        INSERT INTO sheets VALUES (1, 'sheet');
        CREATE TABLE entries (id int PRIMARY KEY, sheet_id int NOT NULL REFERENCES sheets(id), note text NOT NULL,
          status text NOT NULL, locked_at timestamptz NULL);
        INSERT INTO entries VALUES (1, 1, 'open', 'draft', NULL), (2, 1, 'locked', 'draft', now()), (3, 1, 'billed', 'billed', NULL);
        CREATE TABLE notes (id int PRIMARY KEY, body text NOT NULL, pinned boolean NOT NULL, deleted_at timestamptz NULL);
        INSERT INTO notes VALUES (1, 'pinned', true, NULL), (2, 'loose', false, NULL);
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text, roles text[]) LANGUAGE sql STABLE AS $fn$
          SELECT p.account_id, ARRAY[p.role] FROM people p WHERE p.subject = p_subject AND p.email = p_email
        $fn$;
        """;

    private static readonly string[] SqlDdl =
    {
        """
        CREATE TABLE dbo.people (subject NVARCHAR(50) PRIMARY KEY, email NVARCHAR(200) NOT NULL, account_id NVARCHAR(20) NOT NULL,
          role NVARCHAR(20) NOT NULL);
        INSERT INTO dbo.people VALUES ('ann', 'ann@example.com', 'acct-a', 'admin');
        CREATE TABLE dbo.item_types (id INT PRIMARY KEY, account_id NVARCHAR(20) NOT NULL, name NVARCHAR(50) NOT NULL, is_protected BIT NULL);
        INSERT INTO dbo.item_types VALUES (1, 'acct-a', 'one', 1), (2, 'acct-a', 'two', 0), (3, 'acct-b', 'three', 1), (4, 'acct-a', 'four', NULL);
        CREATE TABLE dbo.sheets (id INT PRIMARY KEY, name NVARCHAR(50) NOT NULL);
        INSERT INTO dbo.sheets VALUES (1, 'sheet');
        CREATE TABLE dbo.entries (id INT PRIMARY KEY, sheet_id INT NOT NULL REFERENCES dbo.sheets(id), note NVARCHAR(50) NOT NULL,
          status NVARCHAR(20) NOT NULL, locked_at DATETIME2 NULL);
        INSERT INTO dbo.entries VALUES (1, 1, 'open', 'draft', NULL), (2, 1, 'locked', 'draft', SYSUTCDATETIME()), (3, 1, 'billed', 'billed', NULL);
        CREATE TABLE dbo.notes (id INT PRIMARY KEY, body NVARCHAR(50) NOT NULL, pinned BIT NOT NULL, deleted_at DATETIME2 NULL);
        INSERT INTO dbo.notes VALUES (1, 'pinned', 1, NULL), (2, 'loose', 0, NULL);
        """,
        """
        CREATE FUNCTION dbo.sign_in_context(@subject NVARCHAR(200), @email NVARCHAR(200)) RETURNS TABLE AS RETURN
          SELECT p.account_id AS tenant_id, p.role AS roles FROM dbo.people p WHERE p.subject = @subject AND p.email = @email
        """,
    };

    private static async Task<Host> StartAsync(string engine)
    {
        if (engine == "postgres")
        {
            Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
            return await Host.StartPostgresAsync(PgDdl, Metadata("public"));
        }
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        return await Host.StartSqlServerAsync(SqlDdl, Metadata("dbo"));
    }

    private static async Task RefusedAsync(Host host, string mutation, string code)
    {
        var body = await RunAsync(host, mutation);
        body.TryGetProperty("errors", out var errors).Should().BeTrue($"'{mutation}' must be refused: {body.GetRawText()}");
        errors[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be(code, body.GetRawText());
        errors[0].GetProperty("message").GetString().Should().Be(Refused);
    }

    private static async Task<JsonElement> RunAsync(Host host, string query)
    {
        var (_, body) = await host.QueryAsync(query, Ann);
        return body.RootElement.Clone();
    }

    private static async Task<string> TextAsync(Host host, string sql) => (await host.ScalarAsync(sql))?.ToString() ?? "NULL";

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task SingleRow_AStoredRowThatFailsTheCondition_IsRefusedWithTheDeclaredCode(string engine)
    {
        await using var host = await StartAsync(engine);

        await RefusedAsync(host, "mutation { item_types(update: { id: 1, name: \"x\" }) }", "protected_item_type");
        // The refused column is judged as stored: the caller cannot open the row in the same write.
        await RefusedAsync(host, "mutation { item_types(update: { id: 1, is_protected: false }) }", "protected_item_type");
        await RefusedAsync(host, "mutation { item_types(upsert: { id: 1, account_id: \"acct-a\", name: \"x\", is_protected: false }) }", "protected_item_type");
        await RefusedAsync(host, "mutation { item_types(delete: { id: 1 }) }", "protected_item_type");
        // NULL = false is not true.
        await RefusedAsync(host, "mutation { item_types(update: { id: 4, name: \"x\" }) }", "protected_item_type");
        (await TextAsync(host, "SELECT name FROM item_types WHERE id = 1")).Should().Be("one");
        (await TextAsync(host, "SELECT name FROM item_types WHERE id = 4")).Should().Be("four");

        // Either term refuses.
        await RefusedAsync(host, "mutation { entries(update: { id: 2, note: \"x\" }) }", "entry_locked");
        await RefusedAsync(host, "mutation { entries(delete: { id: 3 }) }", "entry_locked");
        (await TextAsync(host, "SELECT COUNT(*) FROM entries WHERE note = 'x'")).Should().Be("0");
        (await TextAsync(host, "SELECT COUNT(*) FROM entries")).Should().Be("3");
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task SingleRow_AStoredRowThatMeetsTheCondition_IsWritten_AndMayBeClosedByTheWrite(string engine)
    {
        await using var host = await StartAsync(engine);

        await host.OkAsync("mutation { entries(update: { id: 1, note: \"edited\" }) }", Ann);
        // The row the write leaves is not judged, so the write that closes it lands...
        await host.OkAsync("mutation { item_types(update: { id: 2, is_protected: true }) }", Ann);
        // ...and the next one is refused.
        await RefusedAsync(host, "mutation { item_types(update: { id: 2, name: \"x\" }) }", "protected_item_type");
        await host.OkAsync("mutation { item_types(insert: { id: 9, account_id: \"acct-a\", name: \"new\", is_protected: true }) }", Ann);
        (await TextAsync(host, "SELECT note FROM entries WHERE id = 1")).Should().Be("edited");
        await host.OkAsync("mutation { entries(delete: { id: 1 }) }", Ann);
        (await TextAsync(host, "SELECT COUNT(*) FROM entries")).Should().Be("2");
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ARowTheCallerCannotReach_AnswersAsAMissingKey(string engine)
    {
        await using var host = await StartAsync(engine);

        foreach (var write in new[]
                 {
                     "mutation { item_types(update: { id: $, name: \"x\" }) }",
                     "mutation { item_types(delete: { id: $ }) }",
                     "mutation { item_types_batch(actions: [{ update: { id: $, name: \"x\" } }]) }",
                 })
        {
            var foreign = await RunAsync(host, write.Replace("$", "3"));
            var missing = await RunAsync(host, write.Replace("$", "999"));
            foreign.GetRawText().Should().NotContain("protected_item_type").And.NotContain(Refused);
            foreign.GetRawText().Replace("3", "#").Should().Be(missing.GetRawText().Replace("999", "#"));
        }
        (await TextAsync(host, "SELECT name FROM item_types WHERE id = 3")).Should().Be("three");
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task Actions_LimitTheRule_AndASoftDeleteIsADelete(string engine)
    {
        await using var host = await StartAsync(engine);

        await host.OkAsync("mutation { notes(update: { id: 1, body: \"edited\" }) }", Ann);
        await RefusedAsync(host, "mutation { notes(delete: { id: 1 }) }", "note_pinned");
        await host.OkAsync("mutation { notes(delete: { id: 2 }) }", Ann);
        (await TextAsync(host, "SELECT COUNT(*) FROM notes WHERE deleted_at IS NOT NULL")).Should().Be("1");
        (await TextAsync(host, "SELECT body FROM notes WHERE id = 1 AND deleted_at IS NULL")).Should().Be("edited");
    }

    /// <summary>
    /// A delete by other columns names no one row to judge. Narrowed to the open rows it would
    /// leave the closed ones behind and report success, so it is refused whole.
    /// </summary>
    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ADeleteWithoutTheFullKey_IsRefused(string engine)
    {
        await using var host = await StartAsync(engine);

        // The GraphQL delete input requires the key, so only server code can leave it out.
        using var scope = host.Services.CreateScope();
        var delete = () => scope.ServiceProvider.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "entries",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["sheet_id"] = 1 },
        });
        (await delete.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be("PARTIAL_PRIMARY_KEY");
        (await TextAsync(host, "SELECT COUNT(*) FROM entries")).Should().Be("3");
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task Batch_OneRefusedAction_RollsBackTheWholeBatch(string engine)
    {
        await using var host = await StartAsync(engine);

        await RefusedAsync(host,
            "mutation { item_types_batch(actions: [{ update: { id: 2, name: \"changed\" } }, { update: { id: 1, name: \"x\" } }]) }",
            "protected_item_type");
        await RefusedAsync(host,
            "mutation { item_types_batch(actions: [{ update: { id: 2, name: \"changed\" } }, { delete: { id: 1 } }]) }",
            "protected_item_type");
        (await TextAsync(host, "SELECT name FROM item_types WHERE id = 2 AND is_protected = " + (engine == "postgres" ? "false" : "0")))
            .Should().Be("two", "every batch rolled back");

        await host.OkAsync(
            "mutation { item_types_batch(actions: [{ update: { id: 2, name: \"changed\" } }, " +
            "{ insert: { id: 10, account_id: \"acct-a\", name: \"ten\", is_protected: true } }]) }", Ann);
        (await TextAsync(host, "SELECT name FROM item_types WHERE id = 2")).Should().Be("changed");
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task Save_ARefusedChild_RollsBackTheWholeSave(string engine)
    {
        await using var host = await StartAsync(engine);

        await RefusedAsync(host,
            "mutation { sheets(save: { id: 1, name: \"renamed\", entries: [{ id: 1, note: \"a\" }, { id: 2, note: \"b\" }] }) }",
            "entry_locked");
        await RefusedAsync(host,
            "mutation { sheets(save: { id: 1, name: \"renamed\", entries: [{ id: 1, note: \"a\" }, { id: 3, _op: delete }] }) }",
            "entry_locked");
        (await TextAsync(host, "SELECT name FROM sheets")).Should().Be("sheet", "the save rolled back");
        (await TextAsync(host, "SELECT note FROM entries WHERE id = 1")).Should().Be("open");
        (await TextAsync(host, "SELECT COUNT(*) FROM entries")).Should().Be("3");

        await host.OkAsync("mutation { sheets(save: { id: 1, name: \"renamed\", entries: [{ id: 1, note: \"a\" }] }) }", Ann);
        (await TextAsync(host, "SELECT note FROM entries WHERE id = 1")).Should().Be("a");
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task Can_AgreesWithTheWrite_AndReadsAreNotNarrowed(string engine)
    {
        await using var host = await StartAsync(engine);

        async Task<string> CanOf(string table)
        {
            var body = await RunAsync(host, $"{{ {table}(sort: [id_asc]) {{ data {{ id _can {{ update delete }} }} }} }}");
            body.TryGetProperty("errors", out _).Should().BeFalse(body.GetRawText());
            return string.Join(" ", body.GetProperty("data").GetProperty(table).GetProperty("data").EnumerateArray().Select(row =>
                $"{row.GetProperty("id").GetInt32()}:{(row.GetProperty("_can").GetProperty("update").GetBoolean() ? "u" : "-")}" +
                (row.GetProperty("_can").GetProperty("delete").GetBoolean() ? "d" : "-")));
        }

        (await CanOf("item_types")).Should().Be("1:-- 2:ud 4:--");
        (await CanOf("entries")).Should().Be("1:ud 2:-- 3:--");
        (await CanOf("notes")).Should().Be("1:u- 2:ud");
    }

    [SkippableFact]
    public async Task Postgres_ARowClosedByAConcurrentTransaction_IsJudgedAfterItCommits()
    {
        await using var host = await StartAsync("postgres");
        await using var other = new NpgsqlConnection(host.ConnectionString);
        await other.OpenAsync();
        await using var tx = await other.BeginTransactionAsync();
        await using (var close = new NpgsqlCommand("UPDATE item_types SET is_protected = true WHERE id = 2", other, tx))
            await close.ExecuteNonQueryAsync();

        var write = RunAsync(host, "mutation { item_types(update: { id: 2, name: \"x\" }) }");
        // The write waits for the row, so it cannot have judged the value from before the close.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await TextAsync(host, "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == "0")
        {
            write.IsCompleted.Should().BeFalse("the write must wait for the other transaction");
            await Task.Delay(20, deadline.Token);
        }
        await tx.CommitAsync();

        var body = await write.WaitAsync(TimeSpan.FromSeconds(30));
        body.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()
            .Should().Be("protected_item_type", body.GetRawText());
        (await TextAsync(host, "SELECT name FROM item_types WHERE id = 2")).Should().Be("two");
    }
}
