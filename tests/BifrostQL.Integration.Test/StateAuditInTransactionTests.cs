using System.Text.Json;
using BifrostQL.Core.Modules.StateAudit;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>state-audit: in-transaction</c>: a transition and its audit row commit together or not at
/// all, on every write path, over real PostgreSQL through the production registrar. A trigger on
/// the audit table refuses the row whose <c>entity_id</c> names key 13, which is the failure a
/// post-commit audit writer swallows.
/// </summary>
public sealed class StateAuditInTransactionTests
{
    private const string Internal = "internal-only-4f2b";

    private const string NotRecorded = "This change could not be recorded in its audit log, so it was not made.";

    private const string Ddl =
        $$"""
        CREATE TABLE folders (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL);
        CREATE TABLE tickets (
            id INT PRIMARY KEY,
            folder_id INT NULL REFERENCES folders(id),
            title VARCHAR(50) NOT NULL DEFAULT 't',
            status VARCHAR(20) NOT NULL);
        CREATE TABLE audit_log (
            audit_id SERIAL PRIMARY KEY,
            action VARCHAR(200) NOT NULL,
            entity_type VARCHAR(100) NOT NULL,
            entity_id VARCHAR(100) NOT NULL,
            actor_user_id INT NULL,
            tenant_id INT NULL,
            summary VARCHAR(200) NULL,
            created_at TIMESTAMP NOT NULL);
        CREATE TABLE ticket_moves (
            move_id SERIAL PRIMARY KEY,
            what VARCHAR(200) NOT NULL,
            row_key VARCHAR(100) NOT NULL,
            who VARCHAR(50) NOT NULL,
            old_state VARCHAR(20) NOT NULL,
            new_state VARCHAR(20) NOT NULL,
            why VARCHAR(20) NULL,
            moved_at TIMESTAMP NOT NULL DEFAULT now());
        CREATE FUNCTION refuse_13() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION '{{Internal}}'; END $$;
        CREATE TRIGGER audit_refuse BEFORE INSERT ON audit_log FOR EACH ROW
            WHEN (NEW.entity_id LIKE '%13%') EXECUTE FUNCTION refuse_13();
        INSERT INTO folders VALUES (1, 'A');
        INSERT INTO tickets VALUES (1, 1, 't', 'open'), (2, 1, 't', 'open'), (3, 1, 't', 'closed'), (13, 1, 't', 'open');
        """;

    private const string Machine =
        "state-column: status; initial-state: open; states: open,closed; transitions: open->closed@ticket.closed|closed->open";

    private const string Columns =
        "action=what, entity-id=row_key, actor=who, from=old_state, to=new_state, reason=why";

