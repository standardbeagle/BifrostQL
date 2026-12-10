using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Session;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Dba.Monitor;

/// <summary>
/// Cancel a session's statement or end the session (H-23), from the Monitor's sessions and
/// blocking tiles. It goes through the DDL preview and confirm path: the preview names the session
/// and the one statement (SQL Server <c>KILL n</c>, Postgres <c>pg_cancel_backend</c> /
/// <c>pg_terminate_backend</c>, MySQL <c>KILL QUERY</c> / <c>KILL CONNECTION</c>), and apply runs
/// that statement only.
/// <para>
/// Never bifrostui's own sessions (the connection doing it, or one tagged
/// <see cref="DbaSession.ApplicationName"/>), never a server's system session: refused at preview
/// and again at apply. It is not a schema change, so the DDL write gate does not apply; the
/// permission the engine needs is checked at preview where it can be, and a refusal from the
/// server is reported in words that name that permission.
/// </para>
/// </summary>
public static class DbaSessionActions
{
    public const string Cancel = "session-cancel";
    public const string Kill = "session-kill";

    public static bool Owns(string action) => action is Cancel or Kill;

    public const string MissingSessionMessage = "dba-ddl-preview: a session action needs options.sessionId.";
    public const string OwnSessionReason = "This is one of bifrostui's own sessions. Ending it would stop the pane itself.";
    public const string SystemSessionReason = "This is the server's own session, not a client's. It cannot be ended from here.";
    public const string GoneReason = "That session has ended, or your login cannot see it.";
    public const string NotEndedMessage = "The session had already ended; nothing was done.";
    public const string SqlServerCancelReason =
        "SQL Server cannot cancel another session's statement from T-SQL. End the session instead: KILL rolls back its open transaction.";
    public const string SqliteReason = "SQLite runs inside bifrostui and has no other sessions to end.";

    /// <summary>The refusal when the login lacks the right to signal other sessions, naming that right.</summary>
    public static string PermissionMessage(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer =>
            "Your login cannot end other sessions. SQL Server needs ALTER ANY CONNECTION (on Azure SQL Database, KILL DATABASE CONNECTION).",
        BifrostDbProvider.PostgreSql =>
            "Your role cannot signal that session. Postgres needs membership in pg_signal_backend, or the session's own role; a superuser's session needs a superuser.",
        _ => "Your account cannot end that session. MySQL needs CONNECTION_ADMIN (or SUPER), unless the session is your own user's.",
    };

    private sealed record Target(bool IsOwn, bool IsSystem, string Who);

    public static async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        var id = request.Options.SessionId ?? throw new ArgumentException(MissingSessionMessage);
        var estimate = new DbaDdlEstimate(null, "seconds");
        DbaDdlPlan Refused(string reason, params string[] statements) =>
            new(request.Action, statements, false, [], false, reason, estimate, SessionId: id);

        if (session.Engine == BifrostDbProvider.Sqlite)
            return DbaSection<DbaDdlPlan>.Ok(Refused(SqliteReason));
        if (session.Engine == BifrostDbProvider.SqlServer && request.Action == Cancel)
            return DbaSection<DbaDdlPlan>.Ok(Refused(SqlServerCancelReason));

        var statement = Statement(session.Engine, request.Action, id);
        await using var conn = await session.OpenAsync(ct);
        // The permission first: a SQL Server login without it cannot see other sessions either, and
        // "ended, or you cannot see it" would hide the real reason.
        if (await MayNotSignalAsync(session, conn, id, ct))
            return DbaSection<DbaDdlPlan>.Ok(Refused(PermissionMessage(session.Engine), statement));
        var target = await ProbeAsync(session, conn, id, ct);
        if (target is null)
            return DbaSection<DbaDdlPlan>.Ok(Refused(GoneReason, statement));
        if (target.IsOwn)
            return DbaSection<DbaDdlPlan>.Ok(Refused(OwnSessionReason, statement));
        if (target.IsSystem)
            return DbaSection<DbaDdlPlan>.Ok(Refused(SystemSessionReason, statement));

