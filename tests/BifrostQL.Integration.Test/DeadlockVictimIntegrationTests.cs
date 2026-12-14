using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A write the database chose as a deadlock victim, through <c>/graphql</c>: refused with
/// <c>SAVE_CONFLICT</c> and the API sentence, with none of its writes kept. Two writers really race
/// on PostgreSQL and SQL Server. The schema is the shape that deadlocks: an <c>AFTER</c> trigger on
/// a line updates its document's stored total, so a line write locks the line and then the
/// document. A gate table names the line whose trigger then waits on a lock the test holds, which
/// pauses one writer at a known point while the other starts.
///
/// <para>The attempt counts are read from a sequence a trigger advances: PostgreSQL does not roll
/// a sequence back, so it counts the statements the server really ran.</para>
/// </summary>
public sealed class DeadlockVictimIntegrationTests
{
    private const string Sentence =
        "Another save conflicted with yours. Nothing was saved. Reload the document, review the changes and try again.";

    private static readonly Caller Ann = new("ann", "ann@example.com");

    // Lines 1-2 belong to estimate 1, 3-4 to estimate 2, 5 to estimate 3 (the independent document).
    private const string PgDdl =
        """
        CREATE TABLE estimates (id int PRIMARY KEY, total int NOT NULL DEFAULT 0, note text NOT NULL DEFAULT '');
        CREATE TABLE estimate_lines (id int PRIMARY KEY, estimate_id int NOT NULL REFERENCES estimates(id), amount int NOT NULL);
        CREATE TABLE gate (line_id int PRIMARY KEY);
        CREATE FUNCTION estimate_lines_total() RETURNS trigger LANGUAGE plpgsql AS $tr$
        DECLARE
          e int := CASE WHEN TG_OP = 'DELETE' THEN OLD.estimate_id ELSE NEW.estimate_id END;
          l int := CASE WHEN TG_OP = 'DELETE' THEN OLD.id ELSE NEW.id END;
        BEGIN
          UPDATE estimates SET total = (SELECT COALESCE(SUM(amount), 0) FROM estimate_lines WHERE estimate_id = e) WHERE id = e;
          IF EXISTS (SELECT 1 FROM gate WHERE line_id = l) THEN
            PERFORM pg_advisory_xact_lock_shared(4242);
          END IF;
          RETURN NULL;
        END
        $tr$;
        CREATE TRIGGER estimate_lines_total AFTER INSERT OR UPDATE OR DELETE ON estimate_lines
          FOR EACH ROW EXECUTE FUNCTION estimate_lines_total();
        INSERT INTO estimates (id) VALUES (1), (2), (3);
        INSERT INTO estimate_lines (id, estimate_id, amount) VALUES (1, 1, 1), (2, 1, 2), (3, 2, 3), (4, 2, 4), (5, 3, 5);
        """;

    // ---- PostgreSQL ----------------------------------------------------------------------------

