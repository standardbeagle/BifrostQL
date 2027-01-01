using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Safety;
using BifrostQL.UI.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using DbState = System.Data.ConnectionState;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>What became of a transaction a script did not commit.</summary>
    internal enum UncommittedTransaction
    {
        /// <summary>No transaction was left open.</summary>
        None,

        /// <summary>One was open when the script ended or failed; it is rolled back.</summary>
        RolledBack,

        /// <summary>
        /// The connection could not be asked, and is closed: the database undoes whatever was not
        /// committed, but whether anything was is not known.
        /// </summary>
        Unknown,
    }

    /// <summary>One statement that ran: its result, or the error the database refused it with.</summary>
    internal sealed record SqlScriptOutcome(RawSqlResult? Result, Exception? Error, TimeSpan Elapsed);

    /// <param name="Outcomes">One per statement that ran; only the last can carry an error.</param>
    internal sealed record SqlScriptResult(IReadOnlyList<SqlScriptOutcome> Outcomes, UncommittedTransaction Transaction);

    /// <summary>
    /// Runs the statements of one Run in the SQL editor as one database session, so a transaction, a
    /// temp table or a SET option made by one statement is there for the next. It stops at the first
    /// error. The session ends with the run: a transaction still open is rolled back, never left
    /// open and never committed.
    ///
    /// <para>The connection is not pooled. Closing a pooled one leaves its session, with its
    /// transaction and locks, alive until something reuses it; closing this one ends the session, so
    /// the database itself undoes what the rollback here could not reach. It also keeps a script's
    /// SET options and temp tables out of the app's own connections.</para>
    /// </summary>
    internal static class SqlScriptRunner
    {
        /// <summary>ER_CANT_CHANGE_TX_CHARACTERISTICS: "can't be changed while a transaction is in progress".</summary>
        private const int MySqlInTransaction = 1568;

        public static async Task<SqlScriptResult> RunAsync(
            ActiveConnection active,
            IReadOnlyList<string> statements,
            IReadOnlyDictionary<string, object?>? parameters,
            int timeoutSeconds,
            int maxRows,
            IDbaWorkloadSink? workload,
            ILogger? logger,
            CancellationToken ct)
        {
            var unpooled = new DbConnectionStringBuilder { ConnectionString = active.ConnectionString, ["Pooling"] = "False" };
            // The editor sends no parameters: without this, MySqlConnector refuses a script's own @variables.
            if (active.Provider == BifrostDbProvider.MySql)
                unpooled["Allow User Variables"] = "True";
            var factory = DbConnFactoryResolver.Create(unpooled.ConnectionString, active.Provider);
            await using var conn = factory.GetConnection();

            var outcomes = new List<SqlScriptOutcome>(statements.Count);
            // True while the statements could not have opened a transaction.
            var onlyReads = true;
            // What the script's own BEGIN and COMMIT say. The database is asked at the end; this covers
            // a transaction it already rolled back by itself (a deadlock, XACT_ABORT).
            var opened = false;
            foreach (var sql in statements)
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    // Inside the try: a database that cannot be reached is the first statement's error.
                    if (conn.State == DbState.Closed && outcomes.Count == 0)
                        await conn.OpenAsync(ct);
                    var cancelAtCap = onlyReads && DbaStatementGuard.CanCancelPartway(sql, active.Provider);
                    onlyReads = cancelAtCap;
                    var result = await RawSqlExecutor.ExecuteOnConnectionAsync(
                        conn, factory.Dialect, sql, parameters, timeoutSeconds, maxRows, cancelAtCap, ct);
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    outcomes.Add(new SqlScriptOutcome(result, null, elapsed));
                    opened = DbaStatementGuard.OpensTransaction(sql, active.Provider) ?? opened;
                    if (workload is { IsRecording: true })
                        workload.Report(new DbaWorkloadEvent("console", sql, elapsed, WorkloadReport.Rows(result)));
                }
                catch (Exception ex)
                {
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    outcomes.Add(new SqlScriptOutcome(null, ex, elapsed));
                    opened |= DbaStatementGuard.OpensTransaction(sql, active.Provider) == true;
                    if (workload is { IsRecording: true })
                        workload.Report(new DbaWorkloadEvent("console", sql, elapsed, null, WorkloadReport.Failed));
                    break;
                }
            }

            var transaction = onlyReads
                ? UncommittedTransaction.None
                : await RollBackOpenTransactionAsync(conn, active.Provider, timeoutSeconds, logger);
            if (transaction == UncommittedTransaction.None && opened && outcomes[^1].Error is not null)
                transaction = UncommittedTransaction.RolledBack;

            // The caller gave up (its timeout, a closed window): nobody reads the outcomes.
            ct.ThrowIfCancellationRequested();
            return new SqlScriptResult(outcomes, transaction);
        }

        /// <summary>Takes no token: a cancelled run is exactly the one that needs its rollback.</summary>
        private static async Task<UncommittedTransaction> RollBackOpenTransactionAsync(
            DbConnection conn, BifrostDbProvider provider, int timeoutSeconds, ILogger? logger)
        {
            if (conn.State != DbState.Open)
                return UncommittedTransaction.Unknown;
            try
            {
                if (!await IsTransactionOpenAsync(conn, provider, timeoutSeconds))
                    return UncommittedTransaction.None;
                await using var rollback = Command(conn, "ROLLBACK", timeoutSeconds);
                await rollback.ExecuteNonQueryAsync(CancellationToken.None);
                return UncommittedTransaction.RolledBack;
            }
            catch (Exception ex)
            {
                // Closing the connection, which the caller does next, ends the session and its transaction.
                logger?.LogWarning("SQL editor: could not roll back at the end of a run ({Type}); closing the connection.", ex.GetType().Name);
                return UncommittedTransaction.Unknown;
            }
        }

        /// <summary>
        /// Asks for the session's real state, which the script's text cannot give: a procedure can
        /// begin a transaction, SET can make every statement begin one, and an error can end one.
        /// </summary>
        private static async Task<bool> IsTransactionOpenAsync(DbConnection conn, BifrostDbProvider provider, int timeoutSeconds)
        {
            switch (provider)
            {
                case BifrostDbProvider.SqlServer:
                {
                    await using var count = Command(conn, "SELECT @@TRANCOUNT", timeoutSeconds);
                    // SET NOEXEC ON answers nothing.
                    return await count.ExecuteScalarAsync(CancellationToken.None) is int open
                        ? open > 0
                        : throw new InvalidOperationException("The session did not report its transaction count.");
                }
                case BifrostDbProvider.PostgreSql:
                    // Npgsql keeps the status the server sends after every statement, and refuses a
                    // second transaction from it. SQL that asks would be an error in one state or another.
                    try
                    {
                        await using var probe = await conn.BeginTransactionAsync(CancellationToken.None);
                        return false;
                    }
                    catch (InvalidOperationException)
                    {
                        return true;
                    }
                case BifrostDbProvider.MySql:
                    // MySQL has no variable for it, but refuses this statement inside a transaction.
                    // Outside one it only names the default for a next transaction that never comes.
                    try
                    {
                        await using var probe = Command(conn, "SET TRANSACTION READ WRITE", timeoutSeconds);
                        await probe.ExecuteNonQueryAsync(CancellationToken.None);
                        return false;
                    }
                    catch (MySqlException ex) when ((int)ex.ErrorCode == MySqlInTransaction)
                    {
                        return true;
                    }
                case BifrostDbProvider.Sqlite:
                    return SQLitePCL.raw.sqlite3_get_autocommit(((SqliteConnection)conn).Handle) == 0;
                default:
                    throw new ArgumentOutOfRangeException(nameof(provider), provider, null);
            }
        }

        private static DbCommand Command(DbConnection conn, string sql, int timeoutSeconds)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = timeoutSeconds;
            return cmd;
        }
    }
}
