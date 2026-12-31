using System.Text.Json;
using BifrostQL.Core.Modules;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Npgsql;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>fk-requires</c> end to end on PostgreSQL and SQL Server, behind the production registrar: a
/// write may only reference a parent row that is live and meets the condition, on the single-row,
/// <c>_batch</c> and <c>save</c> doors. ann is an admin of acct-a.
/// <para><c>tasks</c> (tenant-scoped, soft-deletes): #1 live, #2 archived, #3 soft-deleted, #4
/// another tenant's archived task. <c>rates</c> has no tenant: #1 open, #2 closed.
/// <c>project_tasks</c> #1 references task 1, #2 references the archived task 2.
/// <c>shifts</c> references a composite key.</para>
/// </summary>
public sealed class FkRequiresIntegrationTests
{
    private const string Refused = "A referenced row can no longer be used.";
    private static readonly Caller Ann = new("ann", "ann@example.com");

    private static string[] Metadata(string schema) => new[]
    {
        $":root {{ user-context-function: {schema}.sign_in_context; policy-admin-role: admin }}",
        $"{schema}.projects {{ tenant-filter: account_id }}",
        $"{schema}.tasks {{ tenant-filter: account_id; soft-delete: deleted_at }}",
        $"{schema}.project_tasks {{ tenant-filter: account_id }}",
        $"{schema}.project_tasks.task_id {{ fk-requires: archived = false; fk-requires-code: task_not_live }}",
        $"{schema}.assignments {{ soft-delete: deleted_at }}",
        $"{schema}.assignments.rate_id {{ fk-requires: state <> 'closed'; fk-requires-code: rate_closed }}",
        $"{schema}.shifts.slot {{ fk-requires: open = true; fk-requires-code: slot_closed }}",
        $"{schema}.project_tasks.rate_id {{ fk-requires: state <> 'closed' and retired_at is null; fk-requires-code: rate_closed }}",
    };

