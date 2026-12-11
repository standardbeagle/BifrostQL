using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Monitor;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.MonitorTests;

/// <summary>
/// H-23: cancel a session's statement or end the session, through the DDL preview and confirm
/// path, on real engines. A victim connection runs a long sleep; the pane's session signals it.
/// The pane's own sessions and a login without the right are refused in words.
/// </summary>
public sealed class SessionActionTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public static IEnumerable<object[]> ServerEngines() =>
        [[BifrostDbProvider.SqlServer], [BifrostDbProvider.PostgreSql], [BifrostDbProvider.MySql]];

    [SkippableTheory]
    [MemberData(nameof(ServerEngines))]
    public async Task Ending_a_session_previews_its_statement_then_drops_that_connection(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-session-kill");
        var session = await db.SessionAsync();
        await using var victim = db.CreateConnection();
        await victim.OpenAsync();
        var id = await IdOfAsync(victim, engine);
        var born = await BornAsync(db, engine, id);
        // The control: before the kill, the same-session query finds the victim.
        Convert.ToInt64(await db.ScalarAsync(SameSessionSql(engine, id, born)), CultureInfo.InvariantCulture).Should().Be(1);
        await using var sleep = new Sleeper(victim, engine);
        var sleeping = sleep.Running;

        var plan = await PreviewAsync(session, DbaSessionActions.Kill, id);

        plan.CanApply.Should().BeTrue(plan.CannotApplyReason);
        plan.Statements.Should().Equal(engine switch
        {
            BifrostDbProvider.SqlServer => $"KILL {id}",
            BifrostDbProvider.PostgreSql => $"SELECT pg_terminate_backend({id})",
            _ => $"KILL CONNECTION {id}",
        });
        plan.Warnings.Should().ContainSingle().Which.Should().StartWith($"This ends session {id} (");
        sleeping.IsCompleted.Should().BeFalse("previewing runs nothing");

        var result = await DbaDdlExecutor.ExecuteAsync(session, plan, Ct);

        result.Messages.Should().Equal($"Session {id} was ended.");
        var ended = async () => await sleeping.WaitAsync(TimeSpan.FromSeconds(15));
        await ended.Should().ThrowAsync<Exception>("the victim's connection is dropped mid-statement");
        (await StillThereAsync(db, engine, id, born)).Should().BeFalse();
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.PostgreSql)]
    [InlineData(BifrostDbProvider.MySql)]
    public async Task Cancelling_stops_the_statement_and_leaves_the_session_connected(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-session-cancel");
        var session = await db.SessionAsync();
        await using var victim = db.CreateConnection();
        await victim.OpenAsync();
        var id = await IdOfAsync(victim, engine);
        await using var sleep = new Sleeper(victim, engine);
        var sleeping = sleep.Running;

        var plan = await PreviewAsync(session, DbaSessionActions.Cancel, id);
        plan.CanApply.Should().BeTrue(plan.CannotApplyReason);
        // The sleep must be running before the signal, or there is nothing to cancel.
        await WaitRunningAsync(db, engine, id);
        await DbaDdlExecutor.ExecuteAsync(session, plan, Ct);

        // Postgres fails the statement (57014); MySQL's SLEEP returns 1 when interrupted.
        var outcome = await Record.ExceptionAsync(async () =>
        {
            var value = await sleeping.WaitAsync(TimeSpan.FromSeconds(15));
            Convert.ToInt64(value, CultureInfo.InvariantCulture).Should().Be(1);
        });
        if (engine == BifrostDbProvider.PostgreSql)
            outcome.Should().BeOfType<Npgsql.PostgresException>().Which.SqlState.Should().Be("57014");
        else
            outcome.Should().BeNull();
        (await IdOfAsync(victim, engine)).Should().Be(id, "the session is still connected");
    }

    [SkippableFact]
    public async Task Sql_server_offers_no_cancel_and_says_to_end_the_session_instead()
    {
        Skip.IfNot(DbaTestDb.IsConfigured(BifrostDbProvider.SqlServer), DbaTestDb.NotConfiguredReason(BifrostDbProvider.SqlServer));
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-session-nocancel");
        var plan = await PreviewAsync(await db.SessionAsync(), DbaSessionActions.Cancel, 999);
        plan.CanApply.Should().BeFalse();
        plan.CannotApplyReason.Should().Be(DbaSessionActions.SqlServerCancelReason);
        plan.Statements.Should().BeEmpty();
    }

    [SkippableTheory]
    [MemberData(nameof(ServerEngines))]
    public async Task The_panes_own_session_is_refused_at_preview_and_again_at_apply(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-session-own");
        var session = await db.SessionAsync();
        // A connection of the pane's own (tagged bifrostui-dba), as the monitor's reads use.
        await using var own = await session.OpenAsync(Ct);
        var id = await IdOfAsync(own, engine);

        var plan = await PreviewAsync(session, DbaSessionActions.Kill, id);

        plan.CanApply.Should().BeFalse();
        plan.CannotApplyReason.Should().Be(DbaSessionActions.OwnSessionReason);
        // A plan forced past the preview is refused by apply's own check, and the session lives.
        var forced = async () => await DbaDdlExecutor.ExecuteAsync(session, plan with { CanApply = true, CannotApplyReason = null }, Ct);
        (await forced.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Be(DbaSessionActions.OwnSessionReason);
        (await IdOfAsync(own, engine)).Should().Be(id);
    }

    [SkippableTheory]
    [MemberData(nameof(ServerEngines))]
    public async Task A_login_without_the_right_is_told_which_permission_it_needs(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-session-perm");
        await using var victim = db.CreateConnection();
        await victim.OpenAsync();
        var id = await IdOfAsync(victim, engine);
        await using var reader = await ReadOnlyLogin.CreateAsync(db, new object());

        var plan = await PreviewAsync(reader.Session, DbaSessionActions.Kill, id);

        if (engine != BifrostDbProvider.MySql)
        {
            // SQL Server and Postgres can tell before trying.
            plan.CanApply.Should().BeFalse();
            plan.CannotApplyReason.Should().Be(DbaSessionActions.PermissionMessage(engine));
        }
        // The server's own refusal, when the statement is run anyway, says the same.
        var apply = async () => await DbaDdlExecutor.ExecuteAsync(reader.Session, plan with { CanApply = true, CannotApplyReason = null }, Ct);
        (await apply.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Be(DbaSessionActions.PermissionMessage(engine));
        (await IdOfAsync(victim, engine)).Should().Be(id, "the victim was not ended");
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static async Task<DbaDdlPlan> PreviewAsync(DbaSession session, string action, int id)
    {
        var section = await session.Provider.Ddl.RenderAsync(session,
            new DbaDdlPreviewRequest(action, [], null, new DbaDdlOptions(null, null, null, null, id)), Ct);
        return section.Data ?? throw new InvalidOperationException(section.Unavailable?.Sentence);
    }

    private static async Task<int> IdOfAsync(DbConnection conn, BifrostDbProvider engine)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = engine switch
        {
            BifrostDbProvider.SqlServer => "SELECT @@SPID",
            BifrostDbProvider.PostgreSql => "SELECT pg_backend_pid()",
            _ => "SELECT CONNECTION_ID()",
        };
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The victim's long sleep. Disposing stops it and waits for it, so a failed assertion ends the
    /// test instead of leaving a statement in flight on a connection that is being disposed (which
    /// held the run until the 10-minute hang ceiling).
    /// </summary>
    private sealed class Sleeper : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();

        public Sleeper(DbConnection conn, BifrostDbProvider engine) => Running = SleepAsync(conn, engine, _stop.Token);

        public Task<object?> Running { get; }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await Running.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (Exception)
            {
                // Ended, cancelled or failed: all that matters here is that it is over.
            }
            _stop.Dispose();
        }

        private static async Task<object?> SleepAsync(DbConnection conn, BifrostDbProvider engine, CancellationToken ct)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 60;
            cmd.CommandText = engine switch
            {
                BifrostDbProvider.SqlServer => "WAITFOR DELAY '00:00:30'; SELECT 0",
                BifrostDbProvider.PostgreSql => "SELECT pg_sleep(30)",
                _ => "SELECT SLEEP(30)",
            };
            return await cmd.ExecuteScalarAsync(ct);
        }
    }

    private static string RunningSql(BifrostDbProvider engine, int id) => engine switch
    {
        BifrostDbProvider.PostgreSql => $"SELECT COUNT(*) FROM pg_stat_activity WHERE pid = {id} AND state = 'active' AND query LIKE '%pg_sleep%'",
        _ => $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {id} AND INFO LIKE '%SLEEP%'",
    };

    private static async Task WaitRunningAsync(DbaTestDb db, BifrostDbProvider engine, int id)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Convert.ToInt64(await db.ScalarAsync(RunningSql(engine, id)), CultureInfo.InvariantCulture) == 0)
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("the victim's sleep never showed as running");
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// When the session started. SQL Server hands a freed session id to the next login at once
    /// (often the test's own next query), so "that id is still listed" proves nothing there; the
    /// id with the same start time is the same session.
    /// </summary>
    private static async Task<string> BornAsync(DbaTestDb db, BifrostDbProvider engine, int id) => engine switch
    {
        BifrostDbProvider.SqlServer => Convert.ToString(await db.ScalarAsync(
            $"SELECT CONVERT(varchar(30), login_time, 126) FROM sys.dm_exec_sessions WHERE session_id = {id}"), CultureInfo.InvariantCulture)!,
        BifrostDbProvider.PostgreSql => Convert.ToString(await db.ScalarAsync(
            $"SELECT backend_start::text FROM pg_stat_activity WHERE pid = {id}"), CultureInfo.InvariantCulture)!,
        // MySQL never reuses a connection id while the server runs.
        _ => "",
    };

    /// <summary>Whether the session is still on the server, after the engine has had time to let it go.</summary>
    private static async Task<bool> StillThereAsync(DbaTestDb db, BifrostDbProvider engine, int id, string born)
    {
        var sql = SameSessionSql(engine, id, born);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < until)
        {
            if (Convert.ToInt64(await db.ScalarAsync(sql), CultureInfo.InvariantCulture) == 0)
                return false;
            await Task.Delay(100);
        }
        return true;
    }

    private static string SameSessionSql(BifrostDbProvider engine, int id, string born) => engine switch
    {
        BifrostDbProvider.SqlServer => $"SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = {id} AND CONVERT(varchar(30), login_time, 126) = '{born}'",
        BifrostDbProvider.PostgreSql => $"SELECT COUNT(*) FROM pg_stat_activity WHERE pid = {id} AND backend_start::text = '{born}'",
        _ => $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {id}",
    };
}
