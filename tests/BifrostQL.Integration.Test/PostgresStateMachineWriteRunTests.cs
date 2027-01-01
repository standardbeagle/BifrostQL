using System.Collections.Concurrent;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Operations;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A run of updates in a <c>&lt;table&gt;_batch</c> on a table with a state machine shares its
/// statement, and answers what the rows would answer one by one: each transition judged by the
/// row's own state, author and recorded actors at its own turn. Every table has a twin whose
/// <c>bulk-batch-threshold</c> is 0, which the same actions are sent to for comparison.
/// </summary>
public sealed class PostgresStateMachineWriteRunTests : IAsyncLifetime
{
    // A row's note is an instruction to its trigger, so one row of a run can change what the next
    // row is judged by.
    private const string TableDdl =
        """
        CREATE TABLE {0} (
            id INT PRIMARY KEY, account_id TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'open', created_by TEXT NULL,
            submitted_by JSONB NULL, project_id INT NOT NULL DEFAULT 1, note TEXT, version INT NOT NULL DEFAULT 1);
        INSERT INTO {0} (id, account_id, status, created_by, submitted_by)
            SELECT i, 'acct-a', 'submitted', 'zoe', '["zoe"]' FROM generate_series(1, 100) i;
        INSERT INTO {0} (id, account_id, status, created_by, submitted_by)
            SELECT i, 'acct-a', 'open', 'zoe', '["zoe"]' FROM generate_series(101, 200) i;
        INSERT INTO {0} (id, account_id, status, created_by, submitted_by) VALUES
            (901, 'acct-a', 'submitted', 'mia', '["zoe"]'), (902, 'acct-a', 'submitted', 'zoe', '["zoe", "mia"]'),
            (903, 'acct-a', 'submitted', NULL, '["zoe"]'), (904, 'acct-a', 'submitted', 'zoe', NULL),
            (905, 'acct-a', 'submitted', 'zoe', '[]'), (906, 'acct-a', 'approved', 'zoe', '["zoe"]'),
            (907, 'acct-b', 'submitted', 'zoe', '["zoe"]'), (908, 'acct-a', 'open', 'zoe', NULL),
            (909, 'acct-a', 'Submitted', 'zoe', '["zoe"]');
        INSERT INTO {0} (id, account_id, status, created_by, submitted_by, project_id) VALUES
            (910, 'acct-a', 'submitted', 'zoe', '["zoe"]', 9);
        CREATE TRIGGER {0}_after AFTER UPDATE OR DELETE ON {0} FOR EACH ROW EXECUTE FUNCTION after_write();
        """;

    private const string Ddl =
        """
        CREATE FUNCTION after_write() RETURNS trigger LANGUAGE plpgsql AS
            $$
            DECLARE told TEXT := CASE WHEN TG_OP = 'DELETE' THEN OLD.note ELSE NEW.note END;
                    this INT := CASE WHEN TG_OP = 'DELETE' THEN OLD.id ELSE NEW.id END;
                    change TEXT := CASE told
                        WHEN 'author next' THEN 'created_by = ''mia'''
                        WHEN 'author later' THEN 'created_by = ''mia'''
                        WHEN 'record next' THEN 'submitted_by = ''["zoe", "mia"]'''
                        WHEN 'record later' THEN 'submitted_by = ''["ann"]'''
                        WHEN 'reopen next' THEN 'status = ''open'''
                    END;
            BEGIN
                IF change IS NOT NULL THEN
                    EXECUTE format('UPDATE %I SET %s WHERE id = $1', TG_TABLE_NAME, change)
                        USING this + CASE WHEN told LIKE '%later' THEN 2 ELSE 1 END;
                END IF;
                RETURN NULL;
            END $$;
        CREATE TABLE members (project_id INT NOT NULL, person_id TEXT NOT NULL, PRIMARY KEY (project_id, person_id));
        INSERT INTO members VALUES (1, 'mia');
        CREATE TABLE change_history (
            id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL, op TEXT NOT NULL,
            actor TEXT NULL, changed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            before JSONB NULL, after JSONB NULL, changed_columns JSONB NULL, account_id TEXT);
        """;

