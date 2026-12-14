using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>policy-write-scope</c> end to end on PostgreSQL and SQL Server, behind the production
/// registrar, with the caller's <c>person_id</c>, roles and array keys loaded by
/// <c>user-context-function</c> (the five product's setup). The scope is the data.md §5
/// <c>time_entries</c> line: own rows, rows of people the caller manages
/// (<c>person_managers</c>), and rows on projects the caller manages (<c>project_people</c> with
/// the <c>manages</c> flag).
///
/// <para>Fixture: ann (1) manages bob (2) and project 10, and is a plain member of project 20.
/// Entries: #1 ann/99, #2 bob/99, #3 cat/10, #4 cat/20, so #1-#3 are in ann's scope and #4 is
/// not. eve (5) holds the exempt grant <c>time.edit_others</c>. dan (4) has an empty
/// <c>managed</c> array.</para>
/// </summary>
public sealed class WriteScopeIntegrationTests
{
    private const string TimeEntriesScope =
        "person_id = {person_id} | person_id in {s}.person_managers(person_id: manager_id = {person_id}) | " +
        "project_id in {s}.project_people(project_id: person_id = {person_id}, manages)";

    private static string[] Metadata(string schema) => new[]
    {
        $":root {{ user-context-function: {schema}.sign_in_context; policy-admin-role: admin }}",
        $"{schema}.time_entries {{ policy-write-scope: {TimeEntriesScope.Replace("{s}", schema)}; policy-write-scope-exempt: time.edit_others }}",
        // A membership row in scope by the first term makes the second term hold for the next row.
        $"{schema}.project_people {{ policy-write-scope: person_id = {{person_id}} | project_id in {schema}.project_people(project_id: person_id = {{person_id}}, manages) }}",
        $"{schema}.task_notes {{ policy-write-scope: project_id in {schema}.project_people(project_id: person_id = {{person_id}}, manages) }}",
        $"{schema}.reviews {{ policy-write-scope: person_id = {{managed}} }}",
        $"{schema}.memos {{ policy-write-scope: person_id = {{team_id}} }}",
        $"{schema}.weeks {{ policy-write-scope: person_id = {{person_id}}; concurrency-token: version; state-column: status; " +
        "initial-state: submitted; states: submitted,open; transitions: submitted->open|open->submitted }",
        $"{schema}.chores {{ tenant-filter: account_id; policy-write-scope: person_id = {{person_id}} }}",
        // data.md §5's projects line: the key is a database default and the AFTER INSERT trigger
        // projects_after_insert makes the owner a manager, so only the row as written is in scope.
        $"{schema}.projects {{ policy-write-scope: id in {schema}.project_people(project_id: person_id = {{person_id}}, manages) }}",
        // A policy, not a write scope: only time.edit_others creates, and nobody but the admin writes `locked`.
        $"{schema}.notices {{ policy-actions: read, update, delete, create[time.edit_others]; policy-write-deny: locked }}",
    };

    // ---- PostgreSQL ----------------------------------------------------------------------------

    private const string PgDdl =
        """
        CREATE TABLE people (id int PRIMARY KEY, email text NOT NULL, auth_subject text NOT NULL,
            grants text[] NOT NULL DEFAULT '{}', managed int[] NOT NULL DEFAULT '{}');
        CREATE TABLE person_managers (id serial PRIMARY KEY, person_id int NOT NULL, manager_id int NOT NULL);
        CREATE TABLE project_people (id serial PRIMARY KEY, project_id int NOT NULL, person_id int NOT NULL,
            manages boolean NOT NULL DEFAULT false);
        CREATE TABLE time_entries (id serial PRIMARY KEY, person_id int NOT NULL, project_id int NOT NULL, note text NOT NULL);
        CREATE TABLE task_notes (id serial PRIMARY KEY, project_people_id int NOT NULL REFERENCES project_people(id),
            project_id int NOT NULL, body text NOT NULL);
        CREATE TABLE reviews (id serial PRIMARY KEY, person_id int NOT NULL, body text NOT NULL);
        CREATE TABLE memos (id serial PRIMARY KEY, person_id int NOT NULL, body text NOT NULL);
        CREATE TABLE notices (id serial PRIMARY KEY, body text NOT NULL, locked boolean NOT NULL DEFAULT false);
        CREATE TABLE weeks (id int PRIMARY KEY, person_id int NOT NULL, status text NOT NULL, version int NOT NULL);
        CREATE TABLE chores (id int PRIMARY KEY, account_id text NOT NULL, person_id int NOT NULL, body text NOT NULL);
        INSERT INTO chores VALUES (1, 'acct-a', 3, 'same-tenant'), (2, 'acct-b', 3, 'other-tenant');
        INSERT INTO weeks VALUES (1, 1, 'submitted', 1), (2, 3, 'submitted', 1);
        INSERT INTO people VALUES
          (1, 'ann@example.com', 'ann', '{member}', '{2}'),
          (2, 'bob@example.com', 'bob', '{member}', '{}'),
          (3, 'cat@example.com', 'cat', '{member}', '{}'),
          (4, 'dan@example.com', 'dan', '{member}', '{}'),
          (5, 'eve@example.com', 'eve', '{member,time.edit_others}', '{}');
        INSERT INTO person_managers (person_id, manager_id) VALUES (2, 1);
        INSERT INTO project_people (project_id, person_id, manages) VALUES (10, 1, true), (20, 1, false);
        INSERT INTO time_entries (person_id, project_id, note) VALUES
          (1, 99, 'ann-own'), (2, 99, 'bob-managed'), (3, 10, 'cat-managed-project'), (3, 20, 'cat-member-project');
        CREATE SEQUENCE projects_seq;
        -- Project keys start at 1000, clear of the seeded memberships (10, 20): a refused insert
        -- still spends its key, and must never land on a project ann already manages.
        CREATE TABLE projects (id int PRIMARY KEY DEFAULT (1000 + nextval('projects_seq')::int),
            owner_id int NOT NULL, name text NOT NULL);
        CREATE FUNCTION projects_after_insert() RETURNS trigger LANGUAGE plpgsql AS $tr$
        BEGIN
          INSERT INTO project_people (project_id, person_id, manages) VALUES (NEW.id, NEW.owner_id, true);
          RETURN NULL;
        END
        $tr$;
        CREATE TRIGGER projects_after_insert AFTER INSERT ON projects FOR EACH ROW EXECUTE FUNCTION projects_after_insert();
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text, person_id int, roles text[], managed int[]) LANGUAGE sql STABLE AS $fn$
          SELECT 'acct-a'::text, p.id, p.grants, p.managed FROM people p WHERE p.auth_subject = p_subject AND p.email = p_email
        $fn$;
        """;

