using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.History;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A run of inserts in a <c>&lt;table&gt;_batch</c> on a table that records change history shares one
/// INSERT, one read-back and one history INSERT, and leaves the trail the per-row order leaves:
/// the same images, in the same order. Where one statement could not give that trail (a trigger
/// that changes a written row, a host's own history writer or before-commit hook, a check that
/// reads earlier rows), the rows are written one by one.
/// </summary>
public sealed class PostgresHistoryInsertRunTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE accounts (id TEXT PRIMARY KEY);
        CREATE TABLE projects (id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id));
        CREATE TABLE entries (
            id SERIAL PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id),
            project_id INT NOT NULL REFERENCES projects (id),
            title TEXT UNIQUE, minutes INT NOT NULL DEFAULT 15, tags TEXT[] NOT NULL DEFAULT '{a,b}', stamp TEXT);
        CREATE FUNCTION stamp_entry() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN NEW.stamp := 'stamped ' || NEW.title; RETURN NEW; END $$;
        CREATE TRIGGER entries_stamp BEFORE INSERT ON entries FOR EACH ROW EXECUTE FUNCTION stamp_entry();
        CREATE TABLE ranked (
            id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id), place INT NOT NULL DEFAULT 1);
        CREATE FUNCTION rank_down() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN UPDATE ranked SET place = place + 1 WHERE id < NEW.id; RETURN NULL; END $$;
        CREATE TRIGGER ranked_down AFTER INSERT ON ranked FOR EACH ROW EXECUTE FUNCTION rank_down();
        CREATE TABLE pairs (a INT, b UUID, note TEXT, PRIMARY KEY (a, b));
        CREATE TABLE rekeyed (id INT PRIMARY KEY, note TEXT);
        CREATE FUNCTION rekey() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN NEW.id := NEW.id + 100; RETURN NEW; END $$;
        CREATE TRIGGER rekeyed_key BEFORE INSERT ON rekeyed FOR EACH ROW EXECUTE FUNCTION rekey();
        CREATE TABLE edits_only (id INT PRIMARY KEY, note TEXT);
        CREATE TABLE hooked (id INT PRIMARY KEY, note TEXT);
        CREATE TABLE own_writer (id INT PRIMARY KEY, note TEXT);
        CREATE TABLE folders (
            id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id),
            parent_id INT REFERENCES folders (id));
        CREATE TABLE slots (id INT PRIMARY KEY, open BOOLEAN NOT NULL);
        CREATE TABLE bookings (id INT PRIMARY KEY, slot_id INT NOT NULL REFERENCES slots (id));
        CREATE FUNCTION close_slot() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN UPDATE slots SET open = false WHERE id = NEW.slot_id; RETURN NULL; END $$;
        CREATE TRIGGER bookings_close AFTER INSERT ON bookings FOR EACH ROW EXECUTE FUNCTION close_slot();
        CREATE TABLE prices (id INT PRIMARY KEY, item INT NOT NULL, kind TEXT NOT NULL, is_current BOOLEAN NOT NULL DEFAULT true);
        CREATE FUNCTION set_current() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN
                IF NEW.kind = 'price' THEN
                    UPDATE prices SET is_current = false WHERE id = NEW.id;
                ELSE
                    UPDATE prices SET is_current = true WHERE item = NEW.item AND kind = 'price';
                END IF;
                RETURN NULL; END $$;
        CREATE TRIGGER prices_current AFTER INSERT ON prices FOR EACH ROW EXECUTE FUNCTION set_current();
        CREATE TABLE lockers (id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id));
        CREATE TABLE handovers (
            id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id),
            locker_id INT NOT NULL REFERENCES lockers (id), to_account TEXT);
        CREATE TABLE plain_handovers (LIKE handovers INCLUDING ALL, FOREIGN KEY (locker_id) REFERENCES lockers (id));
        CREATE TABLE hooked_handovers (LIKE handovers INCLUDING ALL, FOREIGN KEY (locker_id) REFERENCES lockers (id));
        CREATE TABLE counters (last INT NOT NULL);
        INSERT INTO counters VALUES (0);
        CREATE TABLE numbered (id INT PRIMARY KEY, no INT);
        CREATE FUNCTION take_number() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN NEW.no := (SELECT last + 1 FROM counters); RETURN NEW; END $$;
        CREATE FUNCTION keep_number() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN UPDATE counters SET last = NEW.no; RETURN NULL; END $$;
        CREATE TRIGGER numbered_take BEFORE INSERT ON numbered FOR EACH ROW EXECUTE FUNCTION take_number();
        CREATE TRIGGER numbered_keep AFTER INSERT ON numbered FOR EACH ROW EXECUTE FUNCTION keep_number();
        CREATE TABLE plain_folders (
            id INT PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts (id), parent_id INT REFERENCES plain_folders (id));
        CREATE FUNCTION hand_over() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN UPDATE lockers SET account_id = NEW.to_account WHERE id = NEW.locker_id; RETURN NULL; END $$;
        CREATE TRIGGER handovers_move AFTER INSERT ON handovers FOR EACH ROW WHEN (NEW.to_account IS NOT NULL) EXECUTE FUNCTION hand_over();
        CREATE TRIGGER hooked_move AFTER INSERT ON hooked_handovers FOR EACH ROW WHEN (NEW.to_account IS NOT NULL) EXECUTE FUNCTION hand_over();
        CREATE TRIGGER plain_move AFTER INSERT ON plain_handovers FOR EACH ROW WHEN (NEW.to_account IS NOT NULL) EXECUTE FUNCTION hand_over();
        CREATE TABLE change_history (
            id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL, op TEXT NOT NULL,
            actor TEXT NULL, changed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            before JSONB NULL, after JSONB NULL CHECK (after->>'title' IS DISTINCT FROM 'unrecordable'),
            changed_columns JSONB NULL, account_id TEXT);
        CREATE TABLE operation_ids (
            tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL,
            table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL, input_hash TEXT NOT NULL,
            result TEXT, created_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant, caller, operation_id, field_name));
        INSERT INTO accounts VALUES ('acct-a'), ('acct-b');
        INSERT INTO slots VALUES (1, true);
        INSERT INTO lockers VALUES (1, 'acct-a'), (2, 'acct-a');
        INSERT INTO projects VALUES (1, 'acct-a'), (2, 'acct-a'), (9, 'acct-b');
        """;

    private static readonly string[] Metadata =
    {
        ":root { operation-id-store: public.operation_ids; history-table: public.change_history; user-audit-key: user_id }",
        "public.operation_ids { visibility: hidden }",
        "public.accounts { tenant-filter: id }",
        "public.projects { tenant-filter: account_id }",
        "public.entries { tenant-filter: account_id; history: enabled; operation-id: optional; batch-max-size: 1000 }",
        "public.ranked { tenant-filter: account_id; history: enabled }",
        "public.pairs { history: enabled }",
        "public.rekeyed { history: enabled }",
        "public.edits_only { history: update }",
        "public.hooked { history: enabled }",
        "public.own_writer { history: enabled; history-writer: counting }",
        "public.folders { tenant-filter: account_id; history: enabled }",
        "public.prices { history: enabled }",
        "public.lockers { tenant-filter: account_id }",
        "public.handovers { tenant-filter: account_id; history: enabled }",
        "public.plain_handovers { tenant-filter: account_id }",
        "public.hooked_handovers { tenant-filter: account_id }",
        "public.numbered { history: enabled; bulk-batch-threshold: 0 }",
        "public.plain_folders { tenant-filter: account_id }",
        "public.bookings { history: enabled }",
        "public.bookings.slot_id { fk-requires: open = true; fk-requires-code: slot_closed }",
    };

    private readonly CountingHook _hook = new();
    private readonly CountingWriter _writer = new();
    private PostgresGraphQlHost? _host;
    private Statements? _statements;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("history_runs", Ddl, Metadata, services: s =>
        {
            s.AddSingleton<IBeforeCommitMutationHook>(_hook);
            s.AddSingleton<IHistoryWriter>(_writer);
        });
        _statements = new Statements(new NpgsqlConnectionStringBuilder(_host.ConnectionString).Database!);
    }

    public async Task DisposeAsync()
    {
        _statements?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("_operationId: \"op-1\", ")]
    public async Task A_run_takes_one_statement_of_each_kind_and_one_probe_per_parent(string id)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var rows = string.Join(",", Enumerable.Range(0, 300).Select(i =>
            $"{{ insert: {{ project_id: {1 + i % 2}, title: \"t{i}\" }} }}"));

        var reply = await AsMia($$"""mutation { entries_batch({{id}}actions: [{{rows}}]) }""");

        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty("entries_batch").GetInt32().Should().Be(300);
        _statements!.Count("INSERT INTO", "\"entries\"").Should().Be(1);
        _statements.Count("INSERT INTO", "\"change_history\"").Should().Be(1);
        _statements.Count("SELECT", "\"entries\"").Should().Be(1, "the whole run is read back once");
        _statements.Count("SELECT", "\"projects\"").Should().Be(3, "each parent is read and locked once, and both are asked about together after the run");
        (await _host!.CountAsync("""
            SELECT count(*) FROM change_history h JOIN entries e ON h.entity_id = jsonb_build_object('id', e.id)
            WHERE h.op = 'insert' AND h.actor = 'mia' AND h.account_id = 'acct-a' AND h.before IS NULL
              AND h.after->>'title' = e.title AND h.after->>'stamp' = 'stamped ' || e.title
            """)).Should().Be(300);
    }

    /// <summary>The oracle is the single-row insert field, which this path never touches.</summary>
    [SkippableFact]
    public async Task A_run_leaves_the_trail_single_inserts_leave()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        string[] rows =
        {
            "{ project_id: 1, title: \"x\" }",
            "{ project_id: 2, title: \"y\", minutes: 60 }",
            "{ project_id: 1, title: \"z\" }",
            "{ project_id: 2, title: \"w\" }",
        };
        foreach (var row in rows)
            PostgresGraphQlHost.AssertNoErrors(await AsMia($$"""mutation { entries(insert: {{row}}) }"""));
        var single = await TrailAsync("entries");
        await ResetAsync("entries");
        PostgresGraphQlHost.AssertNoErrors(await AsMia(
            $$"""mutation { entries_batch(actions: [{{string.Join(",", rows.Select(r => $"{{ insert: {r} }}"))}}]) }"""));
        var batch = await TrailAsync("entries");

        single.Should().HaveCount(4);
        batch.Should().Equal(single);
    }

    /// <summary>
    /// Each insert moves the earlier rows down, so after the run the first row holds 3. Its image is
    /// what it held when it was written, 1, as it is for single inserts.
    /// </summary>
    [SkippableFact]
    public async Task A_later_rows_trigger_does_not_reach_an_earlier_image()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { ranked_batch(actions: [{ insert: { id: 1 } }, { insert: { id: 2 } }, { insert: { id: 3 } }]) }
            """));

        (await _host!.RowsAsync("SELECT entity_id->>'id' AS id, after->>'place' AS place FROM change_history ORDER BY id"))
            .Select(r => $"{r["id"]}:{r["place"]}").Should().BeEquivalentTo("1:1", "2:1", "3:1");
        (await _host.CountAsync("SELECT place FROM ranked WHERE id = 1")).Should().Be(3);
        (await _host.CountAsync("SELECT count(*) FROM ranked")).Should().Be(3);
    }

    /// <summary>
    /// The price's own trigger clears its flag and the withdrawal's sets it again, so the row reads
    /// back as it was inserted. Written alone, the price's image holds the cleared flag.
    /// </summary>
    [SkippableFact]
    public async Task A_row_changed_and_changed_back_leaves_the_trail_single_inserts_leave()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        string[] rows = { "{ id: 1, item: 7, kind: \"price\" }", "{ id: 2, item: 7, kind: \"withdrawal\" }" };
        foreach (var row in rows)
            PostgresGraphQlHost.AssertNoErrors(await AsMia($$"""mutation { prices(insert: {{row}}) }"""));
        var single = await TrailAsync("prices");
        await ResetAsync("prices");

        PostgresGraphQlHost.AssertNoErrors(await AsMia(
            $$"""mutation { prices_batch(actions: [{{string.Join(",", rows.Select(r => $"{{ insert: {r} }}"))}}]) }"""));

        single[0].Should().Contain("\"is_current\": false");
        (await TrailAsync("prices")).Should().Equal(single);
    }

    /// <summary>The first row's trigger gives its locker to another tenant, so the third may not name it.</summary>
    [SkippableTheory]
    [InlineData("handovers")]
    [InlineData("plain_handovers")]
    [InlineData("hooked_handovers")]
    public async Task A_parent_moved_by_an_earlier_row_refuses_a_later_one(string table)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia($$"""
            mutation { {{table}}_batch(actions: [
              { insert: { id: 1, locker_id: 1, to_account: "acct-b" } },
              { insert: { id: 2, locker_id: 2, to_account: null } },
              { insert: { id: 3, locker_id: 1, to_account: null } }]) }
            """);

        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be("ACCESS_DENIED");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(2);
        (await _host!.CountAsync($"SELECT count(*) FROM {table}")).Should().Be(0);
        (await _host.CountAsync("SELECT count(*) FROM lockers WHERE account_id = 'acct-a'")).Should().Be(2);
    }

    [SkippableTheory]
    [InlineData("handovers")]
    [InlineData("plain_handovers")]
    [InlineData("hooked_handovers")]
    public async Task A_parent_moved_by_the_last_row_is_accepted(string table)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia($$"""
            mutation { {{table}}_batch(actions: [
              { insert: { id: 1, locker_id: 1, to_account: null } }, { insert: { id: 2, locker_id: 1, to_account: "acct-b" } }]) }
            """));

        (await _host!.CountAsync($"SELECT count(*) FROM {table}")).Should().Be(2);
    }

    /// <summary>The number a row takes is stored by the trigger of the row before it.</summary>
    [SkippableFact]
    public async Task A_threshold_of_zero_writes_the_rows_of_a_recorded_table_one_by_one()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { numbered_batch(actions: [{ insert: { id: 1 } }, { insert: { id: 2 } }, { insert: { id: 3 } }]) }
            """));

        (await _host!.RowsAsync("SELECT n.id, n.no, h.after->>'no' AS recorded FROM numbered n JOIN change_history h ON h.entity_id = jsonb_build_object('id', n.id) ORDER BY n.id"))
            .Select(r => $"{r["id"]}:{r["no"]}:{r["recorded"]}").Should().Equal("1:1:1", "2:2:2", "3:3:3");
    }

    [SkippableFact]
    public async Task A_composite_key_names_its_row()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { pairs_batch(actions: [
              { insert: { a: 1, b: "AAAAAAAA-0000-4000-8000-000000000001", note: "one" } },
              { insert: { a: 1, b: "aaaaaaaa-0000-4000-8000-000000000002", note: "two" } }]) }
            """));

        _statements!.Count("INSERT INTO", "\"pairs\"").Should().Be(1);
        _statements.Count("INSERT INTO", "\"change_history\"").Should().Be(1);
        (await _host!.CountAsync("""
            SELECT count(*) FROM change_history h JOIN pairs p ON h.entity_id = jsonb_build_object('a', p.a, 'b', p.b)
            WHERE h.after->>'note' = p.note
            """)).Should().Be(2);
    }

    /// <summary>The per-row writer cannot read back a row under the key the caller gave, and refuses it.</summary>
    [SkippableFact]
    public async Task A_row_stored_under_another_key_is_refused_as_a_single_insert_is()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia("""
            mutation { rekeyed_batch(actions: [{ insert: { id: 1, note: "a" } }, { insert: { id: 2, note: "b" } }]) }
            """);

        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString().Should().Contain("could not read back the row");
        (await _host!.CountAsync("SELECT count(*) FROM rekeyed")).Should().Be(0);
        (await _host.CountAsync("SELECT count(*) FROM change_history")).Should().Be(0);
    }

    [SkippableTheory]
    [InlineData("", "{ project_id: 1, title: \"a\" }", "CONFLICT")]
    [InlineData("_operationId: \"op-1\", ", "{ project_id: 1, title: \"a\" }", "CONFLICT")]
    [InlineData("", "{ project_id: 9, title: \"b\" }", "ACCESS_DENIED")]
    [InlineData("", "{ project_id: 1, title: \"unrecordable\" }", null)]
    public async Task A_refused_row_is_named_and_nothing_is_kept(string id, string refused, string? code)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia($$"""
            mutation { entries_batch({{id}}actions: [
              { insert: { project_id: 1, title: "a" } }, { insert: {{refused}} }, { insert: { project_id: 1, title: "c" } }]) }
            """);

        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(1);
        if (code is not null)
            extensions.GetProperty("code").GetString().Should().Be(code);
        (await _host!.CountAsync("SELECT count(*) FROM entries")).Should().Be(0);
        (await _host.CountAsync("SELECT count(*) FROM change_history")).Should().Be(0);
        (await _host.CountAsync("SELECT count(*) FROM operation_ids")).Should().Be(0);
    }

    [SkippableFact]
    public async Task A_trail_of_edits_only_records_no_insert()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { edits_only_batch(actions: [
              { insert: { id: 1, note: "a" } }, { insert: { id: 2, note: "b" } }, { update: { id: 1, note: "c" } }]) }
            """));

        _statements!.Count("INSERT INTO", "\"edits_only\"").Should().Be(1);
        (await _host!.RowsAsync("SELECT op, before->>'note' AS was, after->>'note' AS now FROM change_history"))
            .Select(r => $"{r["op"]} {r["was"]} {r["now"]}").Should().Equal("update a c");
    }

    /// <summary>A host's before-commit hook may judge a row by those written before it.</summary>
    [SkippableFact]
    public async Task A_host_hook_still_sees_the_earlier_rows()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { hooked_batch(actions: [{ insert: { id: 1 } }, { insert: { id: 2 } }, { insert: { id: 3 } }]) }
            """));

        _hook.RowsSeen.Should().Equal(0, 1, 2);
        (await _host!.CountAsync("SELECT count(*) FROM change_history")).Should().Be(3);
    }

    [SkippableFact]
    public async Task A_hosts_own_history_writer_is_called_after_each_row()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { own_writer_batch(actions: [{ insert: { id: 1 } }, { insert: { id: 2 } }, { insert: { id: 3 } }]) }
            """));

        _writer.RowsSeen.Should().Equal(1, 2, 3);
    }

    /// <summary>A child may name a parent written earlier in the same batch, so this table keeps the per-row order.</summary>
    [SkippableTheory]
    [InlineData("folders", 2)]
    [InlineData("plain_folders", 0)]
    public async Task A_row_may_name_a_parent_inserted_before_it(string table, int recorded)
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await AsMia("""
            mutation { TABLE_batch(actions: [{ insert: { id: 1 } }, { insert: { id: 2, parent_id: 1 } }]) }
            """.Replace("TABLE", table, StringComparison.Ordinal)));

        (await _host!.CountAsync($"SELECT count(*) FROM {table}")).Should().Be(2);
        (await _host.CountAsync("SELECT count(*) FROM change_history")).Should().Be(recorded);
    }

    /// <summary>The first booking's trigger closes the slot, so the second names a closed one.</summary>
    [SkippableFact]
    public async Task A_parent_closed_by_an_earlier_row_refuses_the_next()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await AsMia("""
            mutation { bookings_batch(actions: [{ insert: { id: 1, slot_id: 1 } }, { insert: { id: 2, slot_id: 1 } }]) }
            """);

        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be("slot_closed");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM bookings")).Should().Be(0);
        (await _host.CountAsync("SELECT count(*) FROM change_history")).Should().Be(0);
    }

    private async Task<List<string>> TrailAsync(string table)
        => (await _host!.RowsAsync($"""
                SELECT entity, entity_id::text AS k, op, actor, before::text AS b, after::text AS a, changed_columns::text AS c, account_id
                FROM change_history WHERE entity = 'public.{table}' ORDER BY id
                """))
            .Select(r => string.Join(" | ", r.Values.Select(v => v ?? "null"))).ToList();

    private async Task ResetAsync(string table)
    {
        await using var conn = new NpgsqlConnection(_host!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"TRUNCATE {table}, change_history RESTART IDENTITY", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<JsonDocument> AsMia(string query)
        => (await _host!.SendAsync(query, ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"))).Body;

    private static async Task<long> CountInTransactionAsync(MutationObserverContext context, string table)
    {
        await using DbCommand cmd = context.Connection!.CreateCommand();
        cmd.Transaction = context.Transaction;
        cmd.CommandText = $"SELECT count(*) FROM {table}";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private sealed class CountingHook : IBeforeCommitMutationHook
    {
        public List<long> RowsSeen { get; } = new();

        public bool AppliesTo(IDbTable table) => table.DbName is "hooked" or "hooked_handovers";

        public async ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
        {
            RowsSeen.Add(await CountInTransactionAsync(context, context.Table.DbName));
            return Array.Empty<string>();
        }
    }

    private sealed class CountingWriter : IHistoryWriter
    {
        public List<long> RowsSeen { get; } = new();

        public string Name => "counting";

        public async ValueTask WriteAsync(HistoryRecord record, MutationObserverContext context)
            => RowsSeen.Add(await CountInTransactionAsync(context, "own_writer"));

        public ValueTask EraseAsync(HistoryRecord record, MutationObserverContext context) => ValueTask.CompletedTask;
    }

    /// <summary>The SQL Npgsql ran against one database, from its tracing.</summary>
    private sealed class Statements : IDisposable
    {
        private readonly ConcurrentQueue<string> _sql = new();
        private readonly ActivityListener _listener;

        public Statements(string database)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.GetTagItem("db.namespace") as string == database
                        && activity.GetTagItem("db.query.text") is string sql)
                        _sql.Enqueue(sql);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public int Count(string verb, string table)
            => _sql.Count(s => s.StartsWith(verb, StringComparison.Ordinal)
                               && s.Split("WHERE", 2)[0].Split("VALUES", 2)[0].Contains(table, StringComparison.Ordinal));

        public void Dispose() => _listener.Dispose();
    }
}
