using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A nested <c>save</c> or <c>sync</c> makes a state transition by the rules of a single-row
/// update: judged against the stored state under its lock, refused with the whole tree, and
/// reported to the transition observers (here the built-in <c>audit_log</c> writer) once committed.
/// </summary>
public sealed class SaveStateTransitionTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE folders (id INT PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NOT NULL);
        CREATE TABLE tickets (
            id INT PRIMARY KEY, account_id TEXT NOT NULL, folder_id INT NULL REFERENCES folders(id),
            title TEXT NOT NULL, status TEXT NOT NULL);
        CREATE TABLE audit_log (
            audit_id SERIAL PRIMARY KEY, action TEXT NOT NULL, entity_type TEXT NOT NULL, entity_id TEXT NOT NULL,
            actor_user_id TEXT NULL, tenant_id TEXT NULL, summary TEXT NULL, created_at TIMESTAMP NOT NULL);
        INSERT INTO folders VALUES (1, 'acct-a', 'A');
        INSERT INTO tickets VALUES (1, 'acct-a', 1, 'one', 'open'), (2, 'acct-a', 1, 'two', 'closed'), (3, 'acct-b', NULL, 'three', 'open');
        """;

    private static readonly string[] Metadata =
    {
        "public.folders { tenant-filter: account_id }",
        """
        public.tickets { tenant-filter: account_id; state-column: status; initial-state: open;
          states: open,closed,archived; transitions: open->closed|closed->archived[keeper] }
        """,
    };

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is not null)
            _host = await PostgresGraphQlHost.StartAsync("save_state", Ddl, Metadata);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private async Task<JsonDocument> AsAnnAsync(string mutation, string role = "member")
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var (_, body) = await _host!.SendAsync(mutation, ("X-Test-User", "ann"), ("X-Test-Tenant", "acct-a"), ("X-Test-Role", role));
        return body;
    }

    private async Task<string> StatesAsync()
        => string.Join(" ", (await _host!.RowsAsync("SELECT id, status FROM tickets ORDER BY id")).Select(r => $"{r["id"]}:{r["status"]}"));

    private async Task<IEnumerable<string?>> AuditedAsync()
        => (await _host!.RowsAsync("SELECT action, entity_id FROM audit_log ORDER BY audit_id")).Select(r => $"{r["action"]} {r["entity_id"]}");

    [Theory]
    [InlineData("""mutation { folders(save: { id: 1, name: "B", tickets: [{ id: 1, status: "closed" }] }) }""")]
    [InlineData("""mutation { tickets(save: { id: 1, status: "closed" }) }""")]
    [InlineData("""mutation { tickets(sync: { id: 1, account_id: "acct-a", folder_id: 1, title: "one", status: "closed" }) }""")]
    public async Task ADeclaredTransition_IsMade_AndReportedOnce(string mutation)
    {
        PostgresGraphQlHost.AssertNoErrors(await AsAnnAsync(mutation));

        (await StatesAsync()).Should().Be("1:closed 2:closed 3:open");
        (await AuditedAsync()).Should().Equal("""public.tickets.open->closed {"id":1}""");
    }

    [Theory]
    [InlineData(1, "archived", "an undeclared transition")]
    [InlineData(2, "archived", "a transition whose grant the caller lacks")]
    public async Task ARefusedTransition_RollsTheWholeTreeBack(int id, string status, string because)
    {
        var reply = await AsAnnAsync($$"""mutation { folders(save: { id: 1, name: "B", tickets: [{ id: {{id}}, status: "{{status}}" }] }) }""");

        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString()
            .Should().Contain("State transition is not permitted.", because);
        (await StatesAsync()).Should().Be("1:open 2:closed 3:open");
        (await _host!.CountAsync("SELECT count(*) FROM folders WHERE name = 'A'")).Should().Be(1);
        (await AuditedAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(3, "another tenant's row")]
    [InlineData(99, "no such row")]
    public async Task ATransitionOfARowTheFolderDoesNotHave_IsRefusedAsNotFound(int id, string because)
    {
        var reply = await AsAnnAsync($$"""mutation { folders(save: { id: 1, name: "B", tickets: [{ id: 1, status: "closed" }, { id: {{id}}, status: "closed" }] }) }""");

        PostgresGraphQlHost.FirstError(reply).GetProperty("extensions").GetProperty("code").GetString().Should().Be("NOT_FOUND", because);
        (await StatesAsync()).Should().Be("1:open 2:closed 3:open");
        (await AuditedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AStateSentInAnotherCasing_IsStoredAndAuditedAsDeclared()
    {
        PostgresGraphQlHost.AssertNoErrors(await AsAnnAsync("""mutation { folders(save: { id: 1, name: "B", tickets: [{ id: 1, status: "CLOSED" }] }) }"""));
        PostgresGraphQlHost.AssertNoErrors(await AsAnnAsync("""mutation { tickets_batch(actions: [{ insert: { id: 4, title: "four", status: "Open" } }, { update: { id: 2, status: "Closed" } }]) }"""));

        (await StatesAsync()).Should().Be("1:closed 2:closed 3:open 4:open");
        (await AuditedAsync()).Should().Equal("""public.tickets.open->closed {"id":1}""");
    }

    [Fact]
    public async Task TheGrant_AdmitsItsHolder()
    {
        PostgresGraphQlHost.AssertNoErrors(await AsAnnAsync("""mutation { tickets(save: { id: 2, status: "archived" }) }""", "keeper"));

        (await StatesAsync()).Should().Be("1:open 2:archived 3:open");
    }
}
