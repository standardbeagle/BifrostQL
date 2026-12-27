using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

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

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_delete_with_a_stale_token_is_a_conflict(Setup setup)
    {
        await using var host = await StartAsync(setup);
        await ConflictsAsync(host, $$"""mutation { contacts(delete: { id: 1, {{Stale}} }) }""");
    }

    [SkippableTheory, MemberData(nameof(Setups))]
    public async Task A_batch_written_per_row_with_a_stale_token_is_a_conflict(Setup setup)
    {
        await using var host = await StartAsync(setup);
        await ConflictsAsync(host, $$"""mutation { contacts_batch(actions: [{ update: { id: 1, name: "x", {{Stale}} } }]) }""");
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

    private static async Task<int> CountAsync(SqlServerGraphQlHost host, int b)
    {
        var reply = await host.PostAsync($$"""mutation { pairs(update: { a: 1, b: {{b}}, name: "x" }) }""");
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("pairs").GetInt32();
    }

    private static async Task ConflictsAsync(SqlServerGraphQlHost host, string mutation)
    {
        var reply = await host.PostAsync(mutation);
        (await NamesAsync(host)).Should().Equal(new[] { "a", "b" }, "a stale write changes nothing");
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

    private static async Task<SqlServerGraphQlHost> StartAsync(Setup setup, int threshold = 0)
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        var batches = new List<string>
        {
            """
            CREATE TABLE contacts (id INT PRIMARY KEY, name NVARCHAR(20) NOT NULL, version INT NOT NULL);
            CREATE TABLE pairs (a INT NOT NULL, b INT NOT NULL, name NVARCHAR(20) NOT NULL, PRIMARY KEY (a, b));
            CREATE TABLE audit (entry NVARCHAR(20) NOT NULL);
            INSERT INTO contacts VALUES (1, N'a', 1), (2, N'b', 1);
            INSERT INTO pairs VALUES (1, 1, N'a');
            """,
        };
        // Neither body says SET NOCOUNT ON, so what it writes is counted too.
        var body = setup switch
        {
            Setup.TriggerCopiesRows => "INSERT INTO audit SELECT name FROM deleted",
            Setup.TriggerAlwaysWrites => "INSERT INTO audit VALUES (N'written')",
            _ => null,
        };
        if (body is not null)
            foreach (var table in new[] { "contacts", "pairs" })
                batches.Add($"CREATE TRIGGER {table}_audit ON {table} AFTER UPDATE, DELETE AS {body}");
        return await SqlServerGraphQlHost.StartAsync("row counts", batches,
            new[] { $"dbo.contacts {{ concurrency-token: version; bulk-batch-threshold: {threshold} }}" },
            noCount: setup == Setup.NoCount);
    }
}
