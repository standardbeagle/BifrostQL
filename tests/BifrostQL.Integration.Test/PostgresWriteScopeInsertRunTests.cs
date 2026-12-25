using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A run of inserts in a <c>&lt;table&gt;_batch</c> on a table with <c>policy-write-scope</c>
/// shares its INSERT and is judged as a run, and answers what the rows would answer one by one:
/// each judged right after it is written, by the memberships that exist then.
/// </summary>
public sealed class PostgresWriteScopeInsertRunTests : IAsyncLifetime
{
    // An entry's note is an instruction to its triggers, so one row of a run can change what
    // another row's check reads.
    private const string Ddl =
        """
        CREATE TABLE members (project_id INT NOT NULL, person_id TEXT NOT NULL, manages BOOLEAN NOT NULL, PRIMARY KEY (project_id, person_id));
        CREATE TABLE entries (
            id SERIAL PRIMARY KEY, account_id TEXT NOT NULL, person_id TEXT NOT NULL DEFAULT 'zoe',
            project_id INT NULL DEFAULT 1, note TEXT, minutes INT NOT NULL DEFAULT 15);
        CREATE TABLE plain (id SERIAL PRIMARY KEY, project_id INT NOT NULL, note TEXT);
        CREATE TABLE single (id SERIAL PRIMARY KEY, project_id INT NOT NULL);
        CREATE TABLE pairs (a INT, b UUID, project_id INT NOT NULL, PRIMARY KEY (a, b));
        CREATE TABLE lines (project_id INT, line_no SERIAL, note TEXT, PRIMARY KEY (project_id, line_no));
        CREATE TABLE numbered (project_id INT, line_no INT, PRIMARY KEY (project_id, line_no));
        CREATE FUNCTION before_line() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN NEW.line_no := NEW.line_no + 100; RETURN NEW; END $$;
        CREATE TRIGGER numbered_before BEFORE INSERT ON numbered FOR EACH ROW EXECUTE FUNCTION before_line();
        CREATE FUNCTION before_entry() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN IF NEW.note = 'move to 5' THEN NEW.project_id := 5; END IF; RETURN NEW; END $$;
        CREATE TRIGGER entries_before BEFORE INSERT ON entries FOR EACH ROW EXECUTE FUNCTION before_entry();
        CREATE FUNCTION after_entry() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN
                IF NEW.note = 'grant 5' THEN INSERT INTO members VALUES (5, 'mia', true); END IF;
                IF NEW.note = 'revoke 1' THEN DELETE FROM members WHERE project_id = 1; END IF;
                IF NEW.note = 'move earlier' THEN UPDATE entries SET project_id = 5 WHERE id < NEW.id; END IF;
                RETURN NULL;
            END $$;
        CREATE TRIGGER entries_after AFTER INSERT ON entries FOR EACH ROW EXECUTE FUNCTION after_entry();
        CREATE TABLE change_history (
            id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL, op TEXT NOT NULL,
            actor TEXT NULL, changed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            before JSONB NULL, after JSONB NULL, changed_columns JSONB NULL, account_id TEXT);
        INSERT INTO members VALUES (1, 'mia', true), (2, 'mia', true), (3, 'mia', false), (4, 'zoe', true);
        """;

    private const string OnManagedProjects = "project_id in public.members(project_id: person_id = {user_id}, manages)";

    private static readonly string[] Metadata =
    {
        ":root { history-table: public.change_history; user-audit-key: user_id }",
        $"public.entries {{ tenant-filter: account_id; history: enabled; batch-max-size: 1000; policy-write-scope: person_id = {{user_id}} | {OnManagedProjects}; policy-write-scope-exempt: entries.any }}",
        $"public.plain {{ batch-max-size: 1000; policy-write-scope: {OnManagedProjects} }}",
        $"public.single {{ bulk-batch-threshold: 0; policy-write-scope: {OnManagedProjects} }}",
        $"public.lines {{ policy-write-scope: {OnManagedProjects} }}",
        $"public.numbered {{ policy-write-scope: {OnManagedProjects} }}",
        $"public.pairs {{ policy-write-scope: {OnManagedProjects} }}",
    };