    private static async Task<Host?> PgAsync()
    {
        if (PostgresGraphQlHost.Master is null)
            return null;
        return await Host.StartPostgresAsync(PgDdl, Metadata("public"));
    }

    [SkippableFact]
    public async Task Postgres_InScopeWrites_Succeed_ByEachTerm()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.OkAsync("mutation { time_entries(update: { id: 1, note: \"own\" }) }", Ann);
        await host.OkAsync("mutation { time_entries(update: { id: 2, note: \"managed-person\" }) }", Ann);
        await host.OkAsync("mutation { time_entries(update: { id: 3, note: \"managed-project\" }) }", Ann);
        await host.OkAsync("mutation { time_entries(insert: { person_id: 2, project_id: 99, note: \"new-for-bob\" }) }", Ann);
        await host.OkAsync("mutation { time_entries(delete: { id: 3 }) }", Ann);

        (await host.ScalarAsync("SELECT string_agg(note, ',' ORDER BY id) FROM time_entries"))
            .Should().Be("own,managed-person,cat-member-project,new-for-bob");
    }

    [SkippableFact]
    public async Task Postgres_OutOfScopeWrites_AreAccessDenied_AndWriteNothing()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.DeniedAsync("mutation { time_entries(update: { id: 4, note: \"x\" }) }", Ann);
        await host.DeniedAsync("mutation { time_entries(delete: { id: 4 }) }", Ann);
        await host.DeniedAsync("mutation { time_entries(insert: { person_id: 3, project_id: 20, note: \"x\" }) }", Ann);

        (await host.ScalarAsync("SELECT string_agg(note, ',' ORDER BY id) FROM time_entries"))
            .Should().Be("ann-own,bob-managed,cat-managed-project,cat-member-project");

        // Control: a key that matches no row stays the zero-row no-op, never ACCESS_DENIED.
        var (_, body) = await host.QueryAsync("mutation { time_entries(update: { id: 999, note: \"x\" }) }", Ann);
        body.RootElement.TryGetProperty("errors", out _).Should().BeFalse(body.RootElement.GetRawText());
    }

    [SkippableFact]
    public async Task Postgres_AnOutOfScopeAction_RollsBackTheWholeBatch()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.DeniedAsync(
            "mutation { time_entries_batch(actions: [{ update: { id: 1, note: \"changed\" } }, { update: { id: 4, note: \"y\" } }]) }", Ann);

        (await host.ScalarAsync("SELECT note FROM time_entries WHERE id = 1")).Should().Be("ann-own", "the in-scope action rolled back");
    }

    [SkippableFact]
    public async Task Postgres_AnUpdate_MayNotMoveARowOutOfScope()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.DeniedAsync("mutation { time_entries(update: { id: 1, person_id: 3 }) }", Ann);
        (await host.ScalarAsync("SELECT person_id FROM time_entries WHERE id = 1")).Should().Be(1);

        // Control: moving it to a person ann manages stays in scope.
        await host.OkAsync("mutation { time_entries(update: { id: 1, person_id: 2 }) }", Ann);
        (await host.ScalarAsync("SELECT person_id FROM time_entries WHERE id = 1")).Should().Be(2);
    }

    [SkippableFact]
    public async Task Postgres_AMembershipRowWrittenEarlierInTheSameBatch_Counts()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        // Control first: cat's row on project 31 alone is outside ann's scope.
        await host.DeniedAsync(
            "mutation { project_people_batch(actions: [{ insert: { project_id: 31, person_id: 3, manages: false } }]) }", Ann);

        await host.OkAsync(
            "mutation { project_people_batch(actions: [" +
            "{ insert: { project_id: 30, person_id: 1, manages: true } }, " +
            "{ insert: { project_id: 30, person_id: 3, manages: false } }]) }", Ann);

        (await host.ScalarAsync("SELECT count(*) FROM project_people WHERE project_id = 30")).Should().Be(2L);
    }

    [SkippableFact]
    public async Task Postgres_AMembershipRowWrittenEarlierInTheSameSave_Counts()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.OkAsync(
            "mutation { project_people(save: { project_id: 40, person_id: 1, manages: true, " +
            "task_notes: [{ project_id: 40, body: \"kickoff\" }] }) }", Ann);
        (await host.ScalarAsync("SELECT body FROM task_notes WHERE project_id = 40")).Should().Be("kickoff");

        // Control: the parent row is in scope (ann's own membership) but without the manages
        // flag, so the dependent row is refused and the parent rolls back with it.
        await host.DeniedAsync(
            "mutation { project_people(save: { project_id: 41, person_id: 1, manages: false, " +
            "task_notes: [{ project_id: 41, body: \"x\" }] }) }", Ann);
        (await host.ScalarAsync("SELECT count(*) FROM project_people WHERE project_id = 41")).Should().Be(0L, "the save rolled back");
    }

    [SkippableFact]
    public async Task Postgres_AnExemptGrant_Bypasses()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.OkAsync("mutation { time_entries(update: { id: 4, note: \"by-eve\" }) }", Eve);
        (await host.ScalarAsync("SELECT note FROM time_entries WHERE id = 4")).Should().Be("by-eve");

        // Control: eve without the grant reaches only her own rows, so the same write is refused.
        await host.DeniedAsync("mutation { time_entries(update: { id: 4, note: \"by-dan\" }) }", Dan);
    }

    [SkippableFact]
    public async Task Postgres_AMissingKey_FailsClosed()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.DeniedAsync("mutation { memos(insert: { person_id: 1, body: \"x\" }) }", Ann, MissingKey);
        (await host.ScalarAsync("SELECT count(*) FROM memos")).Should().Be(0L);
    }

    [SkippableFact]
    public async Task Postgres_AnEmptyArrayKey_MatchesNothing()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        await host.DeniedAsync("mutation { reviews(insert: { person_id: 2, body: \"by-dan\" }) }", Dan);
        // Control: ann's managed array holds 2.
        await host.OkAsync("mutation { reviews(insert: { person_id: 2, body: \"by-ann\" }) }", Ann);
        (await host.ScalarAsync("SELECT string_agg(body, ',') FROM reviews")).Should().Be("by-ann");
    }

    [SkippableFact]
    public async Task Postgres_OnAStateMachineAndTokenTable_OutOfScopeIsAccessDenied_AndAStaleTokenStillConflicts()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        // Cat's week: a legal transition on a row out of write scope.
        await host.DeniedAsync("mutation { weeks(update: { id: 2, status: \"open\", version: 1 }) }", Ann);
        // A transition the state machine itself refuses, on a row out of write scope, still
        // answers ACCESS_DENIED: the write scope re-judges an earlier non-access refusal.
        await host.DeniedAsync("mutation { weeks(update: { id: 2, status: \"archived\", version: 1 }) }", Ann);
        // Control: the same refusal on ann's own week is the state machine's.
        var (_, own) = await host.QueryAsync("mutation { weeks(update: { id: 1, status: \"archived\", version: 1 }) }", Ann);
        own.RootElement.GetProperty("errors")[0].GetProperty("message").GetString()
            .Should().Be("State transition is not permitted.", own.RootElement.GetRawText());

        // Ann's own week with a stale token: in scope, so the token's CONFLICT stands.
        var (_, stale) = await host.QueryAsync("mutation { weeks(update: { id: 1, status: \"open\", version: 0 }) }", Ann);
        stale.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()
            .Should().Be(BifrostExecutionError.ConflictCode, stale.RootElement.GetRawText());

        await host.OkAsync("mutation { weeks(update: { id: 1, status: \"open\", version: 1 }) }", Ann);
        (await host.ScalarAsync("SELECT status || ':' || version FROM weeks ORDER BY id LIMIT 1")).Should().Be("open:2");
        (await host.ScalarAsync("SELECT status FROM weeks WHERE id = 2")).Should().Be("submitted");
    }

    [SkippableFact]
    public async Task Postgres_ARowAnotherTenantOwns_ReadsLikeNoRow_NotLikeARefusal()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;

        // Same tenant, out of write scope: refused.
        await host.DeniedAsync("mutation { chores(update: { id: 1, body: \"x\" }) }", Ann);
        // Another tenant's row: the tenant filter hides it, so the probe finds no row and the
        // write is the zero-row no-op a missing key gets. A refusal would confirm the row exists.
        var (_, body) = await host.QueryAsync("mutation { chores(update: { id: 2, body: \"x\" }) }", Ann);
        body.RootElement.TryGetProperty("errors", out _).Should().BeFalse(body.RootElement.GetRawText());
        var (_, missing) = await host.QueryAsync("mutation { chores(update: { id: 999, body: \"x\" }) }", Ann);
        body.RootElement.GetProperty("data").GetRawText().Should().Be(
            missing.RootElement.GetProperty("data").GetRawText(), "byte-identical to a key that does not exist");
        (await host.ScalarAsync("SELECT string_agg(body, ',' ORDER BY id) FROM chores")).Should().Be("same-tenant,other-tenant");
    }

    [SkippableFact]
    public async Task Postgres_AnInsertPutInScopeByADefaultKeyAndAnAfterInsertTrigger_Succeeds_OnEveryInsertPath()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;
        // The key column is not an identity column (its default is an expression), so only the
        // RETURNING key names the new row.
        (await host.ScalarAsync(
            "SELECT column_default FROM information_schema.columns WHERE table_name = 'projects' AND column_name = 'id'"))
            .Should().BeOfType<string>().Which.Should().StartWith("(1000 + ");
        await AssertProjectInsertsAreJudgedAsWritten(host);
    }

    [SkippableFact]
    public async Task Postgres_Can_AgreesWithTheWrite_InScope_OutOfScope_Exempt_Nested_AndFailsClosed()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;
        await AssertCanAgreesWithTheWrite(host, annManages: 2);
    }

    [SkippableFact]
    public async Task Postgres_CanCreate_AgreesWithTheInsert_BeforeTheRowExists()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;
        await AssertCanCreateAgreesWithTheInsert(host);

        // The tenant pin runs as on the insert: ann's tenant is stamped over the one she names,
        // so the answer and the write agree whichever account the values carry.
        (await CanCreate(host, "chores", "{ id: 10, account_id: \"acct-b\", person_id: 1 }", Ann)).Should().BeTrue();
        await host.OkAsync("mutation { chores(insert: { id: 10, account_id: \"acct-b\", person_id: 1, body: \"x\" }) }", Ann);
        (await host.ScalarAsync("SELECT account_id FROM chores WHERE id = 10")).Should().Be("acct-a");
        (await CanCreate(host, "chores", "{ id: 11, person_id: 3 }", Ann)).Should().BeFalse();
        await host.DeniedAsync("mutation { chores(insert: { id: 11, person_id: 3, body: \"x\" }) }", Ann);
    }

    [SkippableFact]
    public async Task Postgres_TheMutationIntentExecutor_IsScopedToo()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = (await PgAsync())!;
        await AssertIntentWritesAreScoped(host);
    }

    // ---- SQL Server ----------------------------------------------------------------------------

    private static readonly string[] SqlDdl =
    {
        """
        CREATE TABLE dbo.people (id INT PRIMARY KEY, email NVARCHAR(200) NOT NULL, auth_subject NVARCHAR(200) NOT NULL,
            grants NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.person_managers (id INT IDENTITY PRIMARY KEY, person_id INT NOT NULL, manager_id INT NOT NULL);
        CREATE TABLE dbo.project_people (id INT IDENTITY PRIMARY KEY, project_id INT NOT NULL, person_id INT NOT NULL,
            manages BIT NOT NULL DEFAULT 0);
        CREATE TABLE dbo.time_entries (id INT IDENTITY PRIMARY KEY, person_id INT NOT NULL, project_id INT NOT NULL,
            note NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.task_notes (id INT IDENTITY PRIMARY KEY, project_people_id INT NOT NULL REFERENCES dbo.project_people(id),
            project_id INT NOT NULL, body NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.reviews (id INT IDENTITY PRIMARY KEY, person_id INT NOT NULL, body NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.memos (id INT IDENTITY PRIMARY KEY, person_id INT NOT NULL, body NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.notices (id INT IDENTITY PRIMARY KEY, body NVARCHAR(200) NOT NULL, locked BIT NOT NULL DEFAULT 0);
        INSERT INTO dbo.people VALUES
          (1, 'ann@example.com', 'ann', 'member'),
          (2, 'bob@example.com', 'bob', 'member'),
          (3, 'cat@example.com', 'cat', 'member'),
          (4, 'dan@example.com', 'dan', 'member'),
          (5, 'eve@example.com', 'eve', 'member, time.edit_others');
        INSERT INTO dbo.person_managers (person_id, manager_id) VALUES (2, 1);
        INSERT INTO dbo.project_people (project_id, person_id, manages) VALUES (10, 1, 1), (20, 1, 0);
        INSERT INTO dbo.time_entries (person_id, project_id, note) VALUES
          (1, 99, 'ann-own'), (2, 99, 'bob-managed'), (3, 10, 'cat-managed-project'), (3, 20, 'cat-member-project');
        """,
        """
        CREATE TABLE dbo.projects (id INT IDENTITY(1000, 1) PRIMARY KEY, owner_id INT NOT NULL, name NVARCHAR(200) NOT NULL);
        """,
        """
        CREATE TRIGGER dbo.projects_after_insert ON dbo.projects AFTER INSERT AS
        BEGIN
          SET NOCOUNT ON;
          INSERT INTO dbo.project_people (project_id, person_id, manages) SELECT id, owner_id, 1 FROM inserted;
        END
        """,
        """
        CREATE FUNCTION dbo.sign_in_context(@subject NVARCHAR(200), @email NVARCHAR(200)) RETURNS TABLE AS RETURN
          SELECT p.id AS person_id, p.grants AS roles, p.id AS managed
            FROM dbo.people p WHERE p.auth_subject = @subject AND p.email = @email
        """,
    };

    private static Task<Host> SqlAsync() => Host.StartSqlServerAsync(SqlDdl, Metadata("dbo"));

    [SkippableFact]
    public async Task SqlServer_InScope_Succeeds_OutOfScope_IsDenied_AndTheBatchRollsBack()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();

        await host.OkAsync("mutation { time_entries(update: { id: 2, note: \"managed-person\" }) }", Ann);
        await host.OkAsync("mutation { time_entries(update: { id: 3, note: \"managed-project\" }) }", Ann);
        await host.OkAsync("mutation { time_entries(insert: { person_id: 1, project_id: 99, note: \"new\" }) }", Ann);

        await host.DeniedAsync("mutation { time_entries(update: { id: 4, note: \"x\" }) }", Ann);
        await host.DeniedAsync("mutation { time_entries(delete: { id: 4 }) }", Ann);
        await host.DeniedAsync("mutation { time_entries(insert: { person_id: 3, project_id: 20, note: \"x\" }) }", Ann);
        await host.DeniedAsync(
            "mutation { time_entries_batch(actions: [{ update: { id: 1, note: \"changed\" } }, { update: { id: 4, note: \"y\" } }]) }", Ann);

        (await host.ScalarAsync("SELECT STRING_AGG(note, ',') WITHIN GROUP (ORDER BY id) FROM dbo.time_entries"))
            .Should().Be("ann-own,managed-person,managed-project,cat-member-project,new");
    }

    [SkippableFact]
    public async Task SqlServer_AnUpdate_MayNotMoveARowOutOfScope()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();

        await host.DeniedAsync("mutation { time_entries(update: { id: 1, person_id: 3 }) }", Ann);
        (await host.ScalarAsync("SELECT person_id FROM dbo.time_entries WHERE id = 1")).Should().Be(1);
        await host.OkAsync("mutation { time_entries(update: { id: 1, person_id: 2 }) }", Ann);
        (await host.ScalarAsync("SELECT person_id FROM dbo.time_entries WHERE id = 1")).Should().Be(2);
    }

    [SkippableFact]
    public async Task SqlServer_AMembershipRowWrittenEarlierInTheSameBatch_Counts()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();

        await host.DeniedAsync(
            "mutation { project_people_batch(actions: [{ insert: { project_id: 31, person_id: 3, manages: false } }]) }", Ann);
        await host.OkAsync(
            "mutation { project_people_batch(actions: [" +
            "{ insert: { project_id: 30, person_id: 1, manages: true } }, " +
            "{ insert: { project_id: 30, person_id: 3, manages: false } }]) }", Ann);
        (await host.ScalarAsync("SELECT COUNT(*) FROM dbo.project_people WHERE project_id = 30")).Should().Be(2);

        await host.OkAsync(
            "mutation { project_people(save: { project_id: 40, person_id: 1, manages: true, " +
            "task_notes: [{ project_id: 40, body: \"kickoff\" }] }) }", Ann);
        (await host.ScalarAsync("SELECT body FROM dbo.task_notes WHERE project_id = 40")).Should().Be("kickoff");
    }

    [SkippableFact]
    public async Task SqlServer_ExemptGrant_Bypasses_AndAMissingKeyFailsClosed()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();

        await host.OkAsync("mutation { time_entries(update: { id: 4, note: \"by-eve\" }) }", Eve);
        await host.DeniedAsync("mutation { time_entries(update: { id: 4, note: \"by-dan\" }) }", Dan);
        (await host.ScalarAsync("SELECT note FROM dbo.time_entries WHERE id = 4")).Should().Be("by-eve");

        await host.DeniedAsync("mutation { memos(insert: { person_id: 1, body: \"x\" }) }", Ann, MissingKey);
        (await host.ScalarAsync("SELECT COUNT(*) FROM dbo.memos")).Should().Be(0);
    }

    [SkippableFact]
    public async Task SqlServer_AnInsertPutInScopeByAnIdentityKeyAndAnAfterInsertTrigger_Succeeds_OnEveryInsertPath()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();
        await AssertProjectInsertsAreJudgedAsWritten(host);
    }

    [SkippableFact]
    public async Task SqlServer_Can_AgreesWithTheWrite_InScope_OutOfScope_Exempt_Nested_AndFailsClosed()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();
        await AssertCanAgreesWithTheWrite(host, annManages: 1);
    }

    [SkippableFact]
    public async Task SqlServer_CanCreate_AgreesWithTheInsert_BeforeTheRowExists()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();
        await AssertCanCreateAgreesWithTheInsert(host);
    }

    [SkippableFact]
    public async Task SqlServer_TheMutationIntentExecutor_IsScopedToo()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync();
        await AssertIntentWritesAreScoped(host);
    }

    // ---- shared --------------------------------------------------------------------------------

    private const string MissingKey = "Write-scope authorization context is required but was not provided.";
    private static readonly Caller Ann = new("ann", "ann@example.com");
    private static readonly Caller Dan = new("dan", "dan@example.com");
    private static readonly Caller Eve = new("eve", "eve@example.com");

    /// <summary>
    /// <c>_can</c> on a write-scoped table says what the write then does, row by row: ann's rows
    /// #1-#3 are in scope (one per term) and #4 is not; eve's exempt grant reaches #4. A joined
    /// read (<c>project_people → task_notes</c>, the table read under an alias) answers the same
    /// way. A key the caller's context lacks (<c>memos</c>' <c>team_id</c>) and a <c>managed</c>
    /// value that misses the row (dan's: an empty array on Postgres, his own id on SQL Server)
    /// answer false, not an error, and the write is refused. <paramref name="annManages"/> is the
    /// person ann's <c>managed</c> context value holds on this engine.
    /// </summary>
    private static async Task AssertCanAgreesWithTheWrite(Host host, int annManages)
    {
        await host.ScalarAsync("INSERT INTO task_notes (project_people_id, project_id, body) VALUES (1, 10, 'managed'), (2, 20, 'member')");
        await host.ScalarAsync("INSERT INTO memos (person_id, body) VALUES (1, 'memo')");
        await host.ScalarAsync($"INSERT INTO reviews (person_id, body) VALUES ({annManages}, 'review')");

        async Task<Dictionary<long, (bool Update, bool Delete)>> Can(string query, Caller caller, params string[] path)
        {
            var (_, body) = await host.QueryAsync(query, caller);
            body.RootElement.TryGetProperty("errors", out _).Should().BeFalse(body.RootElement.GetRawText());
            IEnumerable<JsonElement> rows = new[] { body.RootElement.GetProperty("data") };
            foreach (var step in path)
                rows = rows.SelectMany(r => r.GetProperty(step) is { ValueKind: JsonValueKind.Array } a
                    ? a.EnumerateArray().ToArray()
                    : new[] { r.GetProperty(step) });
            return rows.ToDictionary(r => r.GetProperty("id").GetInt64(), r =>
                (r.GetProperty("_can").GetProperty("update").GetBoolean(), r.GetProperty("_can").GetProperty("delete").GetBoolean()));
        }
        async Task<bool> Writes(string mutation, Caller caller)
        {
            var (_, body) = await host.QueryAsync(mutation, caller);
            if (!body.RootElement.TryGetProperty("errors", out var errors))
                return true;
            errors[0].GetProperty("extensions").GetProperty("code").GetString()
                .Should().Be(BifrostExecutionError.AccessDeniedCode, body.RootElement.GetRawText());
            return false;
        }

        const string entries = "{ time_entries(sort: [id_asc]) { data { id _can { update delete } } } }";
        var ann = await Can(entries, Ann, "time_entries", "data");
        ann.Should().Equal(new Dictionary<long, (bool, bool)>
        {
            [1] = (true, true), [2] = (true, true), [3] = (true, true), [4] = (false, false),
        });
        foreach (var (id, can) in ann)
            (await Writes($"mutation {{ time_entries(update: {{ id: {id}, note: \"by-ann-{id}\" }}) }}", Ann))
                .Should().Be(can.Update, $"_can.update on #{id} says what the update does");
        (await Writes("mutation { time_entries(delete: { id: 4 }) }", Ann)).Should().BeFalse();
        (await Writes("mutation { time_entries(delete: { id: 3 }) }", Ann)).Should().BeTrue();

        // Exempt: every row, and the write the scope refused ann goes through for eve.
        (await Can(entries, Eve, "time_entries", "data")).Values.Should().AllBeEquivalentTo((true, true));
        (await Writes("mutation { time_entries(update: { id: 4, note: \"by-eve\" }) }", Eve)).Should().BeTrue();

        // Joined read: task_notes is read under an alias beside project_people.
        var nested = await Can(
            "{ project_people(sort: [id_asc]) { data { id task_notes { data { id _can { update delete } } } } } }",
            Ann, "project_people", "data", "task_notes", "data");
        nested.Values.Should().Equal((true, true), (false, false));
        var managed = nested.Single(n => n.Value.Update).Key;
        var member = nested.Single(n => !n.Value.Update).Key;
        (await Writes($"mutation {{ task_notes(update: {{ id: {managed}, body: \"x\" }}) }}", Ann)).Should().BeTrue();
        (await Writes($"mutation {{ task_notes(update: {{ id: {member}, body: \"x\" }}) }}", Ann)).Should().BeFalse();

        // Fail closed without an error: a missing key, and an empty array.
        (await Can("{ memos { data { id _can { update delete } } } }", Ann, "memos", "data"))
            .Values.Should().Equal((false, false));
        (await Can("{ reviews { data { id _can { update delete } } } }", Dan, "reviews", "data"))
            .Values.Should().Equal((false, false));
        (await Writes("mutation { reviews(update: { id: 1, body: \"x\" }) }", Dan)).Should().BeFalse();
        // Control: ann's managed value holds the row's person, so the same row is hers to write.
        (await Can("{ reviews { data { id _can { update delete } } } }", Ann, "reviews", "data"))
            .Values.Should().Equal((true, true));
    }

    /// <summary>The caller's <c>_canCreate</c> answer for a row of <paramref name="table"/> holding <paramref name="values"/>.</summary>
    private static async Task<bool> CanCreate(Host host, string table, string values, Caller caller)
    {
        // The values go as a JSON variable, as a client sends them; written here in the insert's
        // literal form ({ person_id: 1 }) so a case and its insert read alike.
        var json = System.Text.RegularExpressions.Regex.Replace(values, @"(\w+)\s*:", "\"$1\":");
        var (_, body) = await host.QueryAsync(
            $"query($values: JSON) {{ _canCreate(table: \"{table}\", values: $values) }}", caller,
            new { values = JsonDocument.Parse(json).RootElement });
        body.RootElement.TryGetProperty("errors", out _).Should().BeFalse(body.RootElement.GetRawText());
        return body.RootElement.GetProperty("data").GetProperty("_canCreate").GetBoolean();
    }

    /// <summary>
    /// <c>_canCreate</c> answers, before the row exists, what the insert of the same values then
    /// does: each write-scope term admits ann (her own row, a person she manages, a project she
    /// manages) and a row matching none is refused; a column the values leave out matches no
    /// term; eve's exempt grant bypasses the scope; a key the caller's context lacks answers no
    /// rather than failing. On <c>notices</c> the <c>create</c> action needs a grant ann lacks and
    /// eve holds, and the column write deny refuses eve's <c>locked</c>. Nothing is written by
    /// asking.
    /// </summary>
    private static async Task AssertCanCreateAgreesWithTheInsert(Host host)
    {
        var before = Convert.ToInt64(await host.ScalarAsync("SELECT COUNT(*) FROM time_entries"));
        var cases = new (string Values, Caller Caller, bool Expected)[]
        {
            ("{ person_id: 1, project_id: 99 }", Ann, true),   // own row
            ("{ person_id: 2, project_id: 99 }", Ann, true),   // a person ann manages
            ("{ person_id: 3, project_id: 10 }", Ann, true),   // a project ann manages
            ("{ person_id: 3, project_id: 20 }", Ann, false),  // a project she is only a member of
            ("{ person_id: 3, project_id: 20 }", Eve, true),   // exempt grant
            ("{ person_id: 3, project_id: 20 }", Dan, false),
        };
        foreach (var (values, caller, expected) in cases)
            (await CanCreate(host, "time_entries", values, caller)).Should().Be(expected, $"{caller.Subject} {values}");
        Convert.ToInt64(await host.ScalarAsync("SELECT COUNT(*) FROM time_entries")).Should().Be(before, "asking writes nothing");

        foreach (var (values, caller, expected) in cases)
        {
            var insert = $"mutation {{ time_entries(insert: {values.TrimEnd('}', ' ')}, note: \"by-{caller.Subject}\" }}) }}";
            if (expected)
                await host.OkAsync(insert, caller);
            else
                await host.DeniedAsync(insert, caller);
        }

        // A column the values leave out matches no term: the managed project alone admits the row,
        // the person alone (one ann does not manage) does not, and nothing admits an empty row.
        (await CanCreate(host, "time_entries", "{ project_id: 10 }", Ann)).Should().BeTrue();
        (await CanCreate(host, "time_entries", "{ person_id: 3 }", Ann)).Should().BeFalse();
        (await CanCreate(host, "time_entries", "{ }", Ann)).Should().BeFalse();

        // A missing context key: no, not an error, and the insert is refused.
        (await CanCreate(host, "memos", "{ person_id: 1 }", Ann)).Should().BeFalse();
        await host.DeniedAsync("mutation { memos(insert: { person_id: 1, body: \"x\" }) }", Ann, MissingKey);

        // Policy: the create action and the column write rules for the columns named.
        (await CanCreate(host, "notices", "{ body: \"x\" }", Ann)).Should().BeFalse();
        (await CanCreate(host, "notices", "{ body: \"x\" }", Eve)).Should().BeTrue();
        (await CanCreate(host, "notices", "{ body: \"x\", locked: true }", Eve)).Should().BeFalse();
        var (_, annNotice) = await host.QueryAsync("mutation { notices(insert: { body: \"by-ann\" }) }", Ann);
        annNotice.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()
            .Should().Be(BifrostExecutionError.AccessDeniedCode, annNotice.RootElement.GetRawText());
        // The insert refuses a write-denied column at its own door (COLUMN_READ_ONLY) before the
        // policy transformer would; either way it is refused and writes nothing.
        var (_, lockedNotice) = await host.QueryAsync("mutation { notices(insert: { body: \"locked\", locked: true }) }", Eve);
        lockedNotice.RootElement.TryGetProperty("errors", out _).Should().BeTrue(lockedNotice.RootElement.GetRawText());
        Convert.ToInt64(await host.ScalarAsync("SELECT COUNT(*) FROM notices WHERE body = 'locked'")).Should().Be(0);
        await host.OkAsync("mutation { notices(insert: { body: \"by-eve\" }) }", Eve);

        // A string literal of JSON text is the same question as the variable.
        var (_, literal) = await host.QueryAsync(
            "{ _canCreate(table: \"time_entries\", values: \"{\\\"person_id\\\": 2, \\\"project_id\\\": 99}\") }", Ann);
        literal.RootElement.GetProperty("data").GetProperty("_canCreate").GetBoolean().Should().BeTrue(literal.RootElement.GetRawText());

        // An unknown table, or a field the table does not have, is a sanitized miss.
        var (_, unknown) = await host.QueryAsync("{ _canCreate(table: \"no_such_table\") }", Ann);
        unknown.RootElement.GetProperty("errors")[0].GetProperty("message").GetString()
            .Should().Be("The requested table was not found.");
        var (_, badField) = await host.QueryAsync("{ _canCreate(table: \"time_entries\", values: \"{\\\"no_such_field\\\": 1}\") }", Ann);
        badField.RootElement.GetProperty("errors")[0].GetProperty("message").GetString()
            .Should().Be("A field in values is not a column of the requested table.");
    }

    /// <summary>
    /// data.md §5's case: ann creates a project, the database fills its key, and the trigger
    /// makes ann its manager in the same statement, so the row is in her scope only as written.
    /// Driven through the single insert, <c>_batch</c>, <c>save</c> and the intent executor. The
    /// control owner (cat) gets the trigger's membership row instead: refused ACCESS_DENIED, the
    /// project and the trigger's row both rolled back, and no observer hears of it.
    /// </summary>
    private static async Task AssertProjectInsertsAreJudgedAsWritten(Host host)
    {
        async Task<long> Count(string where)
            => Convert.ToInt64(await host.ScalarAsync($"SELECT COUNT(*) FROM projects p WHERE {where}"));

        await host.OkAsync("mutation { projects(insert: { owner_id: 1, name: \"single\" }) }", Ann);
        await host.OkAsync(
            "mutation { projects_batch(actions: [{ insert: { owner_id: 1, name: \"batch-1\" } }, " +
            "{ insert: { owner_id: 1, name: \"batch-2\" } }]) }", Ann);
        await host.OkAsync("mutation { projects(save: { owner_id: 1, name: \"save\" }) }", Ann);
        var intent = await host.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "projects",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["owner_id"] = 1, ["name"] = "intent" },
            UserContext = new Dictionary<string, object?> { ["person_id"] = 1, ["roles"] = new[] { "member" } },
        });
        intent.AffectedRows.Should().Be(1);
        (await Count("EXISTS (SELECT 1 FROM project_people pp WHERE pp.project_id = p.id AND pp.person_id = 1)"))
            .Should().Be(5, "every project ann created made her its manager");

        await host.DeniedAsync("mutation { projects(insert: { owner_id: 3, name: \"x-single\" }) }", Ann);
        await host.DeniedAsync(
            "mutation { projects_batch(actions: [{ insert: { owner_id: 1, name: \"x-batch-1\" } }, " +
            "{ insert: { owner_id: 3, name: \"x-batch-2\" } }]) }", Ann);
        await host.DeniedAsync("mutation { projects(save: { owner_id: 3, name: \"x-save\" }) }", Ann);
        var refused = () => host.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "projects",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["owner_id"] = 3, ["name"] = "x-intent" },
            UserContext = new Dictionary<string, object?> { ["person_id"] = 1, ["roles"] = new[] { "member" } },
        });
        (await refused.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);

        (await Count("p.name LIKE 'x-%'")).Should().Be(0, "every refused insert rolled back, the in-scope batch row too");
        Convert.ToInt64(await host.ScalarAsync("SELECT COUNT(*) FROM project_people WHERE person_id = 3"))
            .Should().Be(0, "the trigger's membership row rolled back with the project");
        host.Observed.Where(o => o.Table == "projects").Select(o => o.Name)
            .Should().BeEquivalentTo(new[] { "single", "batch-1", "batch-2", "save", "intent" },
                "observers hear committed inserts only");
    }

    /// <summary>
    /// The seam pgwire, OData and gRPC write through, driven with ann's context directly: an
    /// out-of-scope update is refused with the access-denied code and changes nothing; an
    /// in-scope one writes one row.
    /// </summary>
    private static async Task AssertIntentWritesAreScoped(Host host)
    {
        var writes = host.Services.GetRequiredService<IMutationIntentExecutor>();
        var ann = new Dictionary<string, object?> { ["person_id"] = 1, ["roles"] = new[] { "member" } };

        var refused = () => writes.ExecuteAsync(new MutationIntent
        {
            Table = "time_entries",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["id"] = 4, ["note"] = "by-adapter" },
            UserContext = ann,
        });
        (await refused.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await host.ScalarAsync("SELECT note FROM time_entries WHERE id = 4")).Should().Be("cat-member-project");

        var ok = await writes.ExecuteAsync(new MutationIntent
        {
            Table = "time_entries",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["id"] = 3, ["note"] = "by-adapter" },
            UserContext = ann,
        });
        ok.AffectedRows.Should().Be(1);
        (await host.ScalarAsync("SELECT note FROM time_entries WHERE id = 3")).Should().Be("by-adapter");
    }

    internal sealed record Caller(string Subject, string Email);

    /// <summary>Records every insert the post-commit observers are told of.</summary>
    private sealed class RecordingObserver : IMutationObserver
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string Table, string? Name)> _inserts = new();

        public IReadOnlyCollection<(string Table, string? Name)> Inserts => _inserts.ToArray();

        public ValueTask OnMutationAsync(MutationObserverContext context)
        {
            if (context.MutationType == MutationType.Insert)
                _inserts.Enqueue((context.Table.DbName,
                    context.Data.TryGetValue("name", out var name) ? name?.ToString() : null));
            return ValueTask.CompletedTask;
        }
    }

    private static ClaimsPrincipal Principal(string subject, string email)
        => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, subject),
            new Claim(ClaimTypes.Email, email),
        }, "test"));

    /// <summary>A scratch database behind <c>AddBifrostQL</c> on a test server.</summary>
    internal sealed class Host : IAsyncDisposable
    {
        public static string? SqlServerMaster => SqlServerTestDatabase.ConnectionString;

        private readonly IHost _host;
        private readonly HttpClient _client;
        private readonly string _connectionString;
        private readonly TestDatabase _database;
        private readonly bool _postgres;

        private Host(IHost host, TestDatabase database, bool postgres, RecordingObserver observer)
        {
            _observer = observer;
            _host = host;
            _client = host.GetTestClient();
            _connectionString = database.ConnectionString;
            _postgres = postgres;
            _database = database;
        }

        public IServiceProvider Services => _host.Services;

        /// <summary>The scratch database's connection string, for a test's own side connection.</summary>
        public string ConnectionString => _connectionString;

        /// <summary>Every insert the mutation observers were told of: table and the row's name column.</summary>
        public IReadOnlyCollection<(string Table, string? Name)> Observed => _observer.Inserts;

        private readonly RecordingObserver _observer;

        public static async Task<Host> StartPostgresAsync(string ddl, string[] metadata)
        {
            var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "write_scope");
            await PgExecAsync(database.ConnectionString, ddl);
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, c => new PostgresDbConnFactory(c));
            var observer = new RecordingObserver();
            return new Host(await BuildAsync(database.ConnectionString, "postgres", metadata, observer), database, true, observer);
        }

        public static async Task<Host> StartSqlServerAsync(string[] batches, string[] metadata)
        {
            var database = await TestDatabases.CreateAsync(TestEngine.SqlServer, "write_scope");
            foreach (var batch in batches)
                await SqlExecAsync(database.ConnectionString, batch);
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, c => new SqlServerDbConnFactory(c));
            var observer = new RecordingObserver();
            return new Host(await BuildAsync(database.ConnectionString, "sqlserver", metadata, observer), database, false, observer);
        }

        private static Task<IHost> BuildAsync(string connectionString, string provider, string[] metadata, RecordingObserver observer)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            };
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

            return new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<IMutationObserver>(observer);
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(connectionString)
                        .BindProvider(provider));
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers.TryGetValue("X-Test-User", out var user))
                            context.User = Principal(user.ToString(), context.Request.Headers["X-Test-Email"].ToString());
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
        }

        public async Task<(HttpStatusCode Status, JsonDocument Body)> QueryAsync(string query, Caller caller, object? variables = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
            request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Test-User", caller.Subject);
            request.Headers.Add("X-Test-Email", caller.Email);
            using var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text));
        }

        public async Task OkAsync(string mutation, Caller caller)
        {
            var (_, body) = await QueryAsync(mutation, caller);
            body.RootElement.TryGetProperty("errors", out _).Should().BeFalse(
                $"'{mutation}' is in scope: {body.RootElement.GetRawText()}");
        }

        /// <summary>The refusal: one error, code ACCESS_DENIED, the write-scope message.</summary>
        public async Task DeniedAsync(string mutation, Caller caller, string? message = null)
        {
            var (_, body) = await QueryAsync(mutation, caller);
            body.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue(
                $"'{mutation}' is out of scope: {body.RootElement.GetRawText()}");
            var error = errors[0];
            error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(
                BifrostExecutionError.AccessDeniedCode, body.RootElement.GetRawText());
            error.GetProperty("message").GetString().Should().Be(message ?? "The write is outside the caller's write scope.");
        }

        public async Task<object?> ScalarAsync(string sql)
        {
            if (_postgres)
            {
                await using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, conn);
                var value = await cmd.ExecuteScalarAsync();
                return value is DBNull ? null : value;
            }
            await using var sqlConn = new SqlConnection(_connectionString);
            await sqlConn.OpenAsync();
            await using var sqlCmd = new SqlCommand(sql, sqlConn);
            var result = await sqlCmd.ExecuteScalarAsync();
            return result is DBNull ? null : result;
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            await _database.DisposeAsync();
        }

        private static async Task PgExecAsync(string cs, string sql)
        {
            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private static async Task SqlExecAsync(string cs, string sql)
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
