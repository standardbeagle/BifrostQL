using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A run of updates or deletes in a <c>&lt;table&gt;_batch</c> on a table with
/// <c>policy-write-scope</c> shares its statement and is judged as a run, and answers what the rows
/// would answer one by one: each judged, as stored and as updated, by the memberships that exist at
/// its own turn.
/// </summary>
public sealed class PostgresWriteScopeWriteRunTests : IAsyncLifetime
{
    // A row's note is an instruction to its triggers, so one row of a run can change what another
    // row's check reads.
    private const string Ddl =
        """
        CREATE TABLE members (project_id INT NOT NULL, person_id TEXT NOT NULL, manages BOOLEAN NOT NULL, title TEXT, PRIMARY KEY (project_id, person_id));
        CREATE TABLE entries (id INT PRIMARY KEY, account_id TEXT NOT NULL, person_id TEXT NOT NULL, project_id INT NULL, note TEXT);
        CREATE TABLE plain (id INT PRIMARY KEY, project_id INT NOT NULL, note TEXT);
        CREATE TABLE single (id INT PRIMARY KEY, project_id INT NOT NULL, note TEXT);
        CREATE TABLE archived (id INT PRIMARY KEY, project_id INT NOT NULL, note TEXT, deleted_at TIMESTAMPTZ NULL);
        CREATE TABLE pairs (a INT, b UUID, project_id INT NOT NULL, person_id TEXT NOT NULL, PRIMARY KEY (a, b));
        CREATE TABLE seats (id INT PRIMARY KEY, project_id INT NOT NULL, person_id TEXT NOT NULL, manages BOOLEAN NOT NULL);
        CREATE TABLE roster (
            id INT PRIMARY KEY, project_id INT NOT NULL, person_id TEXT NOT NULL, role TEXT NOT NULL,
            manages BOOLEAN GENERATED ALWAYS AS (role = 'owner') STORED);
        CREATE TABLE leads (id INT PRIMARY KEY, project_id INT NOT NULL, person_id TEXT NOT NULL, role TEXT NOT NULL);
        CREATE VIEW led AS SELECT project_id, person_id FROM leads WHERE role = 'owner';
        CREATE TABLE stamped (id INT PRIMARY KEY, project_id INT NOT NULL, note TEXT, created_at TIMESTAMPTZ NULL);
        CREATE COLLATION any_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
        CREATE TABLE badges (person_id TEXT COLLATE any_case, n INT, note TEXT, PRIMARY KEY (person_id, n));
        CREATE TABLE boards (id UUID PRIMARY KEY, note TEXT);
        CREATE TABLE board_members (board_id UUID, person_id TEXT, PRIMARY KEY (board_id, person_id));
        CREATE TABLE versioned (id INT PRIMARY KEY, project_id INT NOT NULL, note TEXT, version INT NOT NULL);
        CREATE TABLE decimal_versioned (id INT PRIMARY KEY, project_id INT NOT NULL, note TEXT, version NUMERIC(9, 1) NOT NULL);
        CREATE TABLE crews (id INT PRIMARY KEY, region BYTEA NOT NULL, person_id TEXT NOT NULL, manages BOOLEAN NOT NULL);
        CREATE TABLE teams (id INT PRIMARY KEY, region_id INT NOT NULL, note TEXT, UNIQUE (id, region_id));
        CREATE TABLE team_members (
            person_id TEXT, team_id INT, region_id INT NOT NULL, PRIMARY KEY (person_id, team_id),
            FOREIGN KEY (team_id, region_id) REFERENCES teams (id, region_id) ON UPDATE CASCADE);
        CREATE TABLE nodes (id INT PRIMARY KEY, code TEXT NOT NULL UNIQUE, parent_code TEXT REFERENCES nodes (code) ON UPDATE CASCADE);
        CREATE TABLE node_members (code TEXT, person_id TEXT, PRIMARY KEY (code, person_id));
        CREATE TABLE chairs (project_id INT, id INT, person_id TEXT NOT NULL, manages BOOLEAN NOT NULL, PRIMARY KEY (project_id, id)) PARTITION BY LIST (project_id);
        CREATE TABLE chairs_1 PARTITION OF chairs FOR VALUES IN (1);
        CREATE FUNCTION after_write() RETURNS trigger LANGUAGE plpgsql AS
            $$
            DECLARE told TEXT := CASE WHEN TG_OP = 'DELETE' THEN OLD.note ELSE NEW.note END;
                    this INT := CASE WHEN TG_OP = 'DELETE' THEN OLD.id ELSE NEW.id END;
            BEGIN
                IF told = 'grant 5' THEN INSERT INTO members VALUES (5, 'mia', true) ON CONFLICT DO NOTHING; END IF;
                IF told = 'revoke 1' THEN DELETE FROM members WHERE project_id = 1; END IF;
                IF told = 'move next' THEN
                    EXECUTE format('UPDATE %I SET project_id = 5, note = NULL WHERE id = $1', TG_TABLE_NAME) USING this + 1;
                END IF;
                RETURN NULL;
            END $$;
        CREATE TRIGGER entries_after AFTER UPDATE OR DELETE ON entries FOR EACH ROW EXECUTE FUNCTION after_write();
        CREATE TRIGGER plain_after AFTER UPDATE OR DELETE ON plain FOR EACH ROW EXECUTE FUNCTION after_write();
        CREATE TABLE change_history (
            id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL, op TEXT NOT NULL,
            actor TEXT NULL, changed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            before JSONB NULL, after JSONB NULL, changed_columns JSONB NULL, account_id TEXT);
        INSERT INTO members VALUES (1, 'mia', true), (1, 'zoe', false), (2, 'mia', true), (3, 'mia', false), (4, 'zoe', true);
        INSERT INTO entries SELECT i, 'acct-a', 'zoe', 1 + i % 2, 'n' FROM generate_series(1, 500) i;
        INSERT INTO entries VALUES
            (901, 'acct-a', 'mia', 9, 'n'), (902, 'acct-a', 'zoe', 9, 'n'), (903, 'acct-a', 'zoe', 5, 'n'),
            (904, 'acct-b', 'mia', 1, 'n'), (905, 'acct-a', 'zoe', NULL, 'n'), (906, 'acct-a', 'zoe', 1, 'revoke 1'),
            (907, 'acct-a', 'zoe', 1, 'n'), (908, 'acct-a', 'zoe', 1, 'n');
        INSERT INTO plain SELECT i, 1 + i % 2, 'n' FROM generate_series(1, 200) i;
        INSERT INTO plain VALUES (901, 9, 'n'), (903, 5, 'n'), (906, 1, 'revoke 1'), (907, 1, 'n'), (908, 1, 'n');
        INSERT INTO single VALUES (1, 1, 'n'), (2, 1, 'n');
        INSERT INTO archived VALUES (1, 1, 'n', NULL), (2, 2, 'n', NULL), (3, 9, 'n', NULL), (4, 1, 'n', now());
        INSERT INTO seats VALUES (1, 1, 'mia', true), (2, 1, 'zoe', false), (3, 1, 'mia', false);
        INSERT INTO roster VALUES (1, 1, 'mia', 'owner'), (2, 1, 'zoe', 'x'), (3, 1, 'mia', 'x');
        INSERT INTO leads VALUES (1, 1, 'mia', 'owner'), (2, 1, 'zoe', 'x'), (3, 1, 'mia', 'x');
        INSERT INTO stamped VALUES (1, 1, 'n', NULL), (2, 9, 'n', NULL);
        INSERT INTO badges VALUES ('mia', 1, 'n'), ('mia', 2, 'n');
        INSERT INTO boards SELECT ('00000000-0000-0000-0000-00000000000' || i)::uuid, 'n' FROM generate_series(1, 2) i;
        INSERT INTO board_members SELECT id, 'mia' FROM boards;
        INSERT INTO versioned VALUES (1, 1, 'n', 1), (2, 1, 'n', 1), (3, 1, 'n', 2), (4, 1, 'n', 2);
        INSERT INTO decimal_versioned SELECT * FROM versioned;
        INSERT INTO crews VALUES (1, '\x0a', 'zoe', false), (2, '\x0b', 'mia', true), (3, '\x0b', 'zoe', false), (4, '\x0a', 'mia', true);
        INSERT INTO teams VALUES (1, 1, 'n'), (2, 2, 'n'), (3, 1, 'n');
        INSERT INTO team_members VALUES ('mia', 1, 1), ('mia', 2, 2);
        INSERT INTO nodes VALUES (1, 'c1', 'c1'), (2, 'cx', 'c1'), (3, 'c2', 'c2');
        INSERT INTO node_members VALUES ('c1', 'mia'), ('c2', 'mia');
        INSERT INTO chairs VALUES (1, 1, 'mia', true), (1, 2, 'zoe', false), (1, 3, 'mia', false);
        INSERT INTO pairs SELECT i, ('00000000-0000-0000-0000-00000000000' || i)::uuid, 9, 'mia' FROM generate_series(1, 3) i;
        """;

