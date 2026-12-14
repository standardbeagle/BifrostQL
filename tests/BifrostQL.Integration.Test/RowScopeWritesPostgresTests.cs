using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Row-scoped writes on PostgreSQL through <c>/graphql</c>, with the caller's keys loaded by
/// <c>user-context-function</c>:
/// <list type="bullet">
/// <item>an <c>insert-only</c> <c>auto-filter</c> alternative lets a <c>save</c> create a parent
/// and its children in one transaction while the parent-id claim (built at sign-in) does not hold
/// the new parent, and admits nothing else;</item>
/// <item><c>write-scope-message</c> answers both row-scope refusals, <c>auto-filter</c> and
/// <c>policy-write-scope</c>, with the table's sentence.</item>
/// </list>
/// </summary>
public sealed class RowScopeWritesPostgresTests
{
    private const string TimeSentence =
        "You can't change this time. You can change your own time, the time of people you manage and time on projects you manage; ask an Administrator for anyone else's.";
    private const string ExpenseSentence =
        "You can't change this expense. You can change your own expenses, those of people you manage and those on projects you manage; ask an Administrator for anyone else's.";

    private static readonly Caller Ann = new("ann", "ann@example.com");

    private const string Ddl =
        """
        CREATE TABLE people (id int PRIMARY KEY, email text NOT NULL, auth_subject text NOT NULL,
            reports int[] NOT NULL DEFAULT '{}');
        INSERT INTO people VALUES (1, 'ann@example.com', 'ann', '{}'), (2, 'bob@example.com', 'bob', '{}');
        CREATE TABLE projects (id serial PRIMARY KEY, name text NOT NULL);
        CREATE TABLE project_fees (id serial PRIMARY KEY, project_id int NOT NULL REFERENCES projects(id),
            created_by int NOT NULL, name text NOT NULL);
        CREATE TABLE project_people (id serial PRIMARY KEY, project_id int NOT NULL, person_id int NOT NULL,
            manages boolean NOT NULL DEFAULT false);
        CREATE TABLE time_entries (id serial PRIMARY KEY, person_id int NOT NULL, project_id int NOT NULL, hours int NOT NULL);
        INSERT INTO project_people (project_id, person_id, manages) VALUES (10, 1, true);
        INSERT INTO time_entries (person_id, project_id, hours) VALUES (1, 99, 1), (2, 10, 2), (2, 20, 3);
        CREATE TABLE expenses (id serial PRIMARY KEY, person_id int NOT NULL, amount int NOT NULL);
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (person_id int, roles text[], report_project_ids int[], visible_person_ids int[]) LANGUAGE sql STABLE AS $fn$
          SELECT p.id, ARRAY['member']::text[], p.reports, ARRAY[p.id] FROM people p
          WHERE p.auth_subject = p_subject AND p.email = p_email
        $fn$;
        """;

    private static readonly string[] Metadata =
    {
        ":root { user-context-function: public.sign_in_context; policy-admin-role: admin }",
        "public.project_fees { auto-filter: project_id:report_project_ids | insert-only created_by:person_id }",
        "public.time_entries { policy-write-scope: person_id = {person_id} | project_id in public.project_people(project_id: person_id = {person_id}, manages); " +
        $"write-scope-message: `{TimeSentence}` }}",
        $"public.expenses {{ auto-filter: person_id:visible_person_ids; write-scope-message: `{ExpenseSentence}` }}",
    };

    private static Task<Host> StartAsync() => Host.StartPostgresAsync(Ddl, Metadata);

    private const string SaveProjectWithFees =
        "mutation { projects(save: { name: \"new\", project_fees: [{ created_by: 1, name: \"setup\" }, { created_by: CREATOR, name: \"travel\" }] }) }";

    [SkippableFact]
    public async Task Postgres_ASaveCreatesAParentAndTwoChildren_UnderTheInsertOnlyAlternative()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await StartAsync();

        await host.OkAsync(SaveProjectWithFees.Replace("CREATOR", "1"), Ann);

