using System.Text.Json;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// An update that sends only some columns of a composite foreign key — only <c>task_id</c> of
/// <c>(project_id, task_id) → project_tasks</c> — writes a reference made of one supplied and
/// one stored value. <see cref="TenantForeignKeyMutationTransformer"/> used to refuse every such
/// update; it now reads the stored <c>project_id</c> in the write's transaction and checks the
/// merged reference against the caller's tenant.
///
/// <para>Fixture: two tenants. Project 1 has tasks (1,1) and (1,2) in tenant A and task (1,3)
/// in tenant B, so the stored first column alone always matches a tenant-A project and only
/// the MERGED pair tells them apart. Entry #10 is tenant A's at (1,1); #20 is tenant B's; #30
/// is tenant A's with a NULL link.</para>
/// </summary>
public sealed class PostgresTenantCompositeForeignKeyTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE project_tasks (
            project_id INT NOT NULL,
            task_id INT NOT NULL,
            tenant_id TEXT NOT NULL,
            title TEXT NOT NULL,
            PRIMARY KEY (project_id, task_id));
        CREATE TABLE time_entries (
            id INT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            project_id INT NULL,
            task_id INT NULL,
            hours INT NOT NULL,
            CONSTRAINT time_entries_task_fk FOREIGN KEY (project_id, task_id) REFERENCES project_tasks (project_id, task_id));
        INSERT INTO project_tasks VALUES (1, 1, 'tenant-a', 'design'), (1, 2, 'tenant-a', 'build'), (1, 3, 'tenant-b', 'theirs');
        INSERT INTO time_entries VALUES (10, 'tenant-a', 1, 1, 4), (20, 'tenant-b', 1, 3, 2), (30, 'tenant-a', NULL, NULL, 1);
        """;

    private static readonly string[] Metadata =
    {
        "public.project_tasks { tenant-filter: tenant_id }",
        "public.time_entries { tenant-filter: tenant_id }",
    };

    private PostgresGraphQlHost? _host;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("bifrost_tenant_composite_fk", Ddl, Metadata);
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private async Task<JsonDocument> AsTenantA(string query)
    {
        var (_, body) = await _host!.SendAsync(query, ("X-Test-User", "u-a"), ("X-Test-Tenant", "tenant-a"));
        return body;
    }

    [SkippableFact]
    public async Task PartialUpdate_ToASameTenantTask_FillsTheStoredProjectAndSucceeds()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsTenantA("""mutation { time_entries(update: { id: 10, task_id: 2 }) }""");

        PostgresGraphQlHost.AssertNoErrors(reply);
        (await _host!.CountAsync("SELECT count(*) FROM time_entries WHERE id = 10 AND project_id = 1 AND task_id = 2")).Should().Be(1);
    }

    [SkippableFact]
    public async Task PartialUpdate_WhoseMergedReferenceIsAnotherTenantsTask_IsRefused()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsTenantA("""mutation { time_entries(update: { id: 10, task_id: 3 }) }""");

        AssertRefused(reply);
        (await _host!.CountAsync("SELECT count(*) FROM time_entries WHERE id = 10 AND task_id = 1")).Should().Be(1);
    }

    [SkippableFact]
    public async Task PartialUpdate_ToAMissingTask_AnswersLikeAnotherTenantsTask()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var missing = await AsTenantA("""mutation { time_entries(update: { id: 10, task_id: 99 }) }""");
        var foreign = await AsTenantA("""mutation { time_entries(update: { id: 10, task_id: 3 }) }""");

        AssertRefused(missing);
        PostgresGraphQlHost.FirstError(missing).GetRawText().Should().Be(PostgresGraphQlHost.FirstError(foreign).GetRawText());
    }

    [SkippableFact]
    public async Task PartialUpdate_OfAnotherTenantsRow_AnswersLikeAMissingRow()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        // #20's stored project is 1, and (1,3) is tenant B's: reading the stored row unscoped
        // would refuse with the reference message and tell the caller #20 exists.
        var theirs = await AsTenantA("""mutation { time_entries(update: { id: 20, task_id: 3 }) }""");
        var missing = await AsTenantA("""mutation { time_entries(update: { id: 999, task_id: 3 }) }""");

        theirs.RootElement.GetRawText().Should().Be(missing.RootElement.GetRawText());
        theirs.RootElement.GetRawText().Should().NotContain(TenantForeignKeyMutationTransformer.RefusalMessage);
        (await _host!.CountAsync("SELECT count(*) FROM time_entries WHERE id = 20 AND task_id = 3")).Should().Be(1);
    }

    [SkippableFact]
    public async Task PartialUpdate_OverAStoredNullMember_ReferencesNothingAndSucceeds()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsTenantA("""mutation { time_entries(update: { id: 30, task_id: 3 }) }""");

        PostgresGraphQlHost.AssertNoErrors(reply);
        (await _host!.CountAsync("SELECT count(*) FROM time_entries WHERE id = 30 AND project_id IS NULL AND task_id = 3")).Should().Be(1);
    }

    private static void AssertRefused(JsonDocument reply)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Be(TenantForeignKeyMutationTransformer.RefusalMessage);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(BifrostExecutionError.AccessDeniedCode);
    }
}