    private PostgresGraphQlHost? _host;
    private NpgsqlStatements? _statements;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("scope_runs", Ddl, Metadata);
        _statements = new NpgsqlStatements(new NpgsqlConnectionStringBuilder(_host.ConnectionString).Database!);
    }

    public async Task DisposeAsync()
    {
        _statements?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    [SkippableFact]
    public async Task A_run_with_history_takes_one_insert_and_one_scope_check()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var rows = Enumerable.Range(0, 300).Select(i => i % 3 == 0
            ? $"person_id: \"mia\", project_id: 9, note: \"n{i}\""
            : $"person_id: \"zoe\", project_id: {i % 3}, note: \"n{i}\"");

        PostgresGraphQlHost.AssertNoErrors(await Batch("entries", rows.ToArray()));

        (await _host!.CountAsync("SELECT count(*) FROM entries")).Should().Be(300);
        (await _host.CountAsync("SELECT count(*) FROM change_history WHERE op = 'insert'")).Should().Be(300);
        _statements!.Count("INSERT INTO", "\"entries\"").Should().Be(1);
        _statements.Count("INSERT INTO", "\"change_history\"").Should().Be(1);
        _statements.Count("SELECT", "\"entries\"").Should().Be(2, "one scope check and one read-back for the history");
    }

    [SkippableFact]
    public async Task A_run_without_history_takes_one_insert()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("plain", Enumerable.Repeat("project_id: 1", 200).ToArray()));

        (await _host!.CountAsync("SELECT count(*) FROM plain")).Should().Be(200);
        _statements!.Count("INSERT INTO", "\"plain\"").Should().Be(1);
        _statements.Count("SELECT", "\"plain\"").Should().Be(1);
    }

    [SkippableFact]
    public async Task A_threshold_of_zero_writes_the_rows_one_by_one()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("single", "project_id: 1", "project_id: 2"));

        _statements!.Count("INSERT INTO", "\"single\"").Should().Be(2);
    }

    /// <summary>More scoped values than one statement of the check before the run takes.</summary>
    [SkippableFact]
    public async Task Every_distinct_value_is_checked()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        await ExecuteAsync("INSERT INTO members SELECT n, 'mia', true FROM generate_series(100, 219) n");
        var rows = Enumerable.Range(100, 120).Select(n => $"project_id: {n}").ToArray();

        PostgresGraphQlHost.AssertNoErrors(await Batch("plain", rows));
        _statements!.Count("INSERT INTO", "\"plain\"").Should().Be(1);

        await ExecuteAsync("DELETE FROM members WHERE project_id = 217");
        await AssertRefusedAsync(await Batch("plain", rows), 117, "plain", expectedRows: 120);
    }

    [SkippableFact]
    public async Task A_composite_key_is_checked_by_all_its_parts()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        const string id = "7a0c5c0e-3d0b-4c39-9d0a-5a3f7f3f1b01";

        PostgresGraphQlHost.AssertNoErrors(await Batch("pairs",
            $"a: 1, b: \"{id}\", project_id: 1", $"a: 2, b: \"{id}\", project_id: 2"));

        _statements!.Count("INSERT INTO", "\"pairs\"").Should().Be(1);
    }

    /// <summary>A composite key must be written in full, and stored as written, for a batch as for a single insert.</summary>
    [SkippableTheory]
    [InlineData("lines", "project_id: 1", "project_id: 1")]
    [InlineData("numbered", "project_id: 1, line_no: 2", "project_id: 1, line_no: 3")]
    public async Task A_composite_key_the_caller_did_not_write_is_refused(string table, string row, string next)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertRefusedAsync(await Batch(table, row), 0, table);
        await AssertRefusedAsync(await Batch(table, row, next), 0, table);
    }

    [SkippableTheory]
    [InlineData("project_id: 9")]
    [InlineData("project_id: 3")]
    [InlineData("project_id: 4")]
    public async Task A_row_out_of_scope_is_named_and_nothing_is_kept(string outOfScope)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await Batch("entries",
            "person_id: \"zoe\", project_id: 1", $"person_id: \"zoe\", {outOfScope}", "person_id: \"mia\", project_id: 9");

        await AssertRefusedAsync(reply, 1, "entries");
        (await _host!.CountAsync("SELECT count(*) FROM change_history")).Should().Be(0);
    }

    /// <summary>
    /// A later row's trigger makes the caller a manager of the earlier row's project, so one check
    /// after the whole run would find every row in scope.
    /// </summary>
    [SkippableTheory]
    [InlineData("person_id: \"zoe\", project_id: 5")]
    [InlineData("person_id: \"zoe\", project_id: 1, note: \"move to 5\"")]
    public async Task A_membership_a_later_row_grants_does_not_admit_an_earlier_row(string earlier)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await Batch("entries", earlier, "person_id: \"mia\", project_id: 9, note: \"grant 5\"");

        await AssertRefusedAsync(reply, 0, "entries");
        (await _host!.CountAsync("SELECT count(*) FROM members WHERE project_id = 5")).Should().Be(0);
    }

    [SkippableFact]
    public async Task A_membership_an_earlier_row_grants_admits_a_later_row()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("entries",
            "person_id: \"mia\", project_id: 9, note: \"grant 5\"", "person_id: \"zoe\", project_id: 5"));

        (await _host!.CountAsync("SELECT count(*) FROM entries")).Should().Be(2);
        (await _host.CountAsync("SELECT count(*) FROM change_history")).Should().Be(2);
    }

    /// <summary>The earlier row was in scope when it was written; what a later row does is no refusal of it.</summary>
    [SkippableTheory]
    [InlineData("revoke 1")]
    [InlineData("move earlier")]
    public async Task What_a_later_row_changes_does_not_refuse_an_earlier_row(string later)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("entries",
            "person_id: \"zoe\", project_id: 1", $"person_id: \"mia\", project_id: 9, note: \"{later}\""));

        (await _host!.CountAsync("SELECT count(*) FROM entries")).Should().Be(2);
    }

    [SkippableFact]
    public async Task A_scoped_column_the_database_fills_is_judged_as_stored()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("entries", "minutes: 5", "minutes: 6"));
        (await _host!.CountAsync("SELECT count(*) FROM entries WHERE project_id = 1 AND person_id = 'zoe'")).Should().Be(2);

        await AssertRefusedAsync(
            await Batch("entries", "minutes: 7", "person_id: \"zoe\", project_id: null"), 1, "entries", expectedRows: 2);
    }

    [SkippableFact]
    public async Task An_exempt_caller_is_not_checked()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await BatchAs("entries.any", "entries",
            "person_id: \"zoe\", project_id: 9", "person_id: \"zoe\", project_id: 8"));

        _statements!.Count("INSERT INTO", "\"entries\"").Should().Be(1);
    }

    private async Task AssertRefusedAsync(JsonDocument reply, int index, string table, int expectedRows = 0)
    {
        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be("ACCESS_DENIED");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(index);
        (await _host!.CountAsync($"SELECT count(*) FROM {table}")).Should().Be(expectedRows);
    }

    private Task<JsonDocument> Batch(string table, params string[] rows) => BatchAs(null, table, rows);

    private async Task<JsonDocument> BatchAs(string? role, string table, params string[] rows)
    {
        var headers = new List<(string, string)> { ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a") };
        if (role is not null) headers.Add(("X-Test-Role", role));
        var actions = string.Join(",", rows.Select(r => $"{{ insert: {{ {r} }} }}"));
        return (await _host!.SendAsync($"mutation {{ {table}_batch(actions: [{actions}]) }}", headers.ToArray())).Body;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_host!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
