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
/// <c>parent-lock</c> on PostgreSQL and SQL Server, through <c>/graphql</c>, with two writers
/// really racing. The schema is the shape that deadlocks: an <c>AFTER</c> trigger on a line updates
/// its document's stored total, so a line write locks the line and then the document. A gate table
/// names the line whose trigger then waits on a lock the test holds, which pauses a writer at a
/// known point (after the line and its document are locked) while the test starts the second
/// writer and reads the database's own lock graph.
///
/// <para>With <c>estimate_lines { parent-lock: estimate_id }</c> the second writer waits on the
/// document before it locks any line, and both commit. Without it the same race deadlocks, and the
/// victim is refused with <c>SAVE_CONFLICT</c> and the API sentence, with none of its writes kept.</para>
/// </summary>
public sealed class ParentLockIntegrationTests
{
    private const string Sentence =
        "Another save conflicted with yours. Nothing was saved. Reload the document, review the changes and try again.";

    private static readonly Caller Ann = new("ann", "ann@example.com");

    private static string[] Metadata(string schema, bool parentLock) => parentLock
        ? new[] { $"{schema}.estimate_lines {{ parent-lock: estimate_id }}" }
        : Array.Empty<string>();

    // Lines 1-2 belong to estimate 1, 3-4 to estimate 2, 5 to estimate 3 (the independent document).
    private const string PgDdl =
        """
        CREATE TABLE estimates (id int PRIMARY KEY, total int NOT NULL DEFAULT 0, note text NOT NULL DEFAULT '');
        CREATE TABLE estimate_lines (id int PRIMARY KEY, estimate_id int NOT NULL REFERENCES estimates(id), amount int NOT NULL,
            version int NOT NULL DEFAULT 1);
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

    private static Task<Host> PgAsync(bool parentLock)
        => Host.StartPostgresAsync(PgDdl, Metadata("public", parentLock));

    // ---- PostgreSQL ----------------------------------------------------------------------------

    /// <summary>
    /// Five's acceptance, by the API: a nested save of document 1 is paused after its first line.
    /// A direct update (or delete) of line 2 waits on the document, not on line 2, which stays
    /// free; a save of another document finishes meanwhile; then both commit.
    /// </summary>
    [SkippableTheory]
    [InlineData("mutation { estimate_lines(update: { id: 2, amount: 20 }) }", "2:20")]
    [InlineData("mutation { estimate_lines(delete: { id: 2 }) }", "")]
    public async Task Postgres_AWriteOfLineTwo_WaitsOnTheDocument_WhileANestedSaveHoldsIt(string second, string lineTwoAfter)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(parentLock: true);
        await using var gate = await PgGate.HoldAsync(host.ConnectionString, line: 1);

        var save = host.QueryAsync(
            "mutation { estimates(save: { id: 1, note: \"saved\", estimate_lines: [{ id: 1, amount: 11 }, { id: 2, amount: 22 }] }) }", Ann);
        var saver = await gate.WaitForPausedAsync();

        var write = host.QueryAsync(second, Ann);
        var waiter = await gate.WaitForBlockedByAsync(saver);
        waiter.Query.Should().Contain("FOR UPDATE").And.Contain("\"estimates\"",
            "the second writer waits on the document's lock, before it locks any line");
        (await gate.IsLineFreeAsync(2)).Should().BeTrue("the waiting writer holds no lock on line 2");

        // A save of an independent document is not held up.
        var independent = await host.QueryAsync("mutation { estimate_lines(update: { id: 5, amount: 50 }) }", Ann);
        NoErrors(independent.Body);

        await gate.ReleaseAsync();
        NoErrors((await save).Body);
        NoErrors((await write).Body);

        var lineTwo = lineTwoAfter.Length == 0 ? "" : "," + lineTwoAfter;
        (await host.ScalarAsync("SELECT string_agg(id || ':' || amount, ',' ORDER BY id) FROM estimate_lines WHERE estimate_id = 1"))
            .Should().Be("1:11" + lineTwo);
        await AssertTotalsAreFreshAsync(host);
    }

    /// <summary>
    /// The lock is a wait, never an answer: once the save that held the document commits, a
    /// waiting write that carries the line's old version is refused <c>CONFLICT</c> as usual, and
    /// one whose line the save left alone commits.
    /// </summary>
    [SkippableTheory]
    [InlineData("{ id: 1, amount: 11, version: 1 }, { id: 2, amount: 22, version: 1 }", BifrostExecutionError.ConflictCode, "1:11,2:22")]
    [InlineData("{ id: 1, amount: 11, version: 1 }", null, "1:11,2:20")]
    public async Task Postgres_AfterTheWait_AStaleVersionStillConflicts_AndAValidOneCommits(string savedLines, string? code, string after)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartPostgresAsync(PgDdl,
            new[] { "public.estimate_lines { parent-lock: estimate_id; concurrency-token: version }" });
        await using var gate = await PgGate.HoldAsync(host.ConnectionString, line: 1);

        var first = host.QueryAsync(
            $"mutation {{ estimates(save: {{ id: 1, note: \"saved\", estimate_lines: [{savedLines}] }}) }}", Ann);
        var firstPid = await gate.WaitForPausedAsync();
        var second = host.QueryAsync("mutation { estimate_lines(update: { id: 2, amount: 20, version: 1 }) }", Ann);
        (await gate.WaitForBlockedByAsync(firstPid)).Query.Should().Contain("\"estimates\"");

        await gate.ReleaseAsync();
        NoErrors((await first).Body);
        var answer = (await second).Body;
        if (code is null)
            NoErrors(answer);
        else
            answer.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be(code);

        (await host.ScalarAsync("SELECT string_agg(id || ':' || amount, ',' ORDER BY id) FROM estimate_lines WHERE estimate_id = 1"))
            .Should().Be(after);
        await AssertTotalsAreFreshAsync(host);
    }

    /// <summary>
    /// Two batches name the same two documents in opposite orders. With parent-lock both lock
    /// document 1 then document 2 before any line, so the second waits for the first and both
    /// commit.
    /// </summary>
    [SkippableFact]
    public async Task Postgres_OppositeParentOrdersInConcurrentBatches_QueueAndBothCommit()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(parentLock: true);
        await using var gate = await PgGate.HoldAsync(host.ConnectionString, line: 1);

        var first = host.QueryAsync(FirstBatch, Ann);
        var firstPid = await gate.WaitForPausedAsync();
        var second = host.QueryAsync(SecondBatch, Ann);
        var waiter = await gate.WaitForBlockedByAsync(firstPid);
        waiter.Query.Should().Contain("FOR UPDATE").And.Contain("\"estimates\"");
        (await gate.IsLineFreeAsync(4)).Should().BeTrue("the second batch locks its documents before its first line");

        await gate.ReleaseAsync();
        NoErrors((await first).Body);
        NoErrors((await second).Body);

        (await host.ScalarAsync(PgLinesSql)).Should().Be("1:11,2:22,3:33,4:44,5:5");
        await AssertTotalsAreFreshAsync(host);
    }

    /// <summary>
    /// The same race with no parent-lock deadlocks: this proves the race above is real, and that
    /// a residual deadlock answers the API sentence with <c>SAVE_CONFLICT</c>, never raw
    /// <c>40P01</c>, and keeps none of the victim's writes.
    /// </summary>
    [SkippableFact]
    public async Task Postgres_WithoutParentLock_TheRaceDeadlocks_AndTheVictimIsRefusedWholeWithTheSentence()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(parentLock: false);
        await using var gate = await PgGate.HoldAsync(host.ConnectionString, line: 1);

        var first = host.QueryAsync(FirstBatch, Ann);
        var firstPid = await gate.WaitForPausedAsync();
        var second = host.QueryAsync(SecondBatch, Ann);
        await gate.WaitForBlockedByAsync(firstPid);

        await gate.ReleaseAsync();
        await AssertOneVictimAsync(host, PgLinesSql, (await first).Body, (await second).Body);
    }

    // First touches document 1 then 2; second touches document 2 then 1.
    private const string FirstBatch =
        "mutation { estimate_lines_batch(actions: [{ update: { id: 1, amount: 11 } }, { update: { id: 3, amount: 33 } }]) }";
    private const string SecondBatch =
        "mutation { estimate_lines_batch(actions: [{ update: { id: 4, amount: 44 } }, { update: { id: 2, amount: 22 } }]) }";

    private static async Task AssertOneVictimAsync(Host host, string linesSql, JsonDocument first, JsonDocument second)
    {
        var errors = new[] { first, second }
            .Select(body => body.RootElement.TryGetProperty("errors", out var e) ? e : (JsonElement?)null)
            .ToList();
        errors.Count(e => e is not null).Should().Be(1, $"one batch is the deadlock victim: {first.RootElement} / {second.RootElement}");
        var error = errors.Single(e => e is not null)!.Value[0];
        error.GetProperty("message").GetString().Should().Be(Sentence);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(BifrostExecutionError.SaveConflictCode);

        // The survivor's two lines changed and the victim's two did not: nothing of it was saved.
        var lines = (string?)await host.ScalarAsync(linesSql);
        lines.Should().BeOneOf("1:11,2:2,3:33,4:4,5:5", "1:1,2:22,3:3,4:44,5:5");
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

    private static void NoErrors(JsonDocument body)
        => body.RootElement.TryGetProperty("errors", out _).Should().BeFalse(body.RootElement.GetRawText());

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

        /// <summary>Whether no other transaction holds a row lock on the line.</summary>
        public async Task<bool> IsLineFreeAsync(int line)
        {
            await using var tx = await _connection.BeginTransactionAsync();
            try
            {
                await using var cmd = new NpgsqlCommand($"SELECT id FROM estimate_lines WHERE id = {line} FOR UPDATE NOWAIT", _connection, tx);
                await cmd.ExecuteScalarAsync();
                return true;
            }
            catch (PostgresException ex) when (ex.SqlState == "55P03")
            {
                return false;
            }
            finally
            {
                await tx.RollbackAsync();
            }
        }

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

    private static Task<Host> SqlServerAsync(bool parentLock)
        => Host.StartSqlServerAsync(SqlServerBatches, Metadata("dbo", parentLock));

    [SkippableFact]
    public async Task SqlServer_OppositeParentOrdersInConcurrentBatches_QueueAndBothCommit()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlServerAsync(parentLock: true);
        await using var gate = await SqlGate.HoldAsync(host.ConnectionString, line: 1);

        var first = host.QueryAsync(FirstBatch, Ann);
        var (firstSession, _) = await gate.WaitForBlockedByAsync(gate.Session);
        var second = host.QueryAsync(SecondBatch, Ann);
        var waiter = await gate.WaitForBlockedByAsync(firstSession);
        waiter.Query.Should().Contain("UPDLOCK").And.Contain("[estimates]",
            "the second batch waits on a document's update lock before it locks any line");

        await gate.ReleaseAsync();
        NoErrors((await first).Body);
        NoErrors((await second).Body);

        (await host.ScalarAsync(SqlServerLinesSql)).Should().Be("1:11,2:22,3:33,4:44,5:5");
        await AssertTotalsAreFreshAsync(host);
    }

    [SkippableFact]
    public async Task SqlServer_WithoutParentLock_TheRaceDeadlocks_AndTheVictimIsRefusedWholeWithTheSentence()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlServerAsync(parentLock: false);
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
