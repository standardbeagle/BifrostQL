using System.Data.Common;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Monitor;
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
        if (DbaSessionActions.Owns(plan.Action))
            return await DbaSessionActions.ApplyAsync(session, plan, ct);
        var gated = DbaDdlRenderer.ApplyGate(plan, session.Capabilities);
        if (!gated.CanApply)
            throw new ArgumentException(gated.CannotApplyReason ?? DbaDdlRenderer.NoDdlPermissionReason);

        var timed = session.WithTimeout(TimeoutSeconds);
        var messages = new List<string>();
        var stopwatch = Stopwatch.StartNew();
        await using var conn = await timed.OpenAsync(ct);
        Listen(conn, messages);

        DbTransaction? tx = plan.RunsInTransaction ? await conn.BeginTransactionAsync(ct) : null;
        Exception? stopped = null;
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
        catch (Exception ex) when (plan.IndexBuild is not null && tx is null && ex is DbException or OperationCanceledException)
        {
            // Outside a transaction a stopped index build may leave its index behind (Postgres
            // CONCURRENTLY: INVALID). Checked below, after this connection is let go.
            stopped = ex;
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

        if (stopped is not null)
        {
            var left = await LeftBehindAsync(session, plan.IndexBuild!);
            if (left is null)
                ExceptionDispatchInfo.Throw(stopped);
            lock (messages)
            {
                messages.Add(LeftInvalidMessage(stopped is OperationCanceledException, left!));
                return new DbaDdlApplyResponse(stopwatch.ElapsedMilliseconds, messages.ToArray(), left!.Ref);
            }
        }

        lock (messages)
            return new DbaDdlApplyResponse(stopwatch.ElapsedMilliseconds, messages.ToArray(), null);
    }

    /// <summary>What apply says when a stopped build left its index (named from the catalog).</summary>
    public static string LeftInvalidMessage(bool cancelled, AdvisorIndex index) =>
        $"The build {(cancelled ? "was cancelled" : "stopped with an error")} and left the index {index.Name}{(index.Invalid ? " INVALID" : "")}: "
        + "it is kept up to date on every write and never used. Drop it, then build it again.";

    /// <summary>
    /// The index a stopped build left on its table, read from the catalog on a fresh connection
    /// with its own short deadline (the request's token may be the one that was cancelled); null
    /// when nothing was left or the catalog cannot say.
    /// </summary>
    private static async Task<AdvisorIndex?> LeftBehindAsync(DbaSession session, DbaIndexBuild build)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var probe = session.WithTimeout(30);
            await using var conn = await probe.OpenAsync(deadline.Token);
            var tables = await AdvisorCatalogs.For(session.Engine).TablesAsync(probe, conn, build.Table, deadline.Token);
            return tables.SelectMany(t => t.Indexes).FirstOrDefault(i => string.Equals(i.Name, build.IndexName, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is DbException or OperationCanceledException or InvalidOperationException or BifrostExecutionError)
        {
            BifrostErrorSink.Handled(nameof(DbaDdlExecutor), "could not check whether a stopped index build left its index.", ex);
            return null;
        }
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
