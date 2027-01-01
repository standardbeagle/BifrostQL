using System.Data.Common;
using BifrostQL.Core.Model;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// A single column in a <see cref="RawSqlResult"/>.
    /// <paramref name="Type"/> is the provider's data-type name as reported by
    /// <see cref="DbDataReader.GetDataTypeName"/> (e.g. "int", "TEXT", "varchar").
    /// </summary>
    public sealed record RawSqlColumn(string Name, string Type);

    /// <summary>
    /// Columnar result of a raw SQL execution. Rows are positional arrays aligned
    /// to <see cref="Columns"/> rather than name-keyed dictionaries so that column
    /// order is preserved and duplicate / empty column names don't collide — both
    /// of which matter for grid rendering. For non-result statements
    /// (INSERT/UPDATE/DELETE/DDL) <see cref="Columns"/> and <see cref="Rows"/> are
    /// empty and <see cref="RowsAffected"/> carries the count.
    /// </summary>
    public sealed record RawSqlResult(
        IReadOnlyList<RawSqlColumn> Columns,
        IReadOnlyList<object?[]> Rows,
        int RowsAffected,
        bool Truncated);

    /// <summary>
    /// Executes raw SQL against an <see cref="IDbConnFactory"/> and returns a
    /// columnar <see cref="RawSqlResult"/>. Shared by the GraphQL
    /// <see cref="RawSqlQueryResolver"/> (which adapts the columnar shape back to
    /// name-keyed rows) and the Photino in-process SQL bridge (which forwards the
    /// columnar shape straight to the grid).
    ///
    /// <see cref="ExecuteAsync"/> runs the text unrestricted: the desktop bridge and
    /// the saved-object store intentionally issue DML/DDL. Client-authored SQL goes
    /// through <see cref="ExecuteReadOnlyAsync"/>.
    /// </summary>
    public static class RawSqlExecutor
    {
        public static async Task<RawSqlResult> ExecuteAsync(
            IDbConnFactory connFactory,
            string sql,
            IReadOnlyDictionary<string, object?>? parameters,
            int timeoutSeconds,
            int maxRows,
            CancellationToken ct = default,
            ILogger? logger = null)
        {
            await using var conn = connFactory.GetConnection();
            await conn.OpenAsync(ct);
            return await RunAsync(conn, null, connFactory.Dialect, sql, parameters, timeoutSeconds, maxRows, ct, logger);
        }

        /// <summary>
        /// <see cref="ExecuteAsync"/> on <paramref name="connection"/>, which is open and stays open,
        /// so several statements share one session (a transaction, a temp table, a SET option).
        /// </summary>
        /// <param name="connection">The open connection to run on.</param>
        /// <param name="dialect">The dialect of the connection's engine.</param>
        /// <param name="sql">The statement, run as written.</param>
        /// <param name="parameters">Named parameters bound as <c>@name</c>, or null.</param>
        /// <param name="timeoutSeconds">The command timeout.</param>
        /// <param name="maxRows">The most rows returned.</param>
        /// <param name="cancelAtCap">
        /// Whether the statement is cancelled once it returned <paramref name="maxRows"/> rows and has
        /// more. False reads the rest and drops it: a cancel also undoes what the statement wrote, and
        /// it aborts an open PostgreSQL transaction (whose COMMIT then rolls back without an error) or a
        /// SQL Server one under <c>XACT_ABORT</c>.
        /// </param>
        /// <param name="ct">Cancels the statement.</param>
        public static Task<RawSqlResult> ExecuteOnConnectionAsync(
            DbConnection connection,
            QueryModel.ISqlDialect dialect,
            string sql,
            IReadOnlyDictionary<string, object?>? parameters,
            int timeoutSeconds,
            int maxRows,
            bool cancelAtCap,
            CancellationToken ct)
            => RunAsync(connection, null, dialect, sql, parameters, timeoutSeconds, maxRows, ct, logger: null, cancelAtCap);

        /// <summary>
        /// Runs client-authored SQL: the dialect's <see cref="QueryModel.ISqlDialect.ValidateReadOnlySql"/>
        /// must accept it, and it executes inside <see cref="QueryModel.ISqlDialect.BeginReadOnlyScopeAsync"/>,
        /// whose transaction is read-only where the engine has one and is always rolled back.
        /// The lexical check is the cheap first gate; the database's refusal is the one that
        /// holds against a write the lexer cannot see (a SELECT calling a function that writes).
        /// </summary>
        public static async Task<RawSqlResult> ExecuteReadOnlyAsync(
            IDbConnFactory connFactory,
            string sql,
            IReadOnlyDictionary<string, object?>? parameters,
            int timeoutSeconds,
            int maxRows,
            CancellationToken ct,
            ILogger? logger = null)
        {
            var validation = connFactory.Dialect.ValidateReadOnlySql(sql);
            if (!validation.IsValid)
                throw new BifrostExecutionError($"SQL validation failed: {validation.ErrorMessage}");

            await using var conn = connFactory.GetConnection();
            await conn.OpenAsync(ct);
            await using var scope = await connFactory.Dialect.BeginReadOnlyScopeAsync(conn, ct);
            return await RunAsync(conn, scope.Transaction, connFactory.Dialect, sql, parameters, timeoutSeconds, maxRows, ct, logger);
        }

        /// <summary>
        /// Runs one INSERT, UPDATE or DELETE of the host's own and returns the rows it changed, by the
        /// statement's own count (<see cref="CountedWrite"/>). <see cref="ExecuteAsync"/> runs SQL a
        /// person wrote, which cannot be extended, and reports the driver's count.
        /// </summary>
        internal static async Task<int> ExecuteCountedWriteAsync(
            IDbConnFactory connFactory,
            string sql,
            IReadOnlyDictionary<string, object?>? parameters,
            int timeoutSeconds,
            CancellationToken ct)
        {
            await using var conn = connFactory.GetConnection();
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = timeoutSeconds;
            AddParameters(cmd, parameters);
            return await cmd.ExecuteCountedWriteAsync(connFactory.Dialect, ct);
        }

        private static void AddParameters(DbCommand cmd, IReadOnlyDictionary<string, object?>? parameters)
        {
            if (parameters is null)
                return;
            foreach (var (name, value) in parameters)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name.StartsWith("@") ? name : $"@{name}";
                p.Value = DbParameterBinder.ToStandaloneValue(p, value) ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }
        }

        private static async Task<RawSqlResult> RunAsync(
            DbConnection conn,
            DbTransaction? transaction,
            QueryModel.ISqlDialect dialect,
            string sql,
            IReadOnlyDictionary<string, object?>? parameters,
            int timeoutSeconds,
            int maxRows,
            CancellationToken ct,
            ILogger? logger,
            bool cancelAtCap = true)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            cmd.CommandTimeout = timeoutSeconds;

            AddParameters(cmd, parameters);

            // Where the provider's RecordsAffected is stale after DDL (SQLite), the count is the
            // change in the connection's own changed-row total across the run.
            var changedRowCountSql = dialect.ChangedRowCountSql;
            var changedBefore = changedRowCountSql is null ? 0L : await ChangedRowCountAsync(conn, transaction, changedRowCountSql, ct);

            await using var reader = await cmd.ExecuteReaderAsync(ct);

            // Non-result statement (INSERT/UPDATE/DELETE/DDL): no columns to read,
            // just report the affected-row count.
            if (reader.FieldCount == 0)
            {
                var affected = reader.RecordsAffected;
                if (changedRowCountSql is not null)
                {
                    await reader.DisposeAsync();
                    affected = (int)(await ChangedRowCountAsync(conn, transaction, changedRowCountSql, ct) - changedBefore);
                }
                return new RawSqlResult(Array.Empty<RawSqlColumn>(), Array.Empty<object?[]>(), affected, false);
            }

            var columns = new RawSqlColumn[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var columnName = reader.GetName(i);
                columns[i] = new RawSqlColumn(columnName, SafeDataTypeName(reader, i, columnName, logger));
            }

            var rows = new List<object?[]>();
            var truncated = false;
            while (await reader.ReadAsync(ct))
            {
                if (rows.Count >= maxRows)
                {
                    // Disposing a reader with rows left drains them (SqlClient reads every
                    // remaining TDS packet), so without Cancel the cap bounds memory only,
                    // not server time or network traffic.
                    truncated = true;
                    if (cancelAtCap)
                        cmd.Cancel();
                    else
                        while (await reader.ReadAsync(ct)) { }
                    break;
                }

                var row = new object?[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[i] = DbCell.ReadOrNull(reader, i);
                }
                rows.Add(row);
            }

            return new RawSqlResult(columns, rows, reader.RecordsAffected, truncated);
        }

        private static async Task<long> ChangedRowCountAsync(DbConnection conn, DbTransaction? transaction, string sql, CancellationToken ct)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        }

        // Some providers throw from GetDataTypeName for computed/expression columns.
        // The type label is advisory grid metadata, so degrade to "" rather than failing the query.
        private static string SafeDataTypeName(DbDataReader reader, int ordinal, string? columnName = null, ILogger? logger = null)
        {
            try { return reader.GetDataTypeName(ordinal); }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "GetDataTypeName failed for column {ColumnIndex} ({ColumnName}); type will be reported as empty string", ordinal, columnName ?? $"<ordinal {ordinal}>");
                return string.Empty;
            }
        }
    }
}
