using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Adjacent updates, or deletes, in a <c>&lt;table&gt;_batch</c> on a table that records change history
/// share one locked read, one statement, one read-back and one history INSERT, and leave the trail
/// single writes leave. Where one statement could not give that trail (a trigger that writes a row
/// of the run), the run is undone and its rows are written one by one.
/// </summary>
public sealed class PostgresHistoryWriteRunTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE accounts (id TEXT PRIMARY KEY);
        CREATE TABLE entries (
            id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id),
            title TEXT UNIQUE, minutes INT NOT NULL DEFAULT 15 CHECK (minutes < 1000), tags TEXT[] NOT NULL DEFAULT '{a,b}', stamp TEXT);
        CREATE FUNCTION stamp_entry() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN NEW.stamp := 'stamped ' || NEW.title; RETURN NEW; END $$;
        CREATE TRIGGER entries_stamp BEFORE UPDATE ON entries FOR EACH ROW EXECUTE FUNCTION stamp_entry();
        CREATE TABLE pairs (a INT, b UUID, note TEXT, PRIMARY KEY (a, b));
        CREATE TABLE narrow (id INT PRIMARY KEY, title TEXT, note TEXT);
        CREATE TABLE lists (id INT PRIMARY KEY, tags TEXT[], bits VARBIT, note TEXT);
        CREATE TABLE inserts_only (id INT PRIMARY KEY, note TEXT);
        CREATE TABLE archived (id INT PRIMARY KEY, note TEXT, deleted_at TIMESTAMPTZ);
        CREATE TABLE versioned (id INT PRIMARY KEY, note TEXT, version INT NOT NULL DEFAULT 1);
        CREATE TABLE after_next (id INT PRIMARY KEY, note TEXT, seen INT NOT NULL DEFAULT 0);
        CREATE TABLE before_next (LIKE after_next INCLUDING ALL);
        CREATE FUNCTION touch_next() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN
                EXECUTE format('UPDATE %I SET seen = seen + 1 WHERE id = $1', TG_TABLE_NAME) USING NEW.id + 1;
                RETURN NEW; END $$;
        CREATE TRIGGER after_next_touch AFTER UPDATE ON after_next FOR EACH ROW WHEN (NEW.note IS DISTINCT FROM OLD.note) EXECUTE FUNCTION touch_next();
        CREATE TRIGGER before_next_touch BEFORE UPDATE ON before_next FOR EACH ROW WHEN (NEW.note IS DISTINCT FROM OLD.note) EXECUTE FUNCTION touch_next();
        CREATE TABLE unrecorded_next (LIKE after_next INCLUDING ALL);
        CREATE TRIGGER unrecorded_next_touch AFTER UPDATE ON unrecorded_next FOR EACH ROW WHEN (NEW.note IS DISTINCT FROM OLD.note) EXECUTE FUNCTION touch_next();
        CREATE TABLE spawning (id INT PRIMARY KEY, note TEXT);
        CREATE FUNCTION spawn() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN INSERT INTO spawning VALUES (NEW.id + 10, 'spawned') ON CONFLICT DO NOTHING; RETURN NEW; END $$;
        CREATE TRIGGER spawning_spawn AFTER UPDATE ON spawning FOR EACH ROW WHEN (NEW.id < 10) EXECUTE FUNCTION spawn();
        CREATE COLLATION any_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
        CREATE TABLE named (code TEXT COLLATE any_case PRIMARY KEY, note TEXT);
        CREATE TABLE cascading (id INT PRIMARY KEY, parent_id INT REFERENCES cascading (id) ON DELETE CASCADE);
        CREATE TABLE detaching (id INT PRIMARY KEY, parent_id INT REFERENCES detaching (id) ON DELETE SET NULL);
        CREATE TABLE followed (id INT PRIMARY KEY, code TEXT NOT NULL UNIQUE, parent_code TEXT REFERENCES followed (code) ON UPDATE CASCADE);
        CREATE TABLE change_history (
            id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL, op TEXT NOT NULL,
            actor TEXT NULL, changed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            before JSONB NULL, after JSONB NULL, changed_columns JSONB NULL, account_id TEXT);
        CREATE TABLE operation_ids (
            tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL,
            table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL, input_hash TEXT NOT NULL,
            result TEXT, created_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant, caller, operation_id, field_name));
        INSERT INTO accounts VALUES ('acct-a'), ('acct-b');
        """;

    /// <summary>The rows of every test, put back between the batch and the single writes it is compared with.</summary>
    private const string Seed =
        """
        TRUNCATE entries, pairs, narrow, lists, inserts_only, archived, versioned, after_next, before_next, unrecorded_next, spawning, named, cascading, detaching, followed, change_history;
        INSERT INTO entries (id, account_id, title) SELECT i, CASE WHEN i = 999 THEN 'acct-b' ELSE 'acct-a' END, 't' || i FROM generate_series(1, 999) i;
        INSERT INTO pairs SELECT i, ('00000000-0000-0000-0000-00000000000' || i)::uuid, 'n' FROM generate_series(1, 3) i;
        INSERT INTO narrow SELECT i, 't', 'n' FROM generate_series(1, 3) i;
        INSERT INTO lists SELECT i, '{a,NULL,b}', B'101', 'n' FROM generate_series(1, 3) i;
        INSERT INTO inserts_only SELECT i, 'n' FROM generate_series(1, 3) i;
        INSERT INTO archived SELECT i, 'n' FROM generate_series(1, 3) i;
        INSERT INTO versioned SELECT i, 'n' FROM generate_series(1, 3) i;
        INSERT INTO versioned SELECT i, 'n', i FROM generate_series(11, 30) i;
        INSERT INTO after_next SELECT i, 'n' FROM generate_series(1, 3) i;
        INSERT INTO before_next SELECT i, 'n' FROM generate_series(1, 3) i;
        INSERT INTO unrecorded_next SELECT i, 'n' FROM generate_series(1, 3) i;
        INSERT INTO spawning VALUES (1, 'n'), (2, 'n');
        INSERT INTO named VALUES ('a', 'n'), ('b', 'n');
        INSERT INTO cascading VALUES (1, NULL), (2, 1), (3, NULL);
        INSERT INTO detaching VALUES (1, NULL), (2, 1), (3, NULL);
        INSERT INTO followed VALUES (1, 'a', NULL), (2, 'b', 'a');
        """;

    private static readonly string[] Metadata =
    {
        ":root { operation-id-store: public.operation_ids; history-table: public.change_history; user-audit-key: user_id }",
        "public.operation_ids { visibility: hidden }",
        "public.accounts { tenant-filter: id }",
        "public.entries { tenant-filter: account_id; history: enabled; operation-id: optional; bulk-batch-threshold: 2; batch-max-size: 1000 }",
        "public.pairs { history: enabled; bulk-batch-threshold: 2 }",
        "public.narrow { history: enabled; history-columns: title; bulk-batch-threshold: 2 }",
        "public.lists { history: enabled; bulk-batch-threshold: 2 }",
        "public.inserts_only { history: insert; bulk-batch-threshold: 2 }",
        "public.archived { history: enabled; soft-delete: deleted_at; bulk-batch-threshold: 2 }",
        "public.versioned { history: enabled; concurrency-token: version; bulk-batch-threshold: 2 }",
        "public.after_next { history: enabled; bulk-batch-threshold: 2 }",
        "public.before_next { history: enabled; bulk-batch-threshold: 2 }",
        "public.unrecorded_next { history: delete; bulk-batch-threshold: 2 }",
        "public.spawning { history: enabled; bulk-batch-threshold: 2 }",
        "public.named { history: enabled; bulk-batch-threshold: 2 }",
        "public.cascading { history: enabled; bulk-batch-threshold: 2 }",
        "public.detaching { history: enabled; bulk-batch-threshold: 2 }",
        "public.followed { history: enabled; bulk-batch-threshold: 2 }",
    };

    private PostgresGraphQlHost? _host;
    private NpgsqlStatements? _statements;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("history_writes", Ddl, Metadata);
        await ExecuteAsync(Seed);
        _statements = new NpgsqlStatements(new NpgsqlConnectionStringBuilder(_host.ConnectionString).Database!);
    }

    public async Task DisposeAsync()
    {
        _statements?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("_operationId: \"op-1\", ")]
    public async Task Runs_of_updates_and_deletes_take_one_statement_of_each_kind(string id)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 300).Select(i => $"{{ update: {{ id: {i}, title: \"new{i}\" }} }}")
            .Concat(Enumerable.Range(301, 200).Select(i => $"{{ delete: {{ id: {i} }} }}"));

        var reply = await AsMia($$"""mutation { entries_batch({{id}}actions: [{{string.Join(",", actions)}}]) }""");

        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty("entries_batch").GetInt32().Should().Be(500);
        _statements!.Count("WITH applied AS (UPDATE", "\"entries\"").Should().Be(1);
        _statements.Count("WITH applied AS (DELETE", "\"entries\"").Should().Be(1);
        _statements.Count("UPDATE", "\"entries\"").Should().Be(0);
        _statements.Count("DELETE", "\"entries\"").Should().Be(0);
        _statements.Count("SELECT", "\"entries\"").Should().Be(3, "the updated rows are read before and after, the deleted ones before");
        _statements.Count("INSERT INTO", "\"change_history\"").Should().Be(2);
        (await _host!.CountAsync("""
            SELECT count(*) FROM change_history h JOIN entries e ON h.entity_id = jsonb_build_object('id', e.id)
            WHERE h.op = 'update' AND h.actor = 'mia' AND h.account_id = 'acct-a' AND h.before->>'title' = 't' || e.id
              AND h.after->>'title' = 'new' || e.id AND h.after->>'stamp' = 'stamped new' || e.id
              AND h.changed_columns @> '["title", "stamp"]' AND jsonb_array_length(h.changed_columns) = 2
            """)).Should().Be(300);
        (await _host.CountAsync("""
            SELECT count(*) FROM change_history WHERE op = 'delete' AND actor = 'mia' AND account_id = 'acct-a'
              AND after IS NULL AND before->>'title' = 't' || (entity_id->>'id')
            """)).Should().Be(200);
    }

    /// <summary>The oracle is the single-row field, which this path never touches.</summary>
    [SkippableTheory]
    [InlineData("entries", "update: { id: 1, title: \"x\" }", "update: { id: 2, title: \"y\" }", "update: { id: 3, minutes: 60 }", "update: { id: 4, minutes: 61 }", "delete: { id: 5 }", "delete: { id: 6 }")]
    [InlineData("entries", "update: { id: 1, minutes: 15 }", "update: { id: 2, minutes: 16 }", "update: { id: 999, minutes: 17 }", "update: { id: 5000, minutes: 18 }")]
    [InlineData("entries", "delete: { id: 1 }", "delete: { id: 999 }", "delete: { id: 5000 }", "delete: { id: 2 }")]
    [InlineData("pairs", "update: { a: 1, b: \"00000000-0000-0000-0000-000000000001\", note: \"x\" }", "update: { a: 2, b: \"00000000-0000-0000-0000-000000000002\", note: \"y\" }")]
    [InlineData("pairs", "delete: { a: 1, b: \"00000000-0000-0000-0000-000000000001\" }", "delete: { a: 3, b: \"00000000-0000-0000-0000-000000000003\" }")]
    [InlineData("narrow", "update: { id: 1, title: \"x\", note: \"m\" }", "update: { id: 2, title: \"t\", note: \"m\" }", "delete: { id: 3 }")]
    [InlineData("narrow", "update: { id: 1, title: \"x\" }", "update: { id: 2, title: \"y\" }", "insert: { id: 9, title: \"i\" }", "update: { id: 9, title: \"j\" }", "delete: { id: 3 }")]
    [InlineData("after_next", "insert: { id: 4, note: \"i\" }", "update: { id: 2, note: \"x\" }", "update: { id: 3, note: \"y\" }", "insert: { id: 5, note: \"j\" }")]
    [InlineData("inserts_only", "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }", "delete: { id: 3 }")]
    [InlineData("versioned", "update: { id: 1, note: \"x\", version: 1 }", "update: { id: 2, note: \"y\", version: 1 }")]
    [InlineData("after_next", "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }", "update: { id: 3, note: \"z\" }")]
    [InlineData("after_next", "update: { id: 3, note: \"x\" }", "update: { id: 2, note: \"y\" }", "update: { id: 1, note: \"z\" }")]
    [InlineData("after_next", "update: { id: 1, note: \"x\" }", "delete: { id: 2 }", "update: { id: 3, note: \"z\" }")]
    [InlineData("before_next", "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }", "update: { id: 3, note: \"z\" }")]
    [InlineData("before_next", "update: { id: 3, note: \"x\" }", "update: { id: 2, note: \"y\" }", "update: { id: 1, note: \"z\" }")]
    [InlineData("unrecorded_next", "update: { id: 1, note: \"x\", seen: 0 }", "update: { id: 2, note: \"y\", seen: 0 }")]
    [InlineData("spawning", "update: { id: 1, note: \"x\" }", "update: { id: 11, note: \"y\" }")]
    [InlineData("named", "update: { code: \"a\", note: \"x\" }", "update: { code: \"A\", note: \"y\" }")]
    [InlineData("named", "delete: { code: \"a\" }", "delete: { code: \"A\" }", "delete: { code: \"b\" }")]
    public async Task A_batch_leaves_the_rows_and_the_trail_single_writes_leave(string table, params string[] actions)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        foreach (var action in actions)
            PostgresGraphQlHost.AssertNoErrors(await AsMia($"mutation {{ {table}({action}) }}"));
        var single = await StateAsync(table);
        await ExecuteAsync(Seed);

        PostgresGraphQlHost.AssertNoErrors(await Batch(table, actions));

        (await StateAsync(table)).Should().Equal(single);
        _statements!.Count("WITH applied AS (", $"\"{table}\"").Should().BeGreaterThan(0, "the batch tried the shared statement");
    }

    [SkippableTheory]
    [InlineData("cascading", 1)]
    [InlineData("detaching", 2)]
    public async Task Deletes_on_a_table_that_references_itself_run_in_order(string table, int affected)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await AsMia($"mutation {{ {table}(delete: {{ id: 1 }}) }}"));
        PostgresGraphQlHost.AssertNoErrors(await AsMia($"mutation {{ {table}(delete: {{ id: 2 }}) }}"));
        var single = await StateAsync(table);
        await ExecuteAsync(Seed);

        var reply = await Batch(table, "delete: { id: 1 }", "delete: { id: 2 }");

        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty($"{table}_batch").GetInt32().Should().Be(affected);
        (await StateAsync(table)).Should().Equal(single);
    }

    /// <summary>More versions than a batch may have runs, each checked against its own row.</summary>
    [SkippableFact]
    public async Task Rows_at_twenty_versions_share_one_statement_and_one_history_insert()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("versioned",
            Enumerable.Range(11, 20).Select(i => $"update: {{ id: {i}, note: \"x\", version: {i} }}").ToArray()));

        _statements!.Count("WITH applied AS (UPDATE", "\"versioned\"").Should().Be(1);
        _statements.Count("INSERT INTO", "\"change_history\"").Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM versioned WHERE note = 'x' AND version = id + 1")).Should().Be(20);
        (await _host.CountAsync("""
            SELECT count(*) FROM change_history WHERE (before->>'version')::int = (entity_id->>'id')::int
              AND (after->>'version')::int = (entity_id->>'id')::int + 1
            """)).Should().Be(20);
    }

    /// <summary>The first row's new code reaches the second row before its own update does.</summary>
    [SkippableFact]
    public async Task Updates_a_foreign_key_follows_run_in_order()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        string[] actions = { "update: { id: 1, code: \"z\", parent_code: \"b\" }", "update: { id: 2, code: \"b\", parent_code: \"b\" }" };
        foreach (var action in actions)
            PostgresGraphQlHost.AssertNoErrors(await AsMia($"mutation {{ followed({action}) }}"));
        var single = await StateAsync("followed");
        await ExecuteAsync(Seed);

        PostgresGraphQlHost.AssertNoErrors(await Batch("followed", actions));

        (await StateAsync("followed")).Should().Equal(single);
    }

    /// <summary>Only a canonical UUID can be staged, so this run is undone and written row by row.</summary>
    [SkippableFact]
    public async Task A_run_that_cannot_be_staged_is_written_and_recorded_row_by_row()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("pairs",
            "update: { a: 1, b: \"00000000-0000-0000-0000-000000000001\", note: \"x\" }",
            "update: { a: 2, b: \"{00000000-0000-0000-0000-000000000002}\", note: \"y\" }"));

        (await _host!.RowsAsync("SELECT entity_id->>'b' AS b, before->>'note' AS o, after->>'note' AS n FROM change_history ORDER BY id"))
            .Select(r => $"{r["b"]} {r["o"]} {r["n"]}").Should().Equal(
                "00000000-0000-0000-0000-000000000001 n x", "00000000-0000-0000-0000-000000000002 n y");
    }

    [SkippableFact]
    public async Task An_unchanged_array_is_not_a_changed_column()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("mutation { lists(update: { id: 1, note: \"n\" }) }"));
        PostgresGraphQlHost.AssertNoErrors(await AsMia("mutation { lists(update: { id: 1, note: \"x\" }) }"));
        PostgresGraphQlHost.AssertNoErrors(await Batch("lists", "update: { id: 2, note: \"n\" }", "update: { id: 3, note: \"x\" }"));

        (await _host!.RowsAsync("SELECT entity_id->>'id' AS id, changed_columns::text AS c FROM change_history ORDER BY change_history.id"))
            .Select(r => $"{r["id"]} {r["c"]}").Should().Equal("1 [\"note\"]", "3 [\"note\"]");
    }

    [SkippableFact]
    public async Task A_soft_delete_is_recorded_as_an_update()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("archived", "delete: { id: 1 }", "delete: { id: 2 }"));

        _statements!.Count("WITH applied AS (UPDATE", "\"archived\"").Should().Be(1);
        (await _host!.RowsAsync("""
            SELECT entity_id->>'id' AS id, op, changed_columns::text AS c, before->>'deleted_at' IS NULL AND after->>'deleted_at' IS NOT NULL AS moved
            FROM change_history ORDER BY id
            """)).Select(r => $"{r["id"]} {r["op"]} {r["c"]} {r["moved"]}")
            .Should().Equal("1 update [\"deleted_at\"] True", "2 update [\"deleted_at\"] True");
    }

    [SkippableFact]
    public async Task A_batch_with_an_insert_is_written_and_recorded_in_order()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("narrow",
            "delete: { id: 1 }", "insert: { id: 1, title: \"again\" }", "update: { id: 2, title: \"x\" }", "update: { id: 3, title: \"y\" }"));

        (await _host!.RowsAsync("SELECT op, entity_id->>'id' AS id FROM change_history ORDER BY change_history.id"))
            .Select(r => $"{r["op"]} {r["id"]}").Should().Equal("delete 1", "insert 1", "update 2", "update 3");
    }

    /// <summary>The shared statement is tried once for the batch, never again for what is left of it.</summary>
    [SkippableFact]
    public async Task A_run_that_is_undone_is_written_row_by_row_to_its_end()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await Batch("after_next",
            "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }", "update: { id: 3, note: \"z\" }"));

        _statements!.Count("WITH applied AS (UPDATE", "\"after_next\"").Should().Be(1);
        _statements.Count("UPDATE", "\"after_next\"").Should().Be(3);
    }

    [SkippableFact]
    public async Task Eight_stretches_of_a_batch_share_statements_and_a_retry_writes_nothing()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 9).SelectMany(i => new[]
        {
            $"{{ update: {{ id: {2 * i}, title: \"new{2 * i}\" }} }}", $"{{ update: {{ id: {2 * i + 1}, title: \"new{2 * i + 1}\" }} }}",
            $"{{ insert: {{ id: {2000 + i}, account_id: \"acct-a\", title: \"i{i}\" }} }}",
        });
        var batch = $$"""mutation { entries_batch(_operationId: "op-mixed", actions: [{{string.Join(",", actions)}}]) }""";

        foreach (var _ in new[] { "write", "retry" })
        {
            var reply = await AsMia(batch);
            PostgresGraphQlHost.AssertNoErrors(reply);
            reply.RootElement.GetProperty("data").GetProperty("entries_batch").GetInt32().Should().Be(27);
        }

        _statements!.Count("WITH applied AS (UPDATE", "\"entries\"").Should().Be(8);
        (await _host!.RowsAsync("SELECT op, entity_id->>'id' AS id FROM change_history ORDER BY change_history.id"))
            .Select(r => $"{r["op"]} {r["id"]}").Should().Equal(Enumerable.Range(1, 9)
                .SelectMany(i => new[] { $"update {2 * i}", $"update {2 * i + 1}", $"insert {2000 + i}" }));
    }

    /// <summary>A refused row names its action, and neither the rows nor the trail keep anything.</summary>
    [SkippableTheory]
    [InlineData("entries", 2, "update: { id: 1, minutes: 5 }", "update: { id: 2, minutes: 6 }", "update: { id: 3, minutes: 5000 }")]
    [InlineData("entries", 2, "update: { id: 1, title: \"x\" }", "update: { id: 2, title: \"y\" }", "update: { id: 3, minutes: 5000 }")]
    [InlineData("versioned", 4, "update: { id: 1, note: \"x\", version: 1 }", "update: { id: 2, note: \"y\", version: 1 }", "insert: { id: 9, note: \"i\" }", "update: { id: 3, note: \"z\", version: 1 }", "update: { id: 4, note: \"y\", version: 1 }")]
    [InlineData("versioned", 1, "update: { id: 1, note: \"x\", version: 1 }", "update: { id: 4, note: \"y\", version: 1 }")]
    [InlineData("versioned", 1, "update: { id: 11, note: \"x\", version: 11 }", "update: { id: 12, note: \"y\", version: 11 }", "update: { id: 13, note: \"z\", version: 13 }")]
    public async Task A_refused_row_names_its_action_and_leaves_nothing(string table, int index, params string[] actions)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var before = await StateAsync(table);

        var reply = await Batch(table, actions);

        PostgresGraphQlHost.FirstError(reply).GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(index);
        (await StateAsync(table)).Should().Equal(before);
    }

    private async Task<List<string>> StateAsync(string table)
        => (await _host!.RowsAsync($"""
                SELECT 0 AS part, 0 AS id, to_jsonb(t)::text AS v FROM {table} t
                UNION ALL
                SELECT 1, id, (to_jsonb(h) - 'id' - 'changed_at')::text FROM change_history h
                ORDER BY part, id, v
                """))
            .Select(r => r["v"]!).ToList();

    private Task<JsonDocument> Batch(string table, params string[] actions)
        => AsMia($"mutation {{ {table}_batch(actions: [{string.Join(",", actions.Select(a => $"{{ {a} }}"))}]) }}");

    private async Task<JsonDocument> AsMia(string query)
        => (await _host!.SendAsync(query, ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"))).Body;

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_host!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