    /// <summary>
    /// Two batches lock two documents in opposite orders. Listing <c>40P01</c> in
    /// <c>db-error-passthrough</c> does not hand the victim the database's text.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Postgres_ADeadlockedBatch_IsRefusedWholeWithTheSentence(bool listed)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartPostgresAsync(PgDdl,
            listed ? new[] { ":root { db-error-passthrough: 40P01 }" } : Array.Empty<string>());
        await using var gate = await PgGate.HoldAsync(host.ConnectionString, line: 1);

        var first = host.QueryAsync(FirstBatch, Ann);
        var firstPid = await gate.WaitForPausedAsync();
        var second = host.QueryAsync(SecondBatch, Ann);
        await gate.WaitForBlockedByAsync(firstPid);

        await gate.ReleaseAsync();
        await AssertOneVictimAsync(host, PgLinesSql, (await first).Body, (await second).Body);
    }

    // Every insert into notes advances note_attempts and fails as a deadlock victim; every claim in
    // operation_ids advances claim_attempts and fails with the state in claim_failure.
    private const string CountingDdl =
        """
        CREATE TABLE notes (id serial PRIMARY KEY, title text NOT NULL);
        CREATE TABLE memos (id serial PRIMARY KEY, title text NOT NULL);
        CREATE TABLE operation_ids (tenant text NOT NULL, caller text NOT NULL, operation_id text NOT NULL, field_name text NOT NULL,
            table_name text NOT NULL, action text NOT NULL, target_key text NOT NULL, input_hash text NOT NULL,
            result text NULL, created_at timestamptz NOT NULL, PRIMARY KEY (tenant, caller, operation_id, field_name));
        CREATE TABLE claim_failure (state text NOT NULL);
        CREATE SEQUENCE note_attempts;
        CREATE SEQUENCE claim_attempts;
        CREATE FUNCTION notes_deadlock() RETURNS trigger LANGUAGE plpgsql AS $tr$
        BEGIN
          PERFORM nextval('note_attempts');
          RAISE EXCEPTION 'injected deadlock' USING ERRCODE = '40P01';
        END $tr$;
        CREATE TRIGGER notes_deadlock BEFORE INSERT ON notes FOR EACH STATEMENT EXECUTE FUNCTION notes_deadlock();
        CREATE FUNCTION claim_fails() RETURNS trigger LANGUAGE plpgsql AS $tr$
        DECLARE s text := (SELECT state FROM claim_failure);
        BEGIN
          PERFORM nextval('claim_attempts');
          RAISE EXCEPTION 'injected %', s USING ERRCODE = s;
        END $tr$;
        CREATE TRIGGER claim_fails BEFORE INSERT ON operation_ids FOR EACH STATEMENT EXECUTE FUNCTION claim_fails();
        """;

    /// <summary>
    /// A statement that writes several of a batch's rows and is the victim runs once: its rows are
    /// not replayed one by one to find a refused one. The upsert keeps the second batch off the
    /// bulk path, on the shared multi-row INSERT.
    /// </summary>
    [SkippableTheory]
    [InlineData("{ insert: { title: \"a\" } }, { insert: { title: \"b\" } }")]
    [InlineData("{ insert: { title: \"a\" } }, { insert: { title: \"b\" } }, { upsert: { id: 9, title: \"c\" } }")]
    public async Task Postgres_ADeadlockedInsertStatement_IsNotReplayedRowByRow(string actions)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartPostgresAsync(CountingDdl, new[] { ":root { db-error-passthrough: 40P01 }" });

        var (_, body) = await host.QueryAsync($"mutation {{ notes_batch(actions: [{actions}]) }}", Ann);

        AssertSaveConflict(body);
        (await host.ScalarAsync("SELECT last_value FROM note_attempts")).Should().Be(1L, "the victim's statement ran once");
        (await host.ScalarAsync("SELECT count(*) FROM notes")).Should().Be(0L);
    }

    /// <summary>
    /// The claim of an operation id is retried once for a deadlock victim, and not at all for a
    /// serialization failure, which is not one.
    /// </summary>
    [SkippableTheory]
    [InlineData("40P01", 2L, BifrostExecutionError.SaveConflictCode)]
    [InlineData("40001", 1L, BifrostExecutionError.DatabaseErrorCode)]
    public async Task Postgres_AnOperationIdClaim_IsRetriedForADeadlockOnly(string state, long attempts, string code)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartPostgresAsync(
            CountingDdl + $"INSERT INTO claim_failure VALUES ('{state}');",
            new[]
            {
                ":root { operation-id-store: public.operation_ids }",
                "public.operation_ids { visibility: hidden }",
                "public.memos { operation-id: optional }",
            });

        var (_, body) = await host.QueryAsync("mutation { memos(insert: { title: \"a\" }, _operationId: \"op-1\") }", Ann);

        ErrorOf(body)!.Value.GetProperty("extensions").GetProperty("code").GetString().Should().Be(code, body.RootElement.GetRawText());
        (await host.ScalarAsync("SELECT last_value FROM claim_attempts")).Should().Be(attempts);
        (await host.ScalarAsync("SELECT count(*) FROM memos")).Should().Be(0L);
    }

    private static JsonElement? ErrorOf(JsonDocument body)
        => body.RootElement.TryGetProperty("errors", out var errors) ? errors[0] : null;

    private static void AssertSaveConflict(JsonDocument body)
    {
        var error = ErrorOf(body);
        error.Should().NotBeNull(body.RootElement.GetRawText());
        error!.Value.GetProperty("message").GetString().Should().Be(Sentence);
        error.Value.GetProperty("extensions").GetProperty("code").GetString().Should().Be(BifrostExecutionError.SaveConflictCode);
    }

    // First touches document 1 then 2; second touches document 2 then 1.
    private const string FirstBatch =
        "mutation { estimate_lines_batch(actions: [{ update: { id: 1, amount: 11 } }, { update: { id: 3, amount: 33 } }]) }";
    private const string SecondBatch =
        "mutation { estimate_lines_batch(actions: [{ update: { id: 4, amount: 44 } }, { update: { id: 2, amount: 22 } }]) }";

    private static async Task AssertOneVictimAsync(Host host, string linesSql, JsonDocument first, JsonDocument second)
    {
        var errors = new[] { first, second }.Select(ErrorOf).ToList();
        errors.Count(e => e is not null).Should().Be(1, $"one batch is the deadlock victim: {first.RootElement} / {second.RootElement}");
        AssertSaveConflict(errors[0] is null ? second : first);

        // The survivor's two lines changed and the victim's two did not: nothing of it was saved.
        var lines = (string?)await host.ScalarAsync(linesSql);
        if (errors[0] is null)
            lines.Should().Be("1:11,2:2,3:33,4:4,5:5");
        else
            lines.Should().Be("1:1,2:22,3:3,4:44,5:5");
        await AssertTotalsAreFreshAsync(host);
    }

    private const string PgLinesSql = "SELECT string_agg(id || ':' || amount, ',' ORDER BY id) FROM estimate_lines";

    private const string SqlServerLinesSql =
        "SELECT STRING_AGG(CONCAT(id, ':', amount), ',') WITHIN GROUP (ORDER BY id) FROM estimate_lines";

    private static async Task AssertTotalsAreFreshAsync(Host host)
    {
        var stale = await host.ScalarAsync(
            "SELECT COUNT(*) FROM estimates e WHERE e.total <> (SELECT COALESCE(SUM(amount), 0) FROM estimate_lines l WHERE l.estimate_id = e.id)");
        Convert.ToInt64(stale).Should().Be(0, "every stored total holds its committed lines");
    }

    /// <summary>
    /// The test's side connection on PostgreSQL: it holds advisory lock 4242, which a gated line's
    /// trigger waits on, and reads <c>pg_stat_activity</c> / <c>pg_blocking_pids</c>.
    /// </summary>
    private sealed class PgGate : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private bool _held = true;

        private PgGate(NpgsqlConnection connection) => _connection = connection;

        public static async Task<PgGate> HoldAsync(string connectionString, int line)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var gate = new PgGate(connection);
            await gate.ExecAsync($"INSERT INTO gate VALUES ({line})");
            await gate.ExecAsync("SELECT pg_advisory_lock(4242)");
            return gate;
        }

        /// <summary>The pid of the writer paused at the gate, once it waits there.</summary>
        public async Task<int> WaitForPausedAsync()
            => (await PollAsync(
                "SELECT pid, query FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() " +
                "AND wait_event_type = 'Lock' AND wait_event = 'advisory'")).Pid;

        /// <summary>The writer that waits on <paramref name="holder"/>, once it does.</summary>
        public Task<(int Pid, string Query)> WaitForBlockedByAsync(int holder)
            => PollAsync(
                "SELECT pid, query FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() " +
                $"AND {holder} = ANY(pg_blocking_pids(pid))");

        public async Task ReleaseAsync()
        {
            if (!_held) return;
            _held = false;
            await ExecAsync("SELECT pg_advisory_unlock(4242)");
        }

        private async Task<(int Pid, string Query)> PollAsync(string sql)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                await using (var cmd = new NpgsqlCommand(sql, _connection))
                await using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                        return (reader.GetInt32(0), reader.GetString(1));
                }
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"No backend matched within 30 s: {sql}");
                await Task.Delay(25);
            }
        }

        private async Task ExecAsync(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, _connection);
            await cmd.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await ReleaseAsync();
            await _connection.DisposeAsync();
        }
    }

    // ---- SQL Server ----------------------------------------------------------------------------

    private static readonly string[] SqlServerBatches =
    {
        "CREATE TABLE estimates (id int PRIMARY KEY, total int NOT NULL DEFAULT 0, note nvarchar(100) NOT NULL DEFAULT '')",
        "CREATE TABLE estimate_lines (id int PRIMARY KEY, estimate_id int NOT NULL REFERENCES estimates(id), amount int NOT NULL)",
        "CREATE INDEX ix_estimate_lines_estimate ON estimate_lines (estimate_id)",
        "CREATE TABLE gate (line_id int PRIMARY KEY)",
        """
        CREATE TRIGGER estimate_lines_total ON estimate_lines AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          UPDATE e SET total = (SELECT COALESCE(SUM(l.amount), 0) FROM estimate_lines l WHERE l.estimate_id = e.id)
          FROM estimates e WHERE e.id IN (SELECT estimate_id FROM inserted UNION SELECT estimate_id FROM deleted);
          IF EXISTS (SELECT 1 FROM gate g WHERE g.line_id IN (SELECT id FROM inserted UNION SELECT id FROM deleted))
          BEGIN
            DECLARE @r int;
            EXEC @r = sp_getapplock @Resource = 'gate4242', @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 60000;
          END
        END
        """,
        "INSERT INTO estimates (id) VALUES (1), (2), (3)",
        "INSERT INTO estimate_lines VALUES (1, 1, 1), (2, 1, 2), (3, 2, 3), (4, 2, 4), (5, 3, 5)",
    };

    [SkippableFact]
    public async Task SqlServer_ADeadlockedBatch_IsRefusedWholeWithTheSentence()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await Host.StartSqlServerAsync(SqlServerBatches, Array.Empty<string>());
        await using var gate = await SqlGate.HoldAsync(host.ConnectionString, line: 1);

        var first = host.QueryAsync(FirstBatch, Ann);
        var (firstSession, _) = await gate.WaitForBlockedByAsync(gate.Session);
        var second = host.QueryAsync(SecondBatch, Ann);
        await gate.WaitForBlockedByAsync(firstSession);

        await gate.ReleaseAsync();
        await AssertOneVictimAsync(host, SqlServerLinesSql, (await first).Body, (await second).Body);
    }

    /// <summary>
    /// The test's side connection on SQL Server: it holds application lock <c>gate4242</c>
    /// exclusively, which a gated line's trigger waits on, and reads <c>sys.dm_exec_requests</c>.
    /// </summary>
    private sealed class SqlGate : IAsyncDisposable
    {
        private readonly SqlConnection _connection;
        private bool _held = true;

        private SqlGate(SqlConnection connection, int session)
        {
            _connection = connection;
            Session = session;
        }

        public int Session { get; }

        public static async Task<SqlGate> HoldAsync(string connectionString, int line)
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var insert = new SqlCommand($"INSERT INTO gate VALUES ({line})", connection))
                await insert.ExecuteNonQueryAsync();
            await using (var hold = new SqlCommand(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'gate4242', @LockMode = 'Exclusive', @LockOwner = 'Session'; SELECT @@SPID",
                connection))
                return new SqlGate(connection, Convert.ToInt32(await hold.ExecuteScalarAsync()));
        }

        /// <summary>The session that waits on <paramref name="holder"/>, and its statement, once it does.</summary>
        public async Task<(int Session, string Query)> WaitForBlockedByAsync(int holder)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            const string sql =
                "SELECT TOP 1 r.session_id, t.text FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t " +
                "WHERE r.blocking_session_id = @holder";
            while (true)
            {
                await using (var cmd = new SqlCommand(sql, _connection))
                {
                    cmd.Parameters.AddWithValue("@holder", (short)holder);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                        return (reader.GetInt16(0), reader.GetString(1));
                }
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"No session waited on {holder} within 30 s.");
                await Task.Delay(25);
            }
        }

        public async Task ReleaseAsync()
        {
            if (!_held) return;
            _held = false;
            await using var cmd = new SqlCommand(
                "EXEC sp_releaseapplock @Resource = 'gate4242', @LockOwner = 'Session'", _connection);
            await cmd.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await ReleaseAsync();
            await _connection.DisposeAsync();
        }
    }
}