    private const string PgDdl =
        """
        CREATE TABLE people (subject text PRIMARY KEY, email text NOT NULL, account_id text NOT NULL, role text NOT NULL);
        INSERT INTO people VALUES ('ann', 'ann@example.com', 'acct-a', 'admin');
        CREATE TABLE projects (id int PRIMARY KEY, account_id text NOT NULL, name text NOT NULL);
        INSERT INTO projects VALUES (1, 'acct-a', 'project');
        CREATE TABLE tasks (id int PRIMARY KEY, account_id text NOT NULL, archived boolean NOT NULL, deleted_at timestamptz NULL);
        INSERT INTO tasks VALUES (1, 'acct-a', false, NULL), (2, 'acct-a', true, NULL), (3, 'acct-a', false, now()), (4, 'acct-b', true, NULL);
        CREATE TABLE rates (id int PRIMARY KEY, state text NOT NULL, retired_at timestamptz NULL);
        INSERT INTO rates VALUES (1, 'open', NULL), (2, 'closed', NULL);
        CREATE TABLE project_tasks (id int PRIMARY KEY, account_id text NOT NULL, project_id int NOT NULL REFERENCES projects(id),
          task_id int NULL REFERENCES tasks(id), rate_id int NULL REFERENCES rates(id), note text NULL);
        INSERT INTO project_tasks VALUES (1, 'acct-a', 1, 1, 1, 'one'), (2, 'acct-a', 1, 2, 2, 'two');
        CREATE TABLE assignments (rate_id int NOT NULL REFERENCES rates(id), person text NOT NULL, note text NULL, deleted_at timestamptz NULL,
          PRIMARY KEY (rate_id, person));
        INSERT INTO assignments VALUES (2, 'ann', 'kept', NULL);
        CREATE TABLE slots (day int NOT NULL, slot int NOT NULL, open boolean NOT NULL, PRIMARY KEY (day, slot));
        INSERT INTO slots VALUES (1, 1, true), (1, 2, false), (2, 2, true);
        CREATE TABLE shifts (id int PRIMARY KEY, day int NOT NULL, slot int NOT NULL,
          FOREIGN KEY (day, slot) REFERENCES slots(day, slot));
        INSERT INTO shifts VALUES (1, 1, 1);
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
        CREATE TABLE dbo.projects (id INT PRIMARY KEY, account_id NVARCHAR(20) NOT NULL, name NVARCHAR(50) NOT NULL);
        INSERT INTO dbo.projects VALUES (1, 'acct-a', 'project');
        CREATE TABLE dbo.tasks (id INT PRIMARY KEY, account_id NVARCHAR(20) NOT NULL, archived BIT NOT NULL, deleted_at DATETIME2 NULL);
        INSERT INTO dbo.tasks VALUES (1, 'acct-a', 0, NULL), (2, 'acct-a', 1, NULL), (3, 'acct-a', 0, SYSUTCDATETIME()), (4, 'acct-b', 1, NULL);
        CREATE TABLE dbo.rates (id INT PRIMARY KEY, state NVARCHAR(20) NOT NULL, retired_at DATETIME2 NULL);
        INSERT INTO dbo.rates VALUES (1, 'open', NULL), (2, 'closed', NULL);
        CREATE TABLE dbo.project_tasks (id INT PRIMARY KEY, account_id NVARCHAR(20) NOT NULL, project_id INT NOT NULL REFERENCES dbo.projects(id),
          task_id INT NULL REFERENCES dbo.tasks(id), rate_id INT NULL REFERENCES dbo.rates(id), note NVARCHAR(50) NULL);
        INSERT INTO dbo.project_tasks VALUES (1, 'acct-a', 1, 1, 1, 'one'), (2, 'acct-a', 1, 2, 2, 'two');
        CREATE TABLE dbo.assignments (rate_id INT NOT NULL REFERENCES dbo.rates(id), person NVARCHAR(50) NOT NULL, note NVARCHAR(50) NULL,
          deleted_at DATETIME2 NULL, PRIMARY KEY (rate_id, person));
        INSERT INTO dbo.assignments VALUES (2, 'ann', 'kept', NULL);
        CREATE TABLE dbo.slots (day INT NOT NULL, slot INT NOT NULL, [open] BIT NOT NULL, PRIMARY KEY (day, slot));
        INSERT INTO dbo.slots VALUES (1, 1, 1), (1, 2, 0), (2, 2, 1);
        CREATE TABLE dbo.shifts (id INT PRIMARY KEY, day INT NOT NULL, slot INT NOT NULL,
          FOREIGN KEY (day, slot) REFERENCES dbo.slots(day, slot));
        INSERT INTO dbo.shifts VALUES (1, 1, 1);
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
            Assert.SkipWhen(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
            return await Host.StartPostgresAsync(PgDdl, Metadata("public"));
        }
        Assert.SkipWhen(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        return await Host.StartSqlServerAsync(SqlDdl, Metadata("dbo"));
    }

    private static async Task<JsonElement> RunAsync(Host host, string query)
    {
        var (_, body) = await host.QueryAsync(query, Ann);
        return body.RootElement.Clone();
    }

    private static async Task RefusedAsync(Host host, string mutation, string code, string message = Refused)
    {
        var body = await RunAsync(host, mutation);
        body.TryGetProperty("errors", out var errors).Should().BeTrue($"'{mutation}' must be refused: {body.GetRawText()}");
        errors[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be(code, body.GetRawText());
        errors[0].GetProperty("message").GetString().Should().Be(message);
    }

    private static async Task<string> TextAsync(Host host, string sql) => (await host.ScalarAsync(sql))?.ToString() ?? "NULL";

    private static string Row(int id, string reference) => $"{{ id: {id}, account_id: \"acct-a\", project_id: 1, {reference} }}";

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task Insert_AndAnUpdateNamingTheKey_NeedALiveMatchingParent(string engine)
    {
        await using var host = await StartAsync(engine);

        await RefusedAsync(host, $"mutation {{ project_tasks(insert: {Row(9, "task_id: 2")}) }}", "task_not_live");
        await RefusedAsync(host, $"mutation {{ project_tasks(insert: {Row(9, "task_id: 3")}) }}", "task_not_live");
        await RefusedAsync(host, $"mutation {{ project_tasks(upsert: {Row(1, "task_id: 2")}) }}", "task_not_live");
        await RefusedAsync(host, "mutation { project_tasks(update: { id: 1, task_id: 2 }) }", "task_not_live");
        // Naming the key counts even when the value is the stored one.
        await RefusedAsync(host, "mutation { project_tasks(update: { id: 2, task_id: 2 }) }", "task_not_live");
        await RefusedAsync(host, $"mutation {{ project_tasks(insert: {Row(9, "rate_id: 2")}) }}", "rate_closed");
        await RefusedAsync(host, "mutation { project_tasks(update: { id: 1, rate_id: 2 }) }", "rate_closed");
        // A parent table with no tenant: a missing parent fails the condition too.
        await RefusedAsync(host, "mutation { project_tasks(update: { id: 1, rate_id: 99 }) }", "rate_closed");
        (await TextAsync(host, "SELECT COUNT(*) FROM project_tasks")).Should().Be("2");
        (await TextAsync(host, "SELECT COUNT(*) FROM project_tasks WHERE id = 1 AND task_id = 1 AND rate_id = 1")).Should().Be("1");

        await host.OkAsync($"mutation {{ project_tasks(insert: {Row(9, "task_id: 1, rate_id: 1")}) }}", Ann);
        await host.OkAsync($"mutation {{ project_tasks(insert: {Row(10, "note: \"references nothing\"")}) }}", Ann);
        await host.OkAsync("mutation { project_tasks(update: { id: 2, task_id: 1, rate_id: null }) }", Ann);
        (await TextAsync(host, "SELECT COUNT(*) FROM project_tasks WHERE id = 2 AND task_id = 1 AND rate_id IS NULL")).Should().Be("1");
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task AnUpdateThatDoesNotNameTheKey_MayKeepAParentThatHasClosed(string engine)
    {
        await using var host = await StartAsync(engine);

        await host.OkAsync("mutation { project_tasks(update: { id: 2, note: \"edited\" }) }", Ann);
        await host.OkAsync("mutation { project_tasks_batch(actions: [{ update: { id: 2, note: \"batched\" } }]) }", Ann);
        (await TextAsync(host, "SELECT note FROM project_tasks WHERE id = 2")).Should().Be("batched");
        await host.OkAsync("mutation { project_tasks(delete: { id: 2 }) }", Ann);
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task AnotherTenantsParent_AndAMissingOne_AnswerTheTenantCheckUnchanged(string engine)
    {
        await using var host = await StartAsync(engine);

        // #4 is archived as well, so an answer of task_not_live would reveal that it exists.
        foreach (var write in new[]
                 {
                     $"mutation {{ project_tasks(insert: {Row(9, "task_id: $")}) }}",
                     "mutation { project_tasks(update: { id: 1, task_id: $ }) }",
                     "mutation { project_tasks_batch(actions: [{ update: { id: 1, task_id: $ } }]) }",
                 })
        {
            await RefusedAsync(host, write.Replace("$", "4"), "ACCESS_DENIED", TenantForeignKeyMutationTransformer.RefusalMessage);
            (await RunAsync(host, write.Replace("$", "4"))).GetRawText()
                .Should().Be((await RunAsync(host, write.Replace("$", "999"))).GetRawText());
        }
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task BatchAndSave_RollBackWhole(string engine)
    {
        await using var host = await StartAsync(engine);

        await RefusedAsync(host,
            $"mutation {{ project_tasks_batch(actions: [{{ insert: {Row(9, "task_id: 1")} }}, {{ insert: {Row(10, "task_id: 2")} }}]) }}",
            "task_not_live");
        await RefusedAsync(host,
            "mutation { project_tasks_batch(actions: [{ update: { id: 1, note: \"x\" } }, { update: { id: 1, rate_id: 2 } }]) }",
            "rate_closed");
        await RefusedAsync(host,
            "mutation { projects(save: { id: 1, name: \"renamed\", project_tasks: [{ _op: insert, id: 9, account_id: \"acct-a\", task_id: 2 }] }) }",
            "task_not_live");
        // Without _op a row that brings its key is an update, and the project has no row 9.
        await RefusedAsync(host,
            "mutation { projects(save: { id: 1, name: \"renamed\", project_tasks: [{ id: 9, account_id: \"acct-a\", task_id: 2 }] }) }",
            "NOT_FOUND",
            "This save names a row that was not found under the record it is nested in, so nothing was saved. Reload the record and try again.");
        await RefusedAsync(host,
            "mutation { projects(save: { id: 1, name: \"renamed\", project_tasks: [{ id: 1, task_id: 3 }] }) }",
            "task_not_live");
        (await TextAsync(host, "SELECT name FROM projects")).Should().Be("project", "the save rolled back");
        (await TextAsync(host, "SELECT note FROM project_tasks WHERE id = 1")).Should().Be("one");
        (await TextAsync(host, "SELECT COUNT(*) FROM project_tasks")).Should().Be("2");

        // A save that leaves the closed reference alone still edits the row.
        await host.OkAsync(
            "mutation { projects(save: { id: 1, name: \"renamed\", project_tasks: [{ id: 2, note: \"kept\" }] }) }", Ann);
        (await TextAsync(host, "SELECT note FROM project_tasks WHERE id = 2")).Should().Be("kept");
    }

    /// <summary>
    /// A trigger on the first action closes the parent the second one names. The batch reaches the
    /// set-based threshold, and still judges the update after the insert was written.
    /// </summary>
    [Fact]
    public async Task Postgres_ALargeBatch_JudgesAnUpdateAfterTheRowsBeforeIt()
    {
        Assert.SkipWhen(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        const string closing =
            """
            CREATE FUNCTION public.close_task() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
              UPDATE tasks SET archived = true WHERE id = NEW.task_id;
              RETURN NULL;
            END $fn$;
            CREATE TRIGGER project_tasks_last AFTER INSERT ON project_tasks
              FOR EACH ROW WHEN (NEW.note = 'last') EXECUTE FUNCTION public.close_task();
            """;
        await using var host = await Host.StartPostgresAsync(PgDdl + closing,
            Metadata("public").Append("public.project_tasks { bulk-batch-threshold: 1 }").ToArray());

        await RefusedAsync(host,
            $"mutation {{ project_tasks_batch(actions: [{{ insert: {Row(20, "task_id: 1, note: \"last\"")} }}, {{ update: {{ id: 2, task_id: 1 }} }}]) }}",
            "task_not_live");

        (await TextAsync(host, "SELECT count(*) FROM project_tasks WHERE id = 20")).Should().Be("0", "the batch rolled back whole");
        (await TextAsync(host, "SELECT task_id FROM project_tasks WHERE id = 2")).Should().Be("2");
    }

    /// <summary>
    /// The foreign key is part of the table's own primary key, so every update names it to find
    /// the row. The row references a closed rate, and stays editable and deletable.
    /// </summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task AForeignKeyInTheRowsOwnKey_IsNoNewReference_OnAnUpdateOrASoftDelete(string engine)
    {
        await using var host = await StartAsync(engine);

        await RefusedAsync(host, "mutation { assignments(insert: { rate_id: 2, person: \"bob\" }) }", "rate_closed");
        await host.OkAsync("mutation { assignments(update: { rate_id: 2, person: \"ann\", note: \"edited\" }) }", Ann);
        (await TextAsync(host, "SELECT note FROM assignments")).Should().Be("edited");
        await host.OkAsync("mutation { assignments(delete: { rate_id: 2, person: \"ann\" }) }", Ann);
        (await TextAsync(host, "SELECT COUNT(*) FROM assignments WHERE deleted_at IS NOT NULL")).Should().Be("1");
    }

    /// <summary>
    /// An update of one column of a composite key is judged on the reference it leaves, merged with
    /// the stored columns.
    /// </summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task APartialCompositeKey_IsJudgedMerged(string engine)
    {
        await using var host = await StartAsync(engine);

        await RefusedAsync(host, "mutation { shifts(update: { id: 1, slot: 2 }) }", "slot_closed");
        (await TextAsync(host, "SELECT slot FROM shifts WHERE id = 1")).Should().Be("1");

        await host.OkAsync("mutation { shifts(update: { id: 1, day: 2, slot: 2 }) }", Ann);
    }

    [Fact]
    public async Task Postgres_AConcurrentArchive_IsSerializedWithTheWrite()
    {
        await using var host = await StartAsync("postgres");
        await using var other = new NpgsqlConnection(host.ConnectionString);
        await other.OpenAsync();
        await using var tx = await other.BeginTransactionAsync();
        await using (var archive = new NpgsqlCommand("UPDATE tasks SET archived = true WHERE id = 1", other, tx))
            await archive.ExecuteNonQueryAsync();

        var write = RunAsync(host, $"mutation {{ project_tasks(insert: {Row(9, "task_id: 1")}) }}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await TextAsync(host, "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == "0")
        {
            write.IsCompleted.Should().BeFalse("the write must wait for the archive, not judge the row from before it");
            await Task.Delay(20, deadline.Token);
        }
        await tx.CommitAsync();

        var body = await write.WaitAsync(TimeSpan.FromSeconds(30));
        body.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()
            .Should().Be("task_not_live", body.GetRawText());
        (await TextAsync(host, "SELECT COUNT(*) FROM project_tasks")).Should().Be("2");
    }
}