    private const string OnManagedProjects = "project_id in public.members(project_id: person_id = {user_id}, manages)";

    private static readonly string[] Metadata =
    {
        ":root { history-table: public.change_history; user-audit-key: user_id }",
        $"public.entries {{ tenant-filter: account_id; history: enabled; bulk-batch-threshold: 2; batch-max-size: 1000; policy-write-scope: person_id = {{user_id}} | {OnManagedProjects}; policy-write-scope-exempt: entries.any }}",
        $"public.plain {{ bulk-batch-threshold: 2; batch-max-size: 1000; policy-write-scope: {OnManagedProjects}; policy-write-scope-exempt: entries.any }}",
        $"public.single {{ bulk-batch-threshold: 0; policy-write-scope: {OnManagedProjects} }}",
        $"public.members {{ bulk-batch-threshold: 2; policy-write-scope: {OnManagedProjects} }}",
        $"public.archived {{ bulk-batch-threshold: 2; soft-delete: deleted_at; policy-write-scope: {OnManagedProjects} }}",
        "public.seats { bulk-batch-threshold: 2; policy-write-scope: project_id in public.seats(project_id: person_id = {user_id}, manages) }",
        "public.roster { bulk-batch-threshold: 2; policy-write-scope: project_id in public.roster(project_id: person_id = {user_id}, manages) }",
        "public.leads { bulk-batch-threshold: 2; policy-write-scope: project_id in public.led(project_id: person_id = {user_id}) }",
        $"public.stamped {{ bulk-batch-threshold: 2; policy-write-scope: {OnManagedProjects} }}",
        "public.stamped.created_at { populate: created-on }",
        "public.boards { bulk-batch-threshold: 2; policy-write-scope: id in public.board_members(board_id: person_id = {user_id}) }",
        $"public.versioned {{ bulk-batch-threshold: 2; concurrency-token: version; policy-write-scope: {OnManagedProjects} }}",
        $"public.decimal_versioned {{ bulk-batch-threshold: 2; concurrency-token: version; policy-write-scope: {OnManagedProjects} }}",
        "public.crews { bulk-batch-threshold: 2; policy-write-scope: region in public.crews(region: person_id = {user_id}, manages) }",
        "public.teams { bulk-batch-threshold: 2; policy-write-scope: region_id in public.team_members(region_id: person_id = {user_id}) }",
        "public.nodes { bulk-batch-threshold: 2; policy-write-scope: parent_code in public.node_members(code: person_id = {user_id}) }",
        "public.chairs { bulk-batch-threshold: 2; policy-write-scope: project_id in public.chairs_1(project_id: person_id = {user_id}, manages) }",
        "public.chairs_1 { bulk-batch-threshold: 2; policy-write-scope: project_id in public.chairs(project_id: person_id = {user_id}, manages) }",
        "public.badges { bulk-batch-threshold: 2; policy-write-scope: person_id = {user_id} }",
        $"public.pairs {{ bulk-batch-threshold: 2; policy-write-scope: person_id = {{user_id}} | {OnManagedProjects} }}",
    };

