using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A run of updates or deletes on a table with <c>policy-self-deny</c> shares its statement and
/// answers what the rows would answer one by one: the caller's own row is refused by name, also when
/// it became theirs during the batch. Every table has a twin whose <c>bulk-batch-threshold</c> is 0,
/// which the same actions are sent to for comparison.
/// </summary>
public sealed class PostgresSelfDenyWriteRunTests : IAsyncLifetime
{
    // The caller is mia. A row's note tells its trigger to bind the next row to her, or to free it.
    private const string TableDdl =
        """
        CREATE TABLE {0} (
            id INT PRIMARY KEY, account_id TEXT NOT NULL, user_id TEXT NULL, rate INT NOT NULL DEFAULT 1,
            status TEXT NOT NULL DEFAULT 'active', project_id INT NOT NULL DEFAULT 1, created_by TEXT NULL, note TEXT);
        INSERT INTO {0} (id, account_id, user_id) SELECT i, 'acct-a', 'u' || i FROM generate_series(1, 100) i;
        INSERT INTO {0} (id, account_id, user_id) VALUES (901, 'acct-a', 'mia'), (902, 'acct-a', NULL), (903, 'acct-b', 'mia');
        CREATE TRIGGER {0}_after AFTER UPDATE ON {0} FOR EACH ROW EXECUTE FUNCTION bind_next();
        """;