    private static Task<PostgresGraphQlHost> StartAsync(
        string purpose, string tableKeys, string? root = null, string extraDdl = "", string[]? more = null,
        Action<NpgsqlConnectionStringBuilder>? connection = null)
    {
        Assert.SkipWhen(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        var table = $"public.tickets {{ {Machine}; {tableKeys} }}";
        var rules = new List<string>(more ?? []) { table };
        if (root is not null) rules.Insert(0, root);
        return PostgresGraphQlHost.StartAsync(purpose, Ddl + extraDdl, rules, serverConnection: connection);
    }

    private static async Task AssertState(PostgresGraphQlHost host, int id, string state)
        => (await host.RowsAsync($"SELECT status FROM tickets WHERE id = {id}"))[0]["status"].Should().Be(state);

    [Fact]
    public async Task AuditRowThatFails_RollsTheTransitionBack_OnEveryWritePath()
    {
        await using var host = await StartAsync("state_audit_fail", "state-audit: in-transaction");

        foreach (var write in new[]
        {
            """mutation { tickets(update: { id: 13, status: "closed" }) }""",
            """mutation { tickets(upsert: { id: 13, folder_id: 1, title: "x", status: "closed" }) }""",
            """mutation { tickets_batch(actions: [{ update: { id: 1, status: "closed" } }, { update: { id: 13, status: "closed" } }]) }""",
            """mutation { folders(save: { id: 1, name: "B", tickets: [{ id: 1, status: "closed" }, { id: 13, status: "closed" }] }) }""",
            """mutation { tickets(sync: { id: 13, folder_id: 1, title: "t", status: "closed" }) }""",
        })
        {
            using var reply = await host.PostAsync(write, "7");

            PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString().Should().Contain(NotRecorded, write);
            reply.RootElement.GetRawText().Should().NotContain(Internal, "the driver's text stays on the server");
            await AssertState(host, 13, "open");
            await AssertState(host, 1, "open");
            (await host.RowsAsync("SELECT name FROM folders"))[0]["name"].Should().Be("A");
            (await host.CountAsync("SELECT count(*) FROM audit_log")).Should().Be(0);
        }
    }

    [Fact]
    public async Task ATransition_WritesOneRowInTheDefaultShape()
    {
        await using var host = await StartAsync("state_audit_default", "state-audit: in-transaction");

        using var reply = await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }""", "7");

        PostgresGraphQlHost.AssertNoErrors(reply);
        var row = (await host.RowsAsync("SELECT * FROM audit_log")).Should().ContainSingle("the after-commit writer adds none").Subject;
        row["action"].Should().Be("public.tickets.open->closed");
        row["entity_type"].Should().Be("public.tickets");
        row["entity_id"].Should().Be("""{"id":1}""");
        row["actor_user_id"].Should().Be("7");
        row["tenant_id"].Should().BeNull();
        row["summary"].Should().Be("ticket.closed");
        row["created_at"].Should().NotBeNull();
    }

    /// <summary>The after-commit row, in a table no rule opens, in a hidden one and in one opened for reading.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("public.audit_log { visibility: hidden }")]
    [InlineData("public.audit_log { policy-actions: read }")]
    public async Task AnAfterCommitRow_IsWritten_WhetherOrNotTheTableIsServed(string? rule)
    {
        await using var host = await StartAsync("state_audit_after", "state-audit: after-commit", more: rule is null ? null : [rule]);

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }""", "7"));

        var row = (await host.RowsAsync("SELECT * FROM audit_log")).Should().ContainSingle().Subject;
        row["action"].Should().Be("public.tickets.open->closed");
        row["entity_id"].Should().Be("""{"id":1}""");
        row["actor_user_id"].Should().Be("7");
        row["created_at"].Should().NotBeNull();
        var read = (await host.PostAsync("{ audit_log { data { action } } }", "7")).RootElement.GetRawText();
        read.Contains("\"errors\"").Should().Be(rule?.Contains("read") != true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("visibility: hidden")]
    [InlineData("policy-actions: read")]
    public async Task SqlServer_AnAfterCommitRow_IsWritten_WhetherOrNotTheTableIsServed(string? rule)
    {
        Assert.SkipWhen(!SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        var logs = new CapturingLoggerProvider();
        await using var host = await SqlServerGraphQlHost.StartAsync(
            "state_audit_after", AfterCommitDdl("INT IDENTITY PRIMARY KEY", "DATETIME2"), AfterCommitRules("dbo", rule),
            services: collection => collection.AddSingleton<ILoggerProvider>(logs));

        await AssertAfterCommitRow(host.PostAsync, host.ScalarAsync, rule, logs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("visibility: hidden")]
    [InlineData("policy-actions: read")]
    public async Task MySql_AnAfterCommitRow_IsWritten_WhetherOrNotTheTableIsServed(string? rule)
    {
        Assert.SkipWhen(!MySqlGraphQlHost.IsConfigured, MySqlGraphQlHost.SkipReason);
        var logs = new CapturingLoggerProvider();
        await using var host = await MySqlGraphQlHost.StartAsync(
            "state_audit_after", AfterCommitDdl("INT AUTO_INCREMENT PRIMARY KEY", "DATETIME"), schema => AfterCommitRules(schema, rule),
            collection => collection.AddSingleton<ILoggerProvider>(logs));

        await AssertAfterCommitRow(host.PostAsync, host.ScalarAsync, rule, logs);
    }

    private static string[] AfterCommitDdl(string identity, string time) =>
    [
        "CREATE TABLE tickets (id INT PRIMARY KEY, status VARCHAR(20) NOT NULL)",
        "INSERT INTO tickets VALUES (1, 'open')",
        $"""
        CREATE TABLE audit_log (audit_id {identity}, action VARCHAR(200) NOT NULL, entity_type VARCHAR(100) NOT NULL,
            entity_id VARCHAR(100) NOT NULL, actor_user_id VARCHAR(50) NULL, tenant_id INT NULL, summary VARCHAR(200) NULL, created_at {time} NOT NULL)
        """,
    ];

    private static string[] AfterCommitRules(string schema, string? audit)
    {
        var tickets = $"{schema}.tickets {{ {Machine}; state-audit: after-commit }}";
        return audit is null ? [tickets] : [tickets, $"{schema}.audit_log {{ {audit} }}"];
    }

    private static async Task AssertAfterCommitRow(
        Func<string, Task<JsonDocument>> post, Func<string, Task<object?>> scalar, string? rule, CapturingLoggerProvider logs)
    {
        PostgresGraphQlHost.AssertNoErrors(await post("""mutation { tickets(update: { id: 1, status: "closed" }) }"""));

        logs.Lines.Where(line => line.Level >= LogLevel.Error).Should().BeEmpty("the after-commit writer only logs a row it loses");
        Convert.ToInt32(await scalar("SELECT COUNT(*) FROM audit_log")).Should().Be(1);
        (await scalar("SELECT action FROM audit_log")).Should().BeOfType<string>().Which.Should().EndWith(".tickets.open->closed");
        var read = (await post("{ audit_log { data { action } } }")).RootElement.GetRawText();
        read.Contains("\"errors\"").Should().Be(rule?.Contains("read") != true);
    }

    [Fact]
    public async Task OnlyARowThatChangedState_IsAudited()
    {
        await using var host = await StartAsync("state_audit_none", "state-audit: in-transaction");

        // No state in the write, the state it already has, a refused target, and a missing row.
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, title: "x" }) }""", "7"));
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "open" }) }""", "7"));
        PostgresGraphQlHost.FirstError(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "gone" }) }""", "7"));
        (await host.PostAsync("""mutation { tickets(update: { id: 99, status: "closed" }) }""", "7")).Dispose();
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(insert: { id: 20, status: "open" }) }""", "7"));

        (await host.CountAsync("SELECT count(*) FROM audit_log")).Should().Be(0);
        (await host.CountAsync("SELECT count(*) FROM ticket_moves")).Should().Be(0);
    }

    [Fact]
    public async Task ABatchAndASave_WriteOneRowPerTransition()
    {
        await using var host = await StartAsync("state_audit_many", $"state-audit-table: public.ticket_moves; state-audit-columns: `{Columns}`",
            ":root { state-audit: in-transaction }");

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(
            """
            mutation { tickets_batch(_transitionReason: "month end", actions: [
                { update: { id: 1, status: "closed" } }, { update: { id: 2, title: "only a title" } }, { update: { id: 3, status: "open" } }]) }
            """, "7"));
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(
            """mutation { tickets(save: { id: 2, status: "closed" }, _transitionReason: "saved") }""", "ann"));

        (await host.RowsAsync("SELECT what, row_key, who, old_state, new_state, why FROM ticket_moves ORDER BY move_id"))
            .Select(r => string.Join("|", r.Values)).Should().Equal(
                """public.tickets.open->closed|{"id":1}|7|open|closed|month end""",
                """public.tickets.closed->open|{"id":3}|7|closed|open|month end""",
                """public.tickets.open->closed|{"id":2}|ann|open|closed|saved""");
        (await host.CountAsync("SELECT count(*) FROM audit_log")).Should().Be(0, "the declared table replaces the default one");
    }

    [Fact]
    public async Task TheReason_IsBounded_AndNeverEchoed()
    {
        await using var host = await StartAsync("state_audit_reason",
            $"state-audit: in-transaction; state-audit-table: ticket_moves; state-audit-columns: `{Columns}`");
        string Close(string reason) => $$"""mutation { tickets(update: { id: 1, status: "closed" }, _transitionReason: {{JsonSerializer.Serialize(reason)}}) }""";

        using var tooLong = await host.PostAsync(Close(Internal + " and more"), "7");
        var error = PostgresGraphQlHost.FirstError(tooLong);
        error.GetProperty("message").GetString().Should().Contain("The reason is too long. It can hold at most 20 characters.");
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        tooLong.RootElement.GetRawText().Should().NotContain(Internal);
        await AssertState(host, 1, "open");

        using var other = await host.PostAsync(
            $$"""mutation { tickets(update: { id: 1, status: "gone" }, _transitionReason: "{{Internal}}") }""", "7");
        PostgresGraphQlHost.FirstError(other);
        other.RootElement.GetRawText().Should().NotContain(Internal);

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(Close("'); DROP TABLE x;--"), "7"));
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "open" }) }""", "7"));
        (await host.RowsAsync("SELECT why FROM ticket_moves ORDER BY move_id")).Select(r => r["why"])
            .Should().Equal("'); DROP TABLE x;--", null);
    }

    [Fact]
    public async Task ARequiredReason_RefusesATransitionWithoutOne()
    {
        await using var host = await StartAsync("state_audit_required",
            $"state-audit: in-transaction; state-audit-table: ticket_moves; state-audit-columns: `{Columns}`",
            extraDdl: "ALTER TABLE ticket_moves ALTER COLUMN why SET NOT NULL;");

        foreach (var argument in new[] { "", ", _transitionReason: \"  \"" })
        {
            using var reply = await host.PostAsync($$"""mutation { tickets(update: { id: 1, status: "closed" }{{argument}}) }""", "7");
            var error = PostgresGraphQlHost.FirstError(reply);
            error.GetProperty("message").GetString().Should().Contain("This change needs a reason. Send it in _transitionReason.");
            error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        }
        await AssertState(host, 1, "open");
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, title: "x" }) }""", "7"));
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(
            """mutation { tickets(update: { id: 1, status: "closed" }, _transitionReason: "done") }""", "7"));
    }

    [Fact]
    public async Task ASyncAndAServerWrite_AreAudited_WithTheirReason()
    {
        await using var host = await StartAsync("state_audit_doors",
            $"state-audit: in-transaction; state-audit-table: ticket_moves; state-audit-columns: `{Columns}`",
            more: ["public.ticket_moves { visibility: hidden }"]);

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(
            """mutation { tickets(sync: { id: 1, folder_id: 1, title: "t", status: "closed" }, _transitionReason: "synced") }""", "7"));
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
            {
                Table = "public.tickets",
                Action = MutationIntentAction.Update,
                PrimaryKey = [2],
                Data = new Dictionary<string, object?> { ["status"] = "closed" },
                UserContext = new Dictionary<string, object?> { ["user_id"] = "nightly", [TransitionReason.UserContextKey] = "expired" },
            });

        (await host.RowsAsync("SELECT row_key, who, why FROM ticket_moves ORDER BY move_id")).Select(r => string.Join("|", r.Values))
            .Should().Equal("""{"id":1}|7|synced""", """{"id":2}|nightly|expired""");
    }

    [Fact]
    public async Task AnAuditRowATriggerDrops_RollsTheTransitionBack()
    {
        await using var host = await StartAsync("state_audit_dropped", "state-audit: in-transaction", extraDdl:
            """
            CREATE FUNCTION drop_row() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$;
            CREATE TRIGGER audit_drop BEFORE INSERT ON audit_log FOR EACH ROW EXECUTE FUNCTION drop_row();
            """);

        using var reply = await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }""", "7");

        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString().Should().Contain(NotRecorded);
        await AssertState(host, 1, "open");
    }

    [Fact]
    public async Task AnUnfilledField_KeepsTheColumnsDefault()
    {
        await using var host = await StartAsync("state_audit_unfilled",
            $"state-audit: in-transaction; state-audit-table: ticket_moves; state-audit-columns: `{Columns}`",
            extraDdl: "ALTER TABLE ticket_moves ALTER COLUMN why SET DEFAULT 'none given', ALTER COLUMN why SET NOT NULL;");

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }""", "7"));

        (await host.RowsAsync("SELECT why FROM ticket_moves")).Should().ContainSingle().Which["why"].Should().Be("none given");
    }

    [Fact]
    public async Task TheTime_IsTheSameInstant_WhateverTheSessionsZone()
    {
        await using var host = await StartAsync("state_audit_zone",
            "state-audit: in-transaction; state-audit-table: ticket_moves; "
            + $"state-audit-columns: `{Columns}, at=moved_at`",
            connection: c => c.Timezone = "Asia/Tokyo");

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }""", "7"));

        (await host.CountAsync("SELECT count(*) FROM ticket_moves WHERE abs(extract(epoch FROM moved_at - (now() AT TIME ZONE 'UTC'))) < 600"))
            .Should().Be(1);
    }

    [Fact]
    public async Task AnAuditTablesOwnRule_IsNotNamedToTheCaller_UnlessTheModelDeclaresIt()
    {
        const string rule =
            """
            ALTER TABLE audit_log ADD CONSTRAINT secret_audit_rule CHECK (entity_id <> '{"id":2}');
            CREATE FUNCTION refuse_1() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'month_closed: The month is closed.'; END $$;
            CREATE TRIGGER audit_refuse_1 BEFORE INSERT ON audit_log FOR EACH ROW WHEN (NEW.entity_id = '{"id":1}') EXECUTE FUNCTION refuse_1();
            """;
        await using var host = await StartAsync("state_audit_rule", "state-audit: in-transaction",
            ":root { db-refusal: `P0001 prefix month_closed:` }", rule);

        using var hidden = await host.PostAsync("""mutation { tickets(update: { id: 2, status: "closed" }) }""", "7");
        PostgresGraphQlHost.FirstError(hidden).GetProperty("message").GetString().Should().Contain(NotRecorded);
        hidden.RootElement.GetRawText().Should().NotContain("secret_audit_rule").And.NotContain("audit_log");

        using var declared = await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }""", "7");
        PostgresGraphQlHost.FirstError(declared).GetProperty("message").GetString().Should().Contain("The month is closed.");
        await AssertState(host, 1, "open");
    }

    [Fact]
    public async Task AnApprovedTransition_IsAuditedWithTheRequestersReason()
    {
        await using var host = await StartAsync("state_audit_approval",
            $"approval: enabled; approver-role: manager; state-audit-table: ticket_moves; state-audit-columns: `{Columns}`",
            ":root { state-audit: in-transaction; user-audit-key: user_id }",
            """
            CREATE TABLE pending_changes (
                id SERIAL PRIMARY KEY, "table" TEXT NOT NULL, op TEXT NOT NULL, intended_payload TEXT NOT NULL,
                requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, state TEXT NOT NULL,
                approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);
            """,
            ["public.pending_changes { policy-actions: read }"]);

        PostgresGraphQlHost.FirstError(await host.PostAsync(
            """mutation { tickets(update: { id: 1, status: "closed" }, _transitionReason: "month end") }""", "7"));
        await AssertState(host, 1, "open");
        (await host.CountAsync("SELECT count(*) FROM ticket_moves")).Should().Be(0, "nothing has moved yet");

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { approve(pendingChangeId: "1") }""", "boss", "manager"));

        await AssertState(host, 1, "closed");
        (await host.RowsAsync("SELECT who, why FROM ticket_moves")).Should().ContainSingle()
            .Which.Values.Should().Equal("7", "month end");
    }

    [Fact]
    public async Task SqlServer_CommitsTheRowWithTheTransition_OrNeither()
    {
        Assert.SkipWhen(!SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("state_audit",
            [
                "CREATE TABLE tickets (id INT PRIMARY KEY, title NVARCHAR(50) NULL, status NVARCHAR(20) NOT NULL)",
                "INSERT INTO tickets VALUES (1, 'a', 'open'), (2, 'b', 'open'), (13, 'c', 'open')",
                """
                CREATE TABLE moves (move_id INT IDENTITY PRIMARY KEY, what NVARCHAR(200) NOT NULL, row_key NVARCHAR(100) NOT NULL,
                    at_utc DATETIME2 NOT NULL, at_zoned DATETIMEOFFSET NOT NULL DEFAULT SYSDATETIMEOFFSET(),
                    CONSTRAINT secret_audit_rule CHECK (row_key NOT LIKE '%13%'))
                """,
            ],
            [$"dbo.tickets {{ {Machine}; state-audit: in-transaction; state-audit-table: dbo.moves; state-audit-columns: `action=what, entity-id=row_key, at=at_utc` }}"]);

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }"""));
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(save: { id: 2, status: "closed" }) }"""));
        using var refused = await host.PostAsync("""mutation { tickets(update: { id: 13, status: "closed" }) }""");

        PostgresGraphQlHost.FirstError(refused).GetProperty("message").GetString().Should().Contain(NotRecorded);
        refused.RootElement.GetRawText().Should().NotContain("secret_audit_rule");
        await using var connection = new SqlConnection(host.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT CONCAT((SELECT COUNT(*) FROM moves WHERE ABS(DATEDIFF(second, at_utc, SYSUTCDATETIME())) < 600), ' ',
                (SELECT STRING_AGG(CONCAT(id, ':', status), ' ') WITHIN GROUP (ORDER BY id) FROM tickets))
            """;
        (await command.ExecuteScalarAsync()).Should().Be("2 1:closed 2:closed 13:open");
    }

    [Fact]
    public async Task AfterCommit_IsUnchanged()
    {
        await using var host = await StartAsync("state_audit_after", "state-audit: after-commit");

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 1, status: "closed" }) }""", "7"));
        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync("""mutation { tickets(update: { id: 13, status: "closed" }) }""", "7"));

        await AssertState(host, 13, "closed");
        (await host.CountAsync("SELECT count(*) FROM audit_log")).Should().Be(1, "the failing row is lost, as before");
    }
}