    private PostgresGraphQlHost? _host;
    private NpgsqlStatements? _statements;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("scope_writes", Ddl, Metadata);
        _statements = new NpgsqlStatements(new NpgsqlConnectionStringBuilder(_host.ConnectionString).Database!);
    }

    public async Task DisposeAsync()
    {
        _statements?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    [SkippableFact]
    public async Task Runs_with_history_take_one_statement_of_each_kind()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 300).Select(i => $"update: {{ id: {i}, note: \"u{i}\" }}")
            .Concat(Enumerable.Range(301, 200).Select(i => $"delete: {{ id: {i} }}"));

        await AssertAffectedAsync(500, "entries", actions.ToArray());

        AssertShared("entries", updates: 1, deletes: 1);
        _statements!.Count("SELECT", "\"entries\"").Should().Be(6,
            "each run is read for its scope and for its history, and the updated rows are checked and read back");
        _statements.Count("INSERT INTO", "\"change_history\"").Should().Be(2);
        (await _host!.CountAsync("SELECT count(*) FROM entries WHERE note LIKE 'u%'")).Should().Be(300);
        (await _host.CountAsync("SELECT count(*) FROM change_history WHERE op = 'update'")).Should().Be(300);
        (await _host.CountAsync("SELECT count(*) FROM change_history WHERE op = 'delete'")).Should().Be(200);
    }

    [SkippableFact]
    public async Task Runs_without_history_take_one_statement_of_each_kind()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 100).Select(i => $"update: {{ id: {i}, note: \"u{i}\" }}")
            .Concat(Enumerable.Range(101, 100).Select(i => $"delete: {{ id: {i} }}"));

        await AssertAffectedAsync(200, "plain", actions.ToArray());

        AssertShared("plain", updates: 1, deletes: 1);
        _statements!.Count("SELECT", "\"plain\"").Should().Be(3);
    }

    /// <summary>Each row moves to a project of its own: the shared condition reads the new value per row.</summary>
    [SkippableFact]
    public async Task Rows_that_move_to_different_projects_share_a_statement()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(100, "entries",
            Enumerable.Range(1, 100).Select(i => $"update: {{ id: {i}, project_id: {2 - i % 2} }}").ToArray());

        AssertShared("entries", updates: 1);
        (await _host!.CountAsync("SELECT count(*) FROM entries WHERE id <= 100 AND project_id = 2 - id % 2")).Should().Be(100);
    }

    /// <summary>One term of the scope is set, the other keeps the row's stored value.</summary>
    [SkippableFact]
    public async Task A_row_in_scope_by_a_column_it_keeps_may_move_anywhere()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, "pairs",
            "update: { a: 1, b: \"00000000-0000-0000-0000-000000000001\", project_id: 8 }",
            "update: { a: 2, b: \"00000000-0000-0000-0000-000000000002\", project_id: 7 }");

        AssertShared("pairs", updates: 1);
        (await _host!.CountAsync("SELECT count(*) FROM pairs WHERE project_id IN (7, 8)")).Should().Be(2);
    }

    [SkippableFact]
    public async Task Rows_scoped_by_their_own_uuid_key_share_a_statement()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, "boards",
            "update: { id: \"00000000-0000-0000-0000-000000000001\", note: \"x\" }",
            "update: { id: \"00000000-0000-0000-0000-000000000002\", note: \"y\" }");

        AssertShared("boards", updates: 1);
    }

    [SkippableFact]
    public async Task A_run_of_soft_deletes_shares_a_statement()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, "archived", "delete: { id: 1 }", "delete: { id: 2 }");

        AssertShared("archived", updates: 1);
        (await _host!.CountAsync("SELECT count(*) FROM archived WHERE id IN (1, 2) AND deleted_at IS NOT NULL")).Should().Be(2);
    }

    [SkippableFact]
    public async Task An_exempt_caller_is_not_checked()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await BatchAs("entries.any", "plain",
            "update: { id: 901, note: \"x\" }", "update: { id: 903, note: \"y\" }"));

        AssertShared("plain", updates: 1);
        _statements!.Count("SELECT", "\"plain\"").Should().Be(0);
    }

    [SkippableFact]
    public async Task A_threshold_of_zero_writes_the_rows_one_by_one()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, "single", "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }");

        _statements!.Count("WITH applied AS (", "\"single\"").Should().Be(0);
    }

    [SkippableTheory]
    [InlineData("entries", 1, "update: { id: 1, note: \"x\" }", "update: { id: 902, note: \"y\" }")]
    [InlineData("entries", 1, "update: { id: 1, note: \"x\" }", "update: { id: 905, note: \"y\" }")]
    [InlineData("entries", 1, "delete: { id: 1 }", "delete: { id: 902 }", "delete: { id: 903 }")]
    [InlineData("entries", 2, "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }", "delete: { id: 902 }")]
    [InlineData("plain", 1, "update: { id: 1, note: \"x\" }", "update: { id: 901, note: \"y\" }")]
    [InlineData("plain", 0, "delete: { id: 901 }", "delete: { id: 1 }")]
    [InlineData("archived", 1, "delete: { id: 1 }", "delete: { id: 3 }")]
    public async Task A_row_out_of_scope_is_named_and_nothing_is_kept(string table, int index, params string[] actions)
        => await AssertRefusedAsync(index, table, actions);

    [SkippableTheory]
    [InlineData("entries", 1, "update: { id: 1, project_id: 2 }", "update: { id: 2, project_id: 9 }")]
    [InlineData("entries", 1, "update: { id: 1, project_id: 2 }", "update: { id: 2, project_id: 3 }")]
    [InlineData("entries", 1, "update: { id: 1, project_id: 2 }", "update: { id: 2, project_id: null }")]
    [InlineData("entries", 1, "update: { id: 1, project_id: 2 }", "update: { id: 902, project_id: 1 }")]
    [InlineData("entries", 1, "update: { id: 1, person_id: \"zoe\" }", "update: { id: 901, person_id: \"zoe\" }")]
    [InlineData("plain", 1, "update: { id: 1, project_id: 2 }", "update: { id: 2, project_id: 9 }")]
    [InlineData("plain", 0, "update: { id: 901, project_id: 1 }", "update: { id: 2, project_id: 1 }")]
    public async Task A_row_that_moves_is_judged_where_it_was_and_where_it_goes(string table, int index, params string[] actions)
        => await AssertRefusedAsync(index, table, actions);

    /// <summary>Each stretch of updates and deletes takes the shared statements in its turn, between the inserts.</summary>
    [SkippableTheory]
    [InlineData("entries", ", account_id: \"acct-a\", person_id: \"zoe\"")]
    [InlineData("plain", "")]
    public async Task A_batch_with_inserts_shares_the_statements_of_each_stretch(string table, string owner)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(8, table,
            "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }",
            $"insert: {{ id: 2001, project_id: 1, note: \"new\"{owner} }}",
            "update: { id: 2001, note: \"seen\" }", "update: { id: 3, note: \"z\" }", "delete: { id: 4 }", "delete: { id: 5 }",
            $"insert: {{ id: 2002, project_id: 1, note: \"new\"{owner} }}");

        AssertShared(table, updates: 2, deletes: 1);
        (await _host!.CountAsync($"SELECT count(*) FROM {table} WHERE id = 2001 AND note = 'seen'")).Should().Be(1);
    }

    /// <summary>The refusal undoes the inserts and the stretches before it, and names the action by its place in the batch.</summary>
    [SkippableTheory]
    [InlineData("update: { id: 902, note: \"y\" }")]
    [InlineData("update: { id: 5, project_id: 9 }")]
    [InlineData("delete: { id: 902 }")]
    public async Task A_refused_row_after_an_insert_is_named_and_nothing_is_kept(string refused)
        => await AssertRefusedAsync(4, "entries",
            "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }",
            "insert: { id: 2001, project_id: 1, account_id: \"acct-a\", person_id: \"zoe\" }",
            "update: { id: 3, note: \"z\" }", refused);

    [SkippableFact]
    public async Task Rows_that_move_and_rows_that_stay_each_share_a_statement()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(6, "plain",
            "update: { id: 1, project_id: 1 }", "update: { id: 2, project_id: 2 }",
            "update: { id: 3, note: \"x\" }", "update: { id: 4, note: \"y\" }", "delete: { id: 5 }", "delete: { id: 6 }");

        AssertShared("plain", updates: 2, deletes: 1);
    }

    /// <summary>A decimal version stays part of the row's filter, so each one is a run with its own.</summary>
    [SkippableTheory]
    [InlineData("versioned", 1)]
    [InlineData("decimal_versioned", 2)]
    public async Task Rows_of_different_versions_share_statements(string table, int statements)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(4, table,
            "update: { id: 1, note: \"a\", version: 1 }", "update: { id: 2, note: \"b\", version: 1 }",
            "update: { id: 3, note: \"c\", version: 2 }", "update: { id: 4, note: \"d\", version: 2 }");

        AssertShared(table, updates: statements);
        (await _host!.CountAsync($"SELECT count(*) FROM {table} WHERE note <> 'n' AND version = CASE WHEN id < 3 THEN 2 ELSE 3 END")).Should().Be(4);
    }

    [SkippableTheory]
    [InlineData("versioned")]
    [InlineData("decimal_versioned")]
    public async Task A_stale_version_in_a_later_run_is_a_conflict_and_nothing_is_kept(string table)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var before = await StateAsync(table);

        var extensions = PostgresGraphQlHost.FirstError(await BatchAs(null, table,
            "update: { id: 1, note: \"a\", version: 1 }", "update: { id: 2, note: \"b\", version: 1 }",
            "update: { id: 3, note: \"c\", version: 2 }", "update: { id: 4, note: \"d\", version: 1 }")).GetProperty("extensions");

        extensions.GetProperty("code").GetString().Should().Be("CONFLICT");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(3);
        (await StateAsync(table)).Should().Equal(before);
    }

    /// <summary>A key that matches nothing the caller can see is no refusal, on either path.</summary>
    [SkippableTheory]
    [InlineData("update: { id: 1, note: \"x\" }", "update: { id: 904, note: \"y\" }")]
    [InlineData("update: { id: 1, note: \"x\" }", "update: { id: 5000, note: \"y\" }")]
    [InlineData("delete: { id: 904 }", "delete: { id: 1 }")]
    public async Task A_row_that_is_not_there_is_skipped(params string[] actions)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(1, "entries", actions);

        (await _host!.CountAsync("SELECT count(*) FROM entries WHERE id = 904 AND note = 'n'")).Should().Be(1);
        (await _host.CountAsync("SELECT count(*) FROM change_history")).Should().Be(1);
    }

    /// <summary>What an earlier row's trigger takes away refuses a later row, though every row was in scope before the run.</summary>
    [SkippableTheory]
    [InlineData("entries", "update: { id: 907, note: \"revoke 1\" }", "update: { id: 908, note: \"y\" }")]
    [InlineData("entries", "update: { id: 907, project_id: 2, note: \"revoke 1\" }", "update: { id: 908, project_id: 2, note: \"y\" }")]
    [InlineData("entries", "update: { id: 907, note: \"move next\" }", "update: { id: 908, note: \"y\" }")]
    [InlineData("entries", "delete: { id: 906 }", "delete: { id: 907 }")]
    [InlineData("plain", "update: { id: 907, note: \"revoke 1\" }", "update: { id: 908, note: \"y\" }")]
    [InlineData("plain", "update: { id: 907, project_id: 2, note: \"revoke 1\" }", "update: { id: 908, project_id: 2, note: \"y\" }")]
    [InlineData("plain", "update: { id: 907, note: \"move next\" }", "update: { id: 908, note: \"y\" }")]
    [InlineData("plain", "delete: { id: 906 }", "delete: { id: 907 }")]
    public async Task What_an_earlier_row_takes_away_refuses_a_later_row(string table, params string[] actions)
    {
        await AssertRefusedAsync(1, table, actions);

        _statements!.Count("WITH applied AS (", $"\"{table}\"").Should().Be(1, "the run was written, then undone");
    }

    [SkippableTheory]
    [InlineData("entries")]
    [InlineData("plain")]
    public async Task What_a_later_row_changes_does_not_judge_an_earlier_row(string table)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, table, "update: { id: 907, note: \"x\" }", "update: { id: 908, note: \"revoke 1\" }");

        await AssertRefusedAsync(0, table, "update: { id: 903, note: \"x\" }", "update: { id: 1, note: \"grant 5\" }");
    }

    [SkippableTheory]
    [InlineData("entries")]
    [InlineData("plain")]
    public async Task A_membership_an_earlier_row_grants_admits_a_later_row(string table)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, table, "update: { id: 1, note: \"grant 5\" }", "update: { id: 903, note: \"x\" }");
    }

    /// <summary>A membership table under its own scope: a row of the run is what the next row is judged by.</summary>
    [SkippableTheory]
    [InlineData("update: { project_id: 1, person_id: \"mia\", manages: false }", "update: { project_id: 1, person_id: \"zoe\", manages: true }")]
    [InlineData("delete: { project_id: 1, person_id: \"mia\" }", "delete: { project_id: 1, person_id: \"zoe\" }")]
    public async Task A_membership_the_run_itself_takes_away_refuses_a_later_row(params string[] actions)
        => await AssertRefusedAsync(1, "members", actions);

    /// <summary>
    /// The first row ends the caller's membership and the third brings it back, so the scope holds
    /// before and after the run and only the second row's own turn shows the refusal.
    /// </summary>
    [SkippableTheory]
    [InlineData("seats", "update: { id: 1, manages: false }", "update: { id: 2, manages: true }", "update: { id: 3, manages: true }")]
    [InlineData("roster", "update: { id: 1, role: \"x\" }", "update: { id: 2, role: \"owner\" }", "update: { id: 3, role: \"owner\" }")]
    [InlineData("leads", "update: { id: 1, role: \"x\" }", "update: { id: 2, role: \"owner\" }", "update: { id: 3, role: \"owner\" }")]
    public async Task A_membership_the_run_takes_away_and_gives_back_refuses_the_row_between(string table, params string[] actions)
        => await AssertRefusedAsync(1, table, actions);

    /// <summary>The same through a partition: the batch writes one table and the scope reads the other.</summary>
    [SkippableTheory]
    [InlineData("chairs")]
    [InlineData("chairs_1")]
    public async Task A_membership_taken_away_through_a_partition_refuses_the_row_between(string table)
        => await AssertRefusedAsync(1, table,
            "update: { project_id: 1, id: 1, manages: false }", "update: { project_id: 1, id: 2, manages: true }",
            "update: { project_id: 1, id: 3, manages: true }");

    /// <summary>The caller manages two regions, whose values print alike, and gives up the second.</summary>
    [SkippableFact]
    public async Task Scoped_values_that_print_alike_are_each_asked_about()
        => await AssertRefusedAsync(2, "crews", "delete: { id: 1 }", "delete: { id: 2 }", "delete: { id: 3 }");

    /// <summary>
    /// A foreign key with ON UPDATE CASCADE writes with the first row: the caller's membership, which a
    /// later row restores, or the second row itself.
    /// </summary>
    [SkippableTheory]
    [InlineData("teams", "update: { id: 1, region_id: 2 }", "update: { id: 3, region_id: 2 }", "update: { id: 2, region_id: 1 }")]
    [InlineData("nodes", "update: { id: 1, code: \"c9\", parent_code: \"c2\" }", "update: { id: 2, code: \"cx\", parent_code: \"c2\" }")]
    public async Task What_an_earlier_row_cascades_to_refuses_a_later_row(string table, params string[] actions)
        => await AssertRefusedAsync(1, table, actions);

    [SkippableFact]
    public async Task Columns_no_foreign_key_follows_share_a_statement()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, "teams", "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }");

        AssertShared("teams", updates: 1);
    }

    [SkippableFact]
    public async Task A_row_out_of_scope_that_has_nothing_to_write_is_still_refused()
        => await AssertRefusedAsync(1, "stamped", "update: { id: 1, note: \"x\" }", "update: { id: 2, created_at: \"2020-01-01T00:00:00Z\" }");

    [SkippableFact]
    public async Task A_scoped_key_in_another_case_is_judged_as_written()
        => await AssertRefusedAsync(0, "badges",
            "update: { person_id: \"MIA\", n: 1, note: \"x\" }", "update: { person_id: \"MIA\", n: 2, note: \"y\" }");

    /// <summary>A deleted row is hidden, so the batch does not wait for the transaction that holds it.</summary>
    [SkippableFact]
    public async Task A_row_the_caller_cannot_see_is_not_waited_for()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        await using var other = new NpgsqlConnection(_host!.ConnectionString);
        await other.OpenAsync();
        await using var holding = await other.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM archived WHERE id = 4 FOR UPDATE", other, holding))
            await hold.ExecuteScalarAsync();

        await AssertAffectedAsync(1, "archived", "update: { id: 1, note: \"x\" }", "update: { id: 4, note: \"y\" }");
    }

    [SkippableFact]
    public async Task Other_columns_of_a_membership_table_share_a_statement()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAffectedAsync(2, "members",
            "update: { project_id: 1, person_id: \"mia\", title: \"a\" }", "update: { project_id: 1, person_id: \"zoe\", title: \"b\" }");
        await AssertAffectedAsync(2, "members",
            "delete: { project_id: 1, person_id: \"zoe\" }", "delete: { project_id: 1, person_id: \"mia\" }");

        // The deletes try the shared statement too, and are then judged in order.
        AssertShared("members", updates: 1, deletes: 1, perRowDeletes: 2);
    }

    private void AssertShared(string table, int updates = 0, int deletes = 0, int perRowDeletes = 0)
    {
        _statements!.Count("WITH applied AS (UPDATE", $"\"{table}\"").Should().Be(updates);
        _statements.Count("WITH applied AS (DELETE", $"\"{table}\"").Should().Be(deletes);
        _statements.Count("UPDATE", $"\"{table}\"").Should().Be(0);
        _statements.Count("DELETE", $"\"{table}\"").Should().Be(perRowDeletes);
    }

    private async Task AssertAffectedAsync(int affected, string table, params string[] actions)
    {
        var reply = await BatchAs(null, table, actions);
        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty($"{table}_batch").GetInt32().Should().Be(affected);
    }

    private async Task AssertRefusedAsync(int index, string table, params string[] actions)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var before = await StateAsync(table);

        var extensions = PostgresGraphQlHost.FirstError(await BatchAs(null, table, actions)).GetProperty("extensions");

        extensions.GetProperty("code").GetString().Should().Be("ACCESS_DENIED");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(index);
        (await StateAsync(table)).Should().Equal(before);
    }

    private async Task<List<string?>> StateAsync(string table)
        => (await _host!.RowsAsync($"""
            SELECT t::text AS row FROM {table} t
            UNION ALL SELECT 'member ' || m::text FROM members m
            UNION ALL SELECT 'history ' || h::text FROM change_history h ORDER BY 1
            """)).Select(r => r["row"]?.ToString()).ToList();

    private async Task<JsonDocument> BatchAs(string? role, string table, params string[] actions)
    {
        var headers = new List<(string, string)> { ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a") };
        if (role is not null) headers.Add(("X-Test-Role", role));
        var body = string.Join(",", actions.Select(a => $"{{ {a} }}"));
        return (await _host!.SendAsync($"mutation {{ {table}_batch(actions: [{body}]) }}", headers.ToArray())).Body;
    }
}