    private const string Ddl =
        """
        CREATE FUNCTION bind_next() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN
                IF NEW.note IN ('bind next', 'free next') THEN
                    EXECUTE format('UPDATE %I SET user_id = $1 WHERE id = $2', TG_TABLE_NAME)
                        USING CASE NEW.note WHEN 'bind next' THEN 'mia' ELSE 'zoe' END, NEW.id + 1;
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

    private static readonly (string Table, string Rules)[] Tables =
    {
        ("staff", ""),
        ("people", "; history: enabled; state-column: status; initial-state: active; states: active,archived; "
            + "transitions: active->archived|archived->active; "
            + "policy-write-scope: project_id in public.members(project_id: person_id = {user_id})"),
    };

    private PostgresGraphQlHost? _host;
    private NpgsqlStatements? _statements;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        var ddl = Ddl + string.Concat(Tables.Append((Table: "keyed", Rules: "")).SelectMany(t => new[] { t.Table, t.Table + "_single" })
            .Select(t => TableDdl.Replace("{0}", t, StringComparison.Ordinal)));
        var metadata = new List<string> { ":root { history-table: public.change_history; user-audit-key: user_id }" };
        foreach (var (table, rules) in Tables)
        {
            metadata.Add($"public.{table} {{ tenant-filter: account_id; policy-actions: read,create,update,delete; policy-self-deny: rate, status{rules}; bulk-batch-threshold: 2 }}");
            metadata.Add($"public.{table}_single {{ tenant-filter: account_id; policy-actions: read,create,update,delete; policy-self-deny: rate, status{rules}; bulk-batch-threshold: 0 }}");
        }
        // The rule names the key, so it covers every update, and a column the server takes out of updates.
        // No tenant filter: that writes its own column, which leaves every update something to set.
        foreach (var (table, threshold) in new[] { ("keyed", 2), ("keyed_single", 0) })
        {
            metadata.Add($"public.{table} {{ policy-actions: read,create,update,delete; policy-self-deny: id, created_by; bulk-batch-threshold: {threshold} }}");
            metadata.Add($"public.{table}.created_by {{ populate: created-by }}");
        }
        _host = await PostgresGraphQlHost.StartAsync("self_writes", ddl, metadata);
        _statements = new NpgsqlStatements(new NpgsqlConnectionStringBuilder(_host.ConnectionString).Database!);
    }

    public async ValueTask DisposeAsync()
    {
        _statements?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("staff", 1)]
    [InlineData("people", 6)] // one of them asks whether a trigger changed the state the run left alone
    public async Task A_run_takes_one_statement(string table, int reads)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await BatchAsync(
            table, Enumerable.Range(1, 100).Select(i => $"update: {{ id: {i}, rate: {i} }}").ToArray()));

        Shared(table).Should().Be(1);
        _statements!.Count("SELECT", $"\"{table}\"").Should().BeLessThanOrEqualTo(reads + 1, "rows are read together, never one by one");
        (await _host!.CountAsync($"SELECT count(*) FROM {table} WHERE id <= 100 AND rate = id")).Should().Be(100);
    }

    /// <summary>Each batch, with the fewest shared statements that show it took the fast path.</summary>
    public static TheoryData<string, int, string[]> Batches()
    {
        var data = new TheoryData<string, int, string[]>();
        foreach (var (table, _) in Tables)
        {
            data.Add(table, 1, new[] { Rate(1), Rate(2), "delete: { id: 3 }", "delete: { id: 4 }" });
            data.Add(table, 1, new[] { Rate(902), Rate(1) });
            data.Add(table, 1, new[] { "update: { id: 1, status: \"archived\" }", "update: { id: 2, status: \"archived\" }" });
            // The caller may change and delete their own row where the rule does not name the column.
            data.Add(table, 1, new[] { "update: { id: 901, note: \"x\" }", "update: { id: 1, note: \"y\" }" });
            data.Add(table, 1, new[] { "delete: { id: 901 }", "delete: { id: 1 }" });
            data.Add(table, 1, new[] { "update: { id: 1, user_id: \"ann\" }", "update: { id: 2, user_id: \"ann\" }" });
            data.Add(table, 1, new[] { "update: { id: 1, user_id: null }", "update: { id: 901, user_id: null }" });
            data.Add(table, 1, new[] { Rate(1), Rate(2), "insert: { id: 2001, user_id: \"ann\", rate: 4 }", Rate(2001), Rate(3) });
            // Where nothing reads the rows first, the statement ran and was undone.
            var undone = table == "staff" ? 1 : 0;
            // The caller's own row, before the batch or by its hand.
            data.Add(table, undone, new[] { Rate(1), Rate(901), Rate(2) });
            data.Add(table, undone, new[] { Rate(1), "update: { id: 901, status: \"archived\" }" });
            data.Add(table, undone, new[] { "update: { id: 1, user_id: \"ann\" }", "update: { id: 2, user_id: \"mia\" }" });
            data.Add(table, undone, new[] { "update: { id: 1, rate: 5, user_id: \"mia\" }", "update: { id: 2, rate: 5, user_id: \"mia\" }" });
            data.Add(table, undone, new[] { Rate(1), Rate(2), "insert: { id: 2001, user_id: \"mia\", rate: 4 }" });
            // Another tenant's row of the caller, and one that is not there, are skipped.
            data.Add(table, undone, new[] { Rate(1), Rate(903) });
            data.Add(table, undone, new[] { Rate(1), Rate(5000) });
            // A trigger binds the next row to the caller, or frees it, in the same run or before a later one.
            data.Add(table, undone, new[] { Rate(1, "bind next"), Rate(2, "x") });
            data.Add(table, undone, new[] { Rate(100, "x"), Rate(1, "bind next"), Rate(3, "x"), Rate(2, "x") });
            data.Add(table, undone, new[]
            {
                "update: { id: 1, note: \"bind next\" }", "update: { id: 3, note: \"x\" }", Rate(2), Rate(4),
            });
            data.Add(table, undone, new[] { "update: { id: 1, note: \"free next\" }", "update: { id: 3, note: \"x\" }", Rate(2), Rate(4) });
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public async Task A_batch_does_what_single_writes_do(string table, int shared, string[] actions)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var answer = Answer(await BatchAsync(table, actions));
        var expected = Answer(await BatchAsync(table + "_single", actions));

        Shared(table + "_single").Should().Be(0);
        Shared(table).Should().BeGreaterThanOrEqualTo(shared);
        answer.Should().Be(expected.Replace(table + "_single", table, StringComparison.Ordinal));
        (await RowsAsync($"SELECT row_to_json(t)::text AS row FROM {table} t ORDER BY id"))
            .Should().Equal(await RowsAsync($"SELECT row_to_json(t)::text AS row FROM {table}_single t ORDER BY id"));
        (await TrailAsync(table)).Should().Equal(await TrailAsync(table + "_single"));
    }

    /// <summary>What the rule judged is not always what the statement sets: a key, or a column the server owns.</summary>
    [Theory]
    [InlineData(1, "update: { id: 1, note: \"x\" }", "update: { id: 2, note: \"y\" }")]
    [InlineData(1, "update: { id: 1, note: \"bind next\" }", "update: { id: 2, note: \"y\" }")]
    [InlineData(1, "update: { id: 1, note: \"x\" }", "update: { id: 901, note: \"y\" }")]
    [InlineData(0, "update: { id: 1, note: \"x\" }", "update: { id: 901, created_by: \"y\" }")]
    public async Task A_rule_over_columns_the_statement_does_not_set_still_holds(int shared, params string[] actions)
        => await A_batch_does_what_single_writes_do("keyed", shared, actions);

    [Theory]
    [InlineData("update: { id: 2, note: \"y\" }", "bind next")]
    [InlineData("update: { id: 901, created_by: \"y\" }", "x")]
    [InlineData("upsert: { id: 901, created_by: \"y\" }", "x")]
    public async Task A_row_judged_by_its_key_is_refused_by_name(string refused, string note)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var extensions = PostgresGraphQlHost.FirstError(await BatchAsync("keyed", $"update: {{ id: 1, note: \"{note}\" }}", refused))
            .GetProperty("extensions");

        extensions.GetProperty("code").GetString().Should().Be("ACCESS_DENIED");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM keyed WHERE note IS NOT NULL")).Should().Be(0);
    }

    /// <summary>The run was written before the trigger's change could be seen, then undone.</summary>
    [Theory]
    [InlineData("staff")]
    [InlineData("people")]
    public async Task A_row_a_trigger_binds_to_the_caller_is_refused_by_name(string table)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var extensions = PostgresGraphQlHost.FirstError(await BatchAsync(table, Rate(1, "bind next"), Rate(2, "x"))).GetProperty("extensions");

        extensions.GetProperty("code").GetString().Should().Be("ACCESS_DENIED");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(1);
        Shared(table).Should().Be(1);
        (await _host!.CountAsync($"SELECT count(*) FROM {table} WHERE rate <> 1 OR user_id = 'mia' AND id < 100")).Should().Be(0);
    }

    private static string Rate(int id, string? note = null)
        => $"update: {{ id: {id}, rate: 7{(note is null ? "" : $", note: \"{note}\"")} }}";

    private int Shared(string table) => _statements!.Count("WITH applied AS (", $"\"{table}\"");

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
            ("X-Test-User", "mia"), ("X-Test-Tenant", "acct-a"))).Body;
}
