using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A <c>&lt;table&gt;_batch</c> on a table whose foreign keys point at tenant-scoped parents takes
/// the set-based fast path: every row's parents are checked and locked inside the write's
/// transaction before the first row is written. The refusals stay those of the per-row path: a
/// missing or another tenant's parent answers the constant message, names the action, and writes
/// nothing.
/// </summary>
public sealed class PostgresTenantParentBulkBatchTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE accounts (id TEXT PRIMARY KEY);
        CREATE TABLE projects (
            id INT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts (id));
        CREATE TABLE entries (
            id INT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts (id),
            project_id INT NOT NULL REFERENCES projects (id),
            notes TEXT);
        CREATE TABLE folders (
            id INT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts (id),
            parent_id INT REFERENCES folders (id));
        CREATE TABLE operation_ids (
            tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL,
            table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL, input_hash TEXT NOT NULL,
            result TEXT, created_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant, caller, operation_id, field_name));
        INSERT INTO accounts VALUES ('acct-a'), ('acct-b');
        INSERT INTO projects VALUES (1, 'acct-a'), (2, 'acct-a'), (9, 'acct-b');
        INSERT INTO entries VALUES (1, 'acct-a', 1, 'one'), (2, 'acct-a', 1, 'two'), (90, 'acct-b', 9, 'theirs');
        """;

    private static readonly string[] Metadata =
    {
        ":root { operation-id-store: public.operation_ids }",
        "public.operation_ids { visibility: hidden }",
        "public.accounts { tenant-filter: id }",
        "public.projects { tenant-filter: account_id }",
        "public.entries { tenant-filter: account_id; bulk-batch-threshold: 2; operation-id: optional }",
        "public.folders { tenant-filter: account_id; bulk-batch-threshold: 2 }",
    };

    private readonly CapturingLoggerProvider _logs = new();
    private PostgresGraphQlHost? _host;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("tenant_parent_bulk", Ddl, Metadata,
            services: s => s.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(_logs)));
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("_operationId: \"op-1\", ")]
    public async Task Rows_with_the_callers_parents_are_written_set_based(string id)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia($$"""
            mutation { entries_batch({{id}}actions: [
              { insert: { id: 10, project_id: 1, notes: "a" } },
              { insert: { id: 11, project_id: 2, notes: "b" } },
              { update: { id: 1, project_id: 2, notes: "moved" } },
              { update: { id: 2, project_id: 2, notes: "moved" } }]) }
            """);

        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty("entries_batch").GetInt32().Should().Be(4);
        StagedBatches().Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM entries WHERE account_id = 'acct-a' AND (project_id = 2 OR id = 10)")).Should().Be(4);
    }

    [SkippableTheory]
    [InlineData("", 9)]
    [InlineData("", 404)]
    [InlineData("_operationId: \"op-1\", ", 9)]
    public async Task A_row_whose_parent_is_not_the_callers_is_refused_and_named(string id, int project)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia($$"""
            mutation { entries_batch({{id}}actions: [
              { insert: { id: 10, project_id: 1 } },
              { insert: { id: 11, project_id: {{project}} } },
              { insert: { id: 12, project_id: 1 } }]) }
            """);

        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Contain("A referenced row is not available.");
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("ACCESS_DENIED");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM entries")).Should().Be(3);
        (await _host!.CountAsync("SELECT count(*) FROM operation_ids")).Should().Be(0);
    }

    [SkippableFact]
    public async Task Another_tenants_row_is_not_reached_set_based()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia("""
            mutation { entries_batch(actions: [
              { update: { id: 1, project_id: 1, notes: "mine" } },
              { update: { id: 90, project_id: 1, notes: "taken" } }]) }
            """);

        PostgresGraphQlHost.AssertNoErrors(reply);
        StagedBatches().Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM entries WHERE id = 90 AND notes = 'theirs' AND project_id = 9")).Should().Be(1);
    }

    /// <summary>A constraint only the database knows, refused by the set-based statement, still names its row.</summary>
    [SkippableFact]
    public async Task A_duplicate_key_is_named_after_the_set_based_attempt_rolled_back()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia("""
            mutation { entries_batch(actions: [
              { insert: { id: 10, project_id: 1 } },
              { insert: { id: 2, project_id: 1 } }]) }
            """);

        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be("CONFLICT");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM entries")).Should().Be(3);
    }

    /// <summary>A child may name a parent written earlier in the same batch, so this table keeps the per-row order.</summary>
    [SkippableFact]
    public async Task A_table_that_references_itself_stays_per_row()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia("""
            mutation { folders_batch(actions: [
              { insert: { id: 1 } },
              { update: { id: 1, parent_id: null } },
              { insert: { id: 2, parent_id: 1 } }]) }
            """);

        PostgresGraphQlHost.AssertNoErrors(reply);
        StagedBatches().Should().Be(0);
        (await _host!.CountAsync("SELECT count(*) FROM folders WHERE account_id = 'acct-a'")).Should().Be(2);
    }

    private int StagedBatches()
        => _logs.Lines.Count(l => l.Category == "BifrostQL.BulkBatch" && l.Message.Contains(" streamed ", StringComparison.Ordinal));

    private async Task<JsonDocument> AsMia(string query)
        => (await _host!.SendAsync(query, ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"))).Body;
}
