using System.Data;
using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// Opens the connection a write runs on, proved alive by one round trip before any of the write's
/// work starts. A pool may hand out an idle connection whose session the server ended meanwhile (a
/// restart, a failover, a kill), and the first statement then fails for a fault that has already
/// passed. That first statement is made once more, on a new connection.
/// <para>Only the first round trip is ever repeated, never the work: a write's transformers, hooks,
/// file content and operation code may act outside the database or keep state, so running them twice
/// is not safe even when nothing committed. A connection that breaks after the first round trip
/// ends the write with its error.</para>
/// </summary>
internal static class WriteConnection
{
    /// <summary>
    /// Opens a connection and begins a transaction the server has answered for. The caller
    /// disposes both.
    /// </summary>
    public static Task<(DbConnection Connection, DbTransaction Started)> BeginAsync(
        IDbConnFactory factory, CancellationToken cancellationToken)
        => OpenAsync(factory, async conn =>
        {
            var transaction = await conn.BeginTransactionAsync(cancellationToken);
            await ProbeAsync(factory, conn, transaction, cancellationToken);
            return transaction;
        }, cancellationToken);

    /// <summary>
    /// Opens a connection for work that begins its own transaction later (a set-based batch stages
    /// its rows first). Where the dialect has no probe, an empty transaction is the round trip:
    /// the driver waits for the server's answer to its begin.
    /// </summary>
    public static async Task<DbConnection> OpenAsync(IDbConnFactory factory, CancellationToken cancellationToken)
        => (await OpenAsync(factory, async conn =>
        {
            if (factory.Dialect.TransactionStartProbe is { Length: > 0 })
            {
                await ProbeAsync(factory, conn, null, cancellationToken);
            }
            else
            {
                await using var empty = await conn.BeginTransactionAsync(cancellationToken);
                await empty.RollbackAsync(cancellationToken);
            }
            return true;
        }, cancellationToken)).Connection;

    private static async Task ProbeAsync(
        IDbConnFactory factory, DbConnection conn, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        if (factory.Dialect.TransactionStartProbe is not { Length: > 0 } probe)
            return;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = probe;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Opens a connection and runs <paramref name="firstRoundTrip"/> on it, once more on a new
    /// connection when the first proves dead. <paramref name="firstRoundTrip"/> must be safe to
    /// repeat: a transaction's begin, or a read. The caller disposes the connection.
    /// </summary>
    public static async Task<(DbConnection Connection, T Started)> OpenAsync<T>(
        IDbConnFactory factory, Func<DbConnection, Task<T>> firstRoundTrip, CancellationToken cancellationToken)
    {
        for (var retried = false; ; retried = true)
        {
            var conn = factory.GetConnection();
            var opened = false;
            try
            {
                await conn.OpenAsync(cancellationToken);
                opened = true;
                return (conn, await firstRoundTrip(conn));
            }
            catch (Exception ex)
            {
                // A failed open is the server refusing now, not a leftover of a past fault.
                var retry = opened && !retried && !cancellationToken.IsCancellationRequested && IsDead(conn, ex);
                // What ended this connection ended the pool's other idle ones too, and the second
                // attempt must not draw one of them.
                if (retry)
                    factory.ClearPool(conn);
                // Ends a transaction begun on it as well.
                await conn.DisposeAsync();
                if (!retry)
                    throw;
                BifrostErrorSink.Handled(nameof(WriteConnection),
                    "A pooled connection proved dead before the write started; starting it on a new connection", ex);
            }
        }
    }

    // Three signs, because only PostgreSQL's driver reports a SQLSTATE for it: that code, SQL Server's
    // severity, or the driver having closed the connection. A timeout is none of them: the server is
    // slow, not gone.
    private static bool IsDead(DbConnection conn, Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
                return false;
        }
        if (BifrostExecutionError.IsStatementTimeout(ex))
            return false;
        return UserContextFunction.IsConnectionBroken(ex) || EndsSqlServerSession(ex) || conn.State != ConnectionState.Open;
    }

    /// <summary>The severity from which SQL Server ends the session with the error.</summary>
    private const byte SqlServerFatalSeverity = 20;

    // SqlClient may throw the error a moment before it marks the connection closed, so the state
    // alone misses some. Core does not reference the driver, hence the type by name.
    private static bool EndsSqlServerSession(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            var type = current.GetType();
            if (type.FullName == "Microsoft.Data.SqlClient.SqlException"
                && type.GetProperty("Class")?.GetValue(current) is byte severity and >= SqlServerFatalSeverity)
                return true;
        }
        return false;
    }
}