        (await host.ScalarAsync("SELECT string_agg(f.name, ',' ORDER BY f.id) FROM project_fees f JOIN projects p ON p.id = f.project_id WHERE p.name = 'new'"))
            .Should().Be("setup,travel");
    }

    [SkippableFact]
    public async Task Postgres_AChildNamingAnotherCreator_RollsTheWholeSaveBack()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await StartAsync();

        var (_, body) = await host.QueryAsync(SaveProjectWithFees.Replace("CREATOR", "2"), Ann);

        Code(body).Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await host.ScalarAsync("SELECT count(*) FROM projects")).Should().Be(0L);
        (await host.ScalarAsync("SELECT count(*) FROM project_fees")).Should().Be(0L);
    }

    [SkippableFact]
    public async Task Postgres_WithTheClaimStillEmpty_TheCreatorCannotRead_Update_OrDelete_AndWithTheParentInIt_Can()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await StartAsync();
        await host.OkAsync(SaveProjectWithFees.Replace("CREATOR", "1"), Ann);
        var feeIds = await FeeIdsAsync(host);

        (await ReadFeesAsync(host)).Should().BeEmpty();
        await host.QueryAsync($"mutation {{ project_fees(update: {{ id: {feeIds[0]}, name: \"changed\" }}) }}", Ann);
        await host.QueryAsync($"mutation {{ project_fees(delete: {{ id: {feeIds[1]} }}) }}", Ann);
        (await host.ScalarAsync("SELECT string_agg(name, ',' ORDER BY id) FROM project_fees")).Should().Be("setup,travel");

        await host.ScalarAsync("UPDATE people SET reports = ARRAY(SELECT id FROM projects) WHERE id = 1");

        (await ReadFeesAsync(host)).Should().Equal(feeIds);
        await host.OkAsync($"mutation {{ project_fees(update: {{ id: {feeIds[0]}, name: \"changed\" }}) }}", Ann);
        await host.OkAsync($"mutation {{ project_fees(delete: {{ id: {feeIds[1]} }}) }}", Ann);
        (await host.ScalarAsync("SELECT string_agg(name, ',' ORDER BY id) FROM project_fees")).Should().Be("changed");
    }

    [SkippableFact]
    public async Task Postgres_BothRowScopeRefusals_AnswerTheTablesSentence_AndWriteNothing()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await StartAsync();

        // policy-write-scope: bob's time on project 20, which ann does not manage.
        await host.DeniedAsync("mutation { time_entries(update: { id: 3, hours: 9 }) }", Ann, TimeSentence);
        await host.DeniedAsync("mutation { time_entries(insert: { person_id: 2, project_id: 20, hours: 4 }) }", Ann, TimeSentence);
        await host.DeniedAsync(
            "mutation { time_entries_batch(actions: [{ update: { id: 1, hours: 5 } }, { update: { id: 3, hours: 9 } }]) }", Ann, TimeSentence);
        // auto-filter: an expense for bob.
        await host.DeniedAsync("mutation { expenses(insert: { person_id: 2, amount: 5 }) }", Ann, ExpenseSentence);

        (await host.ScalarAsync("SELECT string_agg(id || ':' || hours, ',' ORDER BY id) FROM time_entries")).Should().Be("1:1,2:2,3:3");
        (await host.ScalarAsync("SELECT count(*) FROM expenses")).Should().Be(0L);

        // Control: bob's time on project 10, which ann manages, is in scope.
        await host.OkAsync("mutation { time_entries(update: { id: 2, hours: 7 }) }", Ann);
    }

    private static async Task<List<int>> FeeIdsAsync(Host host)
    {
        var text = (string?)await host.ScalarAsync("SELECT string_agg(id::text, ',' ORDER BY id) FROM project_fees");
        return text!.Split(',').Select(int.Parse).ToList();
    }

    private static async Task<List<int>> ReadFeesAsync(Host host)
    {
        var (_, body) = await host.QueryAsync("{ project_fees(sort: [id_asc]) { data { id } } }", Ann);
        body.RootElement.TryGetProperty("errors", out _).Should().BeFalse(body.RootElement.GetRawText());
        return body.RootElement.GetProperty("data").GetProperty("project_fees").GetProperty("data")
            .EnumerateArray().Select(row => row.GetProperty("id").GetInt32()).ToList();
    }

    private static string? Code(JsonDocument body)
        => body.RootElement.TryGetProperty("errors", out var errors)
            ? errors[0].GetProperty("extensions").GetProperty("code").GetString()
            : null;
}