        var warning = request.Action == Kill
            ? $"This ends session {id} ({target.Who}). Its open transaction is rolled back, which can take as long as the work it undoes, and its client sees the connection drop."
            : $"This stops the statement session {id} ({target.Who}) is running. The session stays connected; its client sees the statement fail.";
        return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan(request.Action, [statement], false, [warning], true, null, estimate, SessionId: id));
    }

    /// <summary>Runs a stored session plan: refuses bifrostui's own and system sessions again, then signals.</summary>
    public static async Task<DbaDdlApplyResponse> ApplyAsync(DbaSession session, DbaDdlPlan plan, CancellationToken ct)
    {
        if (!plan.CanApply || plan.SessionId is not { } id || plan.Statements.Count != 1)
            throw new ArgumentException(plan.CannotApplyReason ?? GoneReason);

        var stopwatch = Stopwatch.StartNew();
        await using var conn = await session.OpenAsync(ct);
        // On the connection that signals, so "own" includes it.
        var target = await ProbeAsync(session, conn, id, ct);
        if (target is { IsOwn: true })
            throw new ArgumentException(OwnSessionReason);
        if (target is { IsSystem: true })
            throw new ArgumentException(SystemSessionReason);

        await using var cmd = session.Command(conn, plan.Statements[0]);
        try
        {
            var result = await cmd.ExecuteScalarAsync(ct);
            // pg_cancel_backend / pg_terminate_backend answer false (with a warning) for a pid that is gone.
            if (session.Engine == BifrostDbProvider.PostgreSql && result is false)
                throw new ArgumentException(NotEndedMessage);
        }
        catch (DbException ex) when (Classify(session.Engine, ex) is { } message)
        {
            BifrostErrorSink.Handled(nameof(DbaSessionActions), "the server refused a session action; reported in words.", ex);
            throw new ArgumentException(message);
        }

        var done = plan.Action == Kill ? $"Session {id} was ended." : $"Session {id}'s statement was cancelled.";
        return new DbaDdlApplyResponse(stopwatch.ElapsedMilliseconds, [done], null);
    }

    /// <summary>The one statement, from the integer id only: no client text reaches it.</summary>
    internal static string Statement(BifrostDbProvider engine, string action, int id)
    {
        if (id <= 0)
            throw new ArgumentException(MissingSessionMessage);
        var n = id.ToString(CultureInfo.InvariantCulture);
        return (engine, action) switch
        {
            (BifrostDbProvider.SqlServer, Kill) => $"KILL {n}",
            (BifrostDbProvider.PostgreSql, Cancel) => $"SELECT pg_cancel_backend({n})",
            (BifrostDbProvider.PostgreSql, Kill) => $"SELECT pg_terminate_backend({n})",
            (BifrostDbProvider.MySql, Cancel) => $"KILL QUERY {n}",
            (BifrostDbProvider.MySql, Kill) => $"KILL CONNECTION {n}",
            _ => throw new ArgumentException("dba-ddl-preview: unknown action."),
        };
    }

    /// <summary>A server refusal in words: the missing permission, or the session already gone.</summary>
    internal static string? Classify(BifrostDbProvider engine, DbException ex) => (engine, ex) switch
    {
        (BifrostDbProvider.SqlServer, SqlException { Number: 6102 or 297 or 300 }) => PermissionMessage(engine),
        (BifrostDbProvider.SqlServer, SqlException { Number: 6106 }) => NotEndedMessage,
        (BifrostDbProvider.PostgreSql, PostgresException { SqlState: "42501" }) => PermissionMessage(engine),
        (BifrostDbProvider.MySql, MySqlException { ErrorCode: MySqlErrorCode.KillDenied or MySqlErrorCode.SpecifiedAccessDeniedError }) => PermissionMessage(engine),
        (BifrostDbProvider.MySql, MySqlException { ErrorCode: MySqlErrorCode.NoSuchThread }) => NotEndedMessage,
        _ => null,
    };

    private const string SqlServerProbe = """
        SELECT CAST(CASE WHEN s.session_id = @@SPID OR ISNULL(s.program_name, '') = @app THEN 1 ELSE 0 END AS int),
               CAST(CASE WHEN s.is_user_process = 0 THEN 1 ELSE 0 END AS int),
               s.login_name, s.host_name, s.program_name
        FROM sys.dm_exec_sessions s WHERE s.session_id = @id
        """;

    private const string PostgresProbe = """
        SELECT CASE WHEN a.pid = pg_backend_pid() OR COALESCE(a.application_name, '') = @app THEN 1 ELSE 0 END,
               CASE WHEN COALESCE(a.backend_type, 'client backend') <> 'client backend' THEN 1 ELSE 0 END,
               a.usename::text, COALESCE(a.client_addr::text, 'local'), a.application_name
        FROM pg_stat_activity a WHERE a.pid = @id
        """;

    private const string MySqlProbe = """
        SELECT CASE WHEN p.ID = CONNECTION_ID() OR EXISTS (SELECT 1 FROM performance_schema.session_connect_attrs a
                     WHERE a.PROCESSLIST_ID = p.ID AND a.ATTR_NAME = 'program_name' AND a.ATTR_VALUE = @app) THEN 1 ELSE 0 END,
               CASE WHEN p.COMMAND = 'Daemon' OR p.USER IN ('system user', 'event_scheduler') THEN 1 ELSE 0 END,
               p.USER, p.HOST, NULL
        FROM information_schema.PROCESSLIST p WHERE p.ID = @id
        """;

    // performance_schema is closed to an account with no grant on it, which is most read-only
    // ones: without the connect attributes only the signalling connection itself is known as own.
    private const string MySqlProbeWithoutAttributes = """
        SELECT CASE WHEN p.ID = CONNECTION_ID() THEN 1 ELSE 0 END,
               CASE WHEN p.COMMAND = 'Daemon' OR p.USER IN ('system user', 'event_scheduler') THEN 1 ELSE 0 END,
               p.USER, p.HOST, NULL
        FROM information_schema.PROCESSLIST p WHERE p.ID = @id
        """;

    private static async Task<Target?> ProbeAsync(DbaSession session, DbConnection conn, int id, CancellationToken ct)
    {
        var sql = session.Engine switch
        {
            BifrostDbProvider.SqlServer => SqlServerProbe,
            BifrostDbProvider.PostgreSql => PostgresProbe,
            _ => MySqlProbe,
        };
        try
        {
            return await ProbeAsync(session, conn, sql, id, ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.TableAccessDenied)
        {
            BifrostErrorSink.Handled(nameof(DbaSessionActions), "performance_schema is closed to this account; the probe runs without connect attributes.", ex);
            return await ProbeAsync(session, conn, MySqlProbeWithoutAttributes, id, ct);
        }
    }

    private static async Task<Target?> ProbeAsync(DbaSession session, DbConnection conn, string sql, int id, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, sql);
        DbaSession.Param(cmd, "@id", id);
        DbaSession.Param(cmd, "@app", DbaSession.ApplicationName);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return null;
        string? Text(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
        var who = string.Join(", ", new[] { Text(2), Text(3) is { } h ? "from " + h : null, Text(4) }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new Target(Convert.ToInt32(r.GetValue(0), CultureInfo.InvariantCulture) == 1,
            Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture) == 1, who.Length > 0 ? who : "unknown client");
    }

    /// <summary>True when the engine can tell, before trying, that the login may not signal the session.</summary>
    private static async Task<bool> MayNotSignalAsync(DbaSession session, DbConnection conn, int id, CancellationToken ct)
    {
        var sql = session.Engine switch
        {
            BifrostDbProvider.SqlServer =>
                "SELECT CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY CONNECTION') = 1 THEN 0 ELSE 1 END",
            // Postgres 16: the session's own role, a member of pg_signal_backend, or a superuser; a
            // superuser's session only by a superuser.
            BifrostDbProvider.PostgreSql => """
                SELECT CASE
                         WHEN NOT EXISTS (SELECT 1 FROM pg_stat_activity a WHERE a.pid = @id) THEN 0
                         WHEN (SELECT rolsuper FROM pg_roles WHERE rolname = current_user) THEN 0
                         WHEN (SELECT r.rolsuper FROM pg_stat_activity a JOIN pg_roles r ON r.oid = a.usesysid WHERE a.pid = @id) THEN 1
                         WHEN pg_has_role(current_user, 'pg_signal_backend', 'MEMBER') THEN 0
                         WHEN EXISTS (SELECT 1 FROM pg_stat_activity a WHERE a.pid = @id AND pg_has_role(current_user, a.usesysid, 'MEMBER')) THEN 0
                         ELSE 1 END
                """,
            _ => null,
        };
        if (sql is null)
            return false;
        await using var cmd = session.Command(conn, sql);
        DbaSession.Param(cmd, "@id", id);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }
}
