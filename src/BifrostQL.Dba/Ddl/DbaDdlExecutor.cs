using System.Data.Common;
using System.Diagnostics;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// Runs a stored <see cref="DbaDdlPlan"/> (spec 2f step 3): exactly its statements, in order, in
/// one transaction when <see cref="DbaDdlPlan.RunsInTransaction"/>, else each on its own
/// (CONCURRENTLY, VACUUM and OPTIMIZE refuse a transaction block). The connection-level gate is
/// re-checked here, so a token rendered before the login lost its rights still fails closed.
/// Server messages (PRINT, NOTICE, warnings) come back to the caller and are never logged.
/// </summary>
public static class DbaDdlExecutor
{
    /// <summary>Apply's command timeout (spec 3.4: 3600 s, cancellable).</summary>
    public const int TimeoutSeconds = 3600;

    public static async Task<DbaDdlApplyResponse> ExecuteAsync(DbaSession session, DbaDdlPlan plan, CancellationToken ct)
    {
        var gated = DbaDdlRenderer.ApplyGate(plan, session.Capabilities);
        if (!gated.CanApply)
            throw new ArgumentException(gated.CannotApplyReason ?? DbaDdlRenderer.NoDdlPermissionReason);

        var timed = session.WithTimeout(TimeoutSeconds);
        var messages = new List<string>();
        var stopwatch = Stopwatch.StartNew();
        await using var conn = await timed.OpenAsync(ct);
        Listen(conn, messages);

        DbTransaction? tx = plan.RunsInTransaction ? await conn.BeginTransactionAsync(ct) : null;
        try
        {
            foreach (var statement in plan.Statements)
            {
                await using var cmd = timed.Command(conn, statement, tx);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (tx is not null)
                await tx.CommitAsync(ct);
        }
        catch
        {
            if (tx is not null)
            {
                // Rolled back on its own token: the request's may be the one that was cancelled.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await tx.RollbackAsync(cleanup.Token); }
                catch (Exception rollback) when (rollback is DbException or InvalidOperationException or OperationCanceledException)
                {
                    // The connection is gone with the transaction; the original failure is the one to report.
                }
            }
            throw;
        }
        finally
        {
            if (tx is not null)
                await tx.DisposeAsync();
        }

        lock (messages)
            return new DbaDdlApplyResponse(stopwatch.ElapsedMilliseconds, messages.ToArray(), null);
    }

    private static void Listen(DbConnection conn, List<string> messages)
    {
        void Add(string message)
        {
            lock (messages)
            {
                if (messages.Count < 200)
                    messages.Add(message);
            }
        }

        switch (conn)
        {
            case SqlConnection sql:
                sql.InfoMessage += (_, e) => Add(e.Message);
                break;
            case NpgsqlConnection pg:
                pg.Notice += (_, e) => Add(e.Notice.MessageText);
                break;
            case MySqlConnection my:
                my.InfoMessage += (_, e) =>
                {
                    foreach (var error in e.Errors)
                        Add(error.Message);
                };
                break;
        }
    }
}