    private const string Machine =
        "tenant-filter: account_id; state-column: status; initial-state: open; states: open,submitted,approved; "
        + "transitions: open->submitted|submitted->open|submitted->approved[approver]|approved->open[owner]; "
        + "transition-actors: submitted:submitted_by; "
        + "transition-not-by: submitted->approved:created_by, submitted->approved:submitted_by; "
        + "transition-not-by-messages: submitted->approved = Someone else has to approve it.";

    /// <summary>Each table's rules beside its state machine.</summary>
    private static readonly (string Table, string Rules)[] Tables =
    {
        ("weeks", "concurrency-token: version"),
        ("logged", "history: enabled; concurrency-token: version"),
        ("scoped", "history: enabled; policy-write-scope: project_id in public.members(project_id: person_id = {user_id})"),
    };

    private sealed class Transitions : IStateTransitionObserver
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public ValueTask OnTransitionAsync(StateTransitionInfo transition, IDictionary<string, object?> userContext)
        {
            Seen.Enqueue($"{string.Join(",", transition.EntityKey.Values)}: {transition.From}->{transition.To} by {transition.Actor}");
            return ValueTask.CompletedTask;
        }
    }

    private readonly Transitions _transitions = new();
    private PostgresGraphQlHost? _host;
    private NpgsqlStatements? _statements;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        var ddl = Ddl + string.Concat(Tables.SelectMany(t => new[] { t.Table, t.Table + "_single" })
            .Select(t => TableDdl.Replace("{0}", t, StringComparison.Ordinal)));
        var metadata = new List<string> { ":root { history-table: public.change_history; user-audit-key: user_id; operations: annotate[approver] }" };
        foreach (var (table, rules) in Tables)
        {
            metadata.Add($"public.{table} {{ {Machine}; {rules}; bulk-batch-threshold: 2 }}");
            metadata.Add($"public.{table}_single {{ {Machine}; {rules}; bulk-batch-threshold: 0 }}");
            metadata.Add($"public.{table}.created_by {{ populate: created-by }}");
            metadata.Add($"public.{table}_single.created_by {{ populate: created-by }}");
        }
        _host = await PostgresGraphQlHost.StartAsync("state_writes", ddl, metadata,
            bifrost: options => options.AddOperation<Annotate>(),
            replaced: services => services.AddSingleton(new StateTransitionObservers(new IStateTransitionObserver[] { _transitions })));
        _statements = new NpgsqlStatements(new NpgsqlConnectionStringBuilder(_host.ConnectionString).Database!);
    }

    public async ValueTask DisposeAsync()
    {
        _statements?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("weeks", 2)]
    [InlineData("logged", 5)]
    [InlineData("scoped", 6)]
    public async Task A_run_of_approvals_takes_one_statement(string table, int reads)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 100)
            .Select(i => $"update: {{ id: {i}, status: \"approved\"{Version(table)} }}").ToArray();

        PostgresGraphQlHost.AssertNoErrors(await BatchAsync(table, actions));

        Shared(table).Should().Be(1);
        _statements!.Count("SELECT", $"\"{table}\"").Should().BeLessThanOrEqualTo(reads, "rows are read together, never one by one");
        (await _host!.CountAsync($"SELECT count(*) FROM {table} WHERE id <= 100 AND status = 'approved'")).Should().Be(100);
        _transitions.Seen.Should().HaveCount(100);
    }

    /// <summary>A shared statement stores what a single write stores: the spelling <c>states</c> declares.</summary>
    [Fact]
    public async Task A_run_stores_the_declared_spelling_however_the_state_was_sent()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 100)
            .Select(i => $"update: {{ id: {i}, status: \"{(i % 2 == 0 ? "APPROVED" : "Approved")}\", version: 1 }}").ToArray();

        PostgresGraphQlHost.AssertNoErrors(await BatchAsync("weeks", actions));

        Shared("weeks").Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM weeks WHERE id <= 100 AND status = 'approved'")).Should().Be(100);
        _transitions.Seen.Should().HaveCount(100).And.OnlyContain(seen => seen.Contains("submitted->approved "));
    }

    /// <summary>Rows in different states each keep a check of their own state, so each state is a run.</summary>
    [Fact]
    public async Task Rows_that_leave_different_states_are_a_run_each()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAsSingleWritesAsync("weeks", sharedAtLeast: 2,
            Move(1, "approved"), Move(2, "approved"), Move(101, "submitted"), Move(102, "submitted"));
    }

    /// <summary>Each batch, with the fewest shared statements that show it took the fast path.</summary>
    public static TheoryData<string, int, string[]> Batches()
    {
        var data = new TheoryData<string, int, string[]>();
        foreach (var (table, _) in Tables)
        {
            // Allowed.
            data.Add(table, 1, new[] { Move(1, "approved"), Move(2, "approved"), Move(3, "approved") });
            data.Add(table, 1, new[] { Move(1, "open"), Move(2, "open") });
            data.Add(table, 1, new[] { Move(101, "submitted"), Move(908, "submitted") });
            data.Add(table, 1, new[] { Move(1, "submitted"), Move(2, "submitted") });
            data.Add(table, 1, new[] { Move(909, "approved"), Move(1, "approved") });
            data.Add(table, 1, new[] { "update: { id: 1, note: \"x\", version: 1 }", "update: { id: 906, note: \"y\", version: 1 }" });
            data.Add(table, 1, new[] { Move(1, "approved"), Move(2, "approved"), "delete: { id: 3 }", "delete: { id: 906 }" });
            data.Add(table, 1, new[]
            {
                Move(1, "approved"), Move(2, "approved"), "insert: { id: 2001, note: \"new\" }", "insert: { id: 2002, note: \"new\" }",
                Move(2001, "submitted"), Move(101, "submitted"),
            });
            // An update that only sets a value the server owns has nothing left to write.
            data.Add(table, 0, new[] { Move(1, "approved"), "update: { id: 2, created_by: \"x\" }" });
            // Inserts share a statement with their neighbours of the same columns, in the batch's order.
            data.Add(table, 0, new[]
            {
                "insert: { id: 2001, status: \"open\", note: \"a\" }", "insert: { id: 2002, status: \"open\", note: \"b\" }",
                "insert: { id: 2003, note: \"c\" }", "insert: { id: 2004, status: \"open\", note: \"d\" }",
            });
            // Refused: the state, the grant, the author, a recorded or unknown actor, a value the server records.
            data.Add(table, 0, new[] { Move(1, "approved"), Move(101, "approved") });
            data.Add(table, 0, new[] { Move(1, "open"), Move(906, "open") });
            data.Add(table, 0, new[] { Move(1, "approved"), Move(2, "nowhere") });
            foreach (var row in new[] { 901, 902, 903, 904, 905 })
                data.Add(table, 0, new[] { Move(1, "approved"), Move(row, "approved"), Move(2, "approved") });
            data.Add(table, 0, new[] { Move(1, "approved"), "update: { id: 2, submitted_by: \"[]\", version: 1 }" });
            data.Add(table, 0, new[] { "insert: { id: 2001, status: \"approved\" }", Move(1, "approved"), Move(2, "approved") });
            // Refused as a row that does not exist: another tenant's, and one that is not there.
            data.Add(table, 0, new[] { Move(1, "approved"), Move(907, "approved") });
            data.Add(table, 0, new[] { Move(1, "approved"), Move(5000, "approved") });
            data.Add(table, 0, new[] { "update: { id: 1, note: \"x\", version: 1 }", "update: { id: 5000, note: \"y\", version: 1 }" });
            // Out of the write scope, where the table has one.
            data.Add(table, 0, new[] { Move(1, "approved"), Move(910, "approved") });
            // A trigger of one row changes what a later row of its run, or of the next run, is judged by.
            foreach (var note in new[] { "author next", "record next", "reopen next" })
            {
                data.Add(table, 0, new[] { Move(1, "approved", note), Move(2, "approved", "x") });
                data.Add(table, 0, new[]
                {
                    $"update: {{ id: 1, note: \"{note}\", version: 1 }}", "update: { id: 50, note: \"x\", version: 1 }",
                    Move(2, "approved"), Move(3, "approved"),
                });
            }
            data.Add(table, 0, new[] { Move(101, "submitted", "record next"), Move(102, "submitted", "x") });
            data.Add(table, 0, new[] { Move(101, "submitted", "record later"), Move(102, "submitted", "x"), Move(103, "submitted", "y") });
            data.Add(table, 0, new[]
            {
                "update: { id: 101, note: \"record later\", version: 1 }", "update: { id: 150, note: \"x\", version: 1 }",
                Move(103, "submitted"), Move(104, "submitted"),
            });
            data.Add(table, 0, new[]
            {
                "update: { id: 1, note: \"author later\", version: 1 }", "update: { id: 50, note: \"x\", version: 1 }",
                "insert: { id: 2001, note: \"new\" }", Move(3, "approved"), Move(4, "approved"),
            });
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public async Task A_batch_does_what_single_writes_do(string table, int shared, string[] actions)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        await AssertAsSingleWritesAsync(table, shared, actions);
    }

    /// <summary>What a trigger changed was seen only because the run was written, then undone.</summary>
    [Theory]
    [InlineData("author next")]
    [InlineData("record next")]
    public async Task An_approver_a_trigger_names_as_an_actor_is_refused(string note)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await BatchAsync("weeks", Move(1, "approved", note), Move(2, "approved", "x"));

        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Contain("Someone else has to approve it.");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(1);
        Shared("weeks").Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM weeks WHERE id < 3 AND status = 'submitted' AND version = 1")).Should().Be(2);
        _transitions.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stale_version_is_a_conflict_that_names_the_action()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await BatchAsync("weeks", Move(1, "approved"), "update: { id: 2, status: \"approved\", version: 7 }", Move(3, "approved"));

        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be("CONFLICT");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM weeks WHERE status = 'approved'")).Should().Be(1, "only the seeded row is approved");
    }

    /// <summary>The database refuses one key while the rows are read together: the operation still answers as single writes do.</summary>
    [Theory]
    [InlineData("weeks")]
    [InlineData("scoped")]
    public async Task An_operation_names_a_key_the_shared_read_cannot_take(string table)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var answer = Answer(await AnnotateAsync(table, "99999999999"));

        answer.Should().Be(Answer(await AnnotateAsync(table + "_single", "99999999999")));
        answer.Should().EndWith("| 2", "the refusal names the action");
    }

    [Fact]
    public async Task An_operation_shares_the_statement_and_names_a_refused_row()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.FirstError(await AnnotateAsync("weeks", "101", "approved"))
            .GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(2);
        (await _host!.CountAsync("SELECT count(*) FROM weeks WHERE id IN (1, 2, 3) AND status = 'submitted' AND version = 1")).Should().Be(3);
        Shared("weeks").Should().Be(0);

        PostgresGraphQlHost.AssertNoErrors(await AnnotateAsync("weeks", "3"));
        Shared("weeks").Should().Be(1);
        (await _host.CountAsync("SELECT count(*) FROM weeks WHERE note = 'op'")).Should().Be(3);
    }

    /// <summary>A threshold of 0 keeps the inserts of the table one by one as well.</summary>
    [Fact]
    public async Task Inserts_share_a_statement_unless_the_threshold_is_zero()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(2001, 5).Select(i => $"insert: {{ id: {i}, status: \"open\" }}").ToArray();

        PostgresGraphQlHost.AssertNoErrors(await BatchAsync("weeks", actions));
        PostgresGraphQlHost.AssertNoErrors(await BatchAsync("weeks_single", actions));

        _statements!.Count("INSERT INTO", "\"weeks\"").Should().Be(1);
        _statements.Count("INSERT INTO", "\"weeks_single\"").Should().Be(5);
        (await _host!.CountAsync("SELECT count(*) FROM weeks WHERE id > 2000 AND submitted_by = '[]'")).Should().Be(5);
    }

    /// <summary>Writes a note, and a state when one is given, on rows 1 and 2 and on a third.</summary>
    private sealed class Annotate : IBifrostOperation
    {
        public string Name => "annotate";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => "(table: String!, third: String!, status: String): Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            var third = long.Parse(context.GetArgument<string>("third")!, System.Globalization.CultureInfo.InvariantCulture);
            return await context.DeltaAsync(context.GetArgument<string>("table")!, new BifrostDelta
            {
                Updated = new[] { 1L, 2L, third }.Select(id =>
                {
                    var row = new Dictionary<string, object?> { ["id"] = id, ["note"] = "op", ["version"] = 1 };
                    if (context.GetArgument<string>("status") is { } status)
                        row["status"] = status;
                    return (IReadOnlyDictionary<string, object?>)row;
                }).ToList(),
            });
        }
    }

    private async Task<JsonDocument> AnnotateAsync(string table, string third, string? status = null)
        => (await _host!.SendAsync(
            $"mutation {{ annotate(table: \"{table}\", third: \"{third}\"{(status is null ? "" : $", status: \"{status}\"")}) }}",
            ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"), ("X-Test-Role", "approver"))).Body;

    private static string Move(int id, string state, string? note = null)
        => $"update: {{ id: {id}, status: \"{state}\", version: 1{(note is null ? "" : $", note: \"{note}\"")} }}";

    private static string Version(string table) => table == "scoped" ? "" : ", version: 1";

    private int Shared(string table) => _statements!.Count("WITH applied AS (", $"\"{table}\"");

    /// <summary>
    /// The batch on <paramref name="table"/> and on its twin: the same answer, rows, trail and
    /// reported transitions.
    /// </summary>
    private async Task AssertAsSingleWritesAsync(string table, int sharedAtLeast, params string[] actions)
    {
        // Without a concurrency token the version is a column like any other.
        var answer = Answer(await BatchAsync(table, actions));
        var transitions = Drain();
        var expected = Answer(await BatchAsync(table + "_single", actions));
        var expectedTransitions = Drain();

        Shared(table + "_single").Should().Be(0);
        Shared(table).Should().BeGreaterThanOrEqualTo(sharedAtLeast);
        answer.Should().Be(expected.Replace(table + "_single", table, StringComparison.Ordinal));
        (await RowsAsync($"SELECT row_to_json(t)::text AS row FROM {table} t ORDER BY id"))
            .Should().Equal(await RowsAsync($"SELECT row_to_json(t)::text AS row FROM {table}_single t ORDER BY id"));
        (await TrailAsync(table)).Should().Equal(await TrailAsync(table + "_single"));
        transitions.Should().Equal(expectedTransitions);
    }

    private List<string> Drain()
    {
        var seen = _transitions.Seen.ToList();
        _transitions.Seen.Clear();
        return seen;
    }

    private static string Answer(JsonDocument reply)
    {
        if (!reply.RootElement.TryGetProperty("errors", out var errors))
            return reply.RootElement.GetProperty("data").GetRawText();
        var extensions = errors[0].GetProperty("extensions");
        return string.Join(" | ", errors[0].GetProperty("message").GetString(),
            extensions.TryGetProperty("code", out var code) ? code.GetString() : "no code",
            extensions.TryGetProperty("actionIndex", out var index) ? index.GetInt32() : -1);
    }

    private Task<List<string?>> TrailAsync(string table) => RowsAsync(
        "SELECT json_build_array(entity_id, op, actor, before, after, changed_columns)::text AS row "
        + $"FROM change_history WHERE entity LIKE '%{table}' ORDER BY id");

    private async Task<List<string?>> RowsAsync(string sql)
        => (await _host!.RowsAsync(sql)).Select(r => r["row"]).ToList();

    private async Task<JsonDocument> BatchAsync(string table, params string[] actions)
        => (await _host!.SendAsync(
            $"mutation {{ {table}_batch(actions: [{string.Join(",", actions.Select(a => $"{{ {a} }}"))}]) }}",
            ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"), ("X-Test-Role", "approver"))).Body;
}
