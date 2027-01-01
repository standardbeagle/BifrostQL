using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The one way a write whose row count decides something (a conflict, an event, a claim, an
    /// answer) is run. The driver's own count is not that on SQL Server: <c>SET NOCOUNT ON</c>, which
    /// a server can turn on for every connection, makes it -1, and a trigger that writes without
    /// NOCOUNT adds its rows (#206). There the statement's count is read by the statement after it,
    /// in the same command (<see cref="ISqlDialect.StatementRowCountExpression"/>).
    /// </summary>
    internal static class CountedWrite
    {
        /// <summary>
        /// Runs <paramref name="command"/>, one INSERT, UPDATE or DELETE, and returns the rows that
        /// statement changed. One round trip. The command's text is extended where the dialect
        /// reads the count itself, so a command runs once.
        /// </summary>
        public static async Task<int> ExecuteCountedWriteAsync(
            this DbCommand command, ISqlDialect dialect, CancellationToken cancellationToken)
        {
            using var sqlTime = Observers.EngineWriteMeasurement.TimeSql();
            if (dialect.StatementRowCountExpression is not { } rowCount)
                return await command.ExecuteNonQueryAsync(cancellationToken);

            // On its own line, so a statement that ends in a comment does not swallow it.
            command.CommandText = $"{command.CommandText.TrimEnd(';', ' ', '\r', '\n')}\n;SELECT {rowCount} {CountColumn};";
            return ToCount((await ReadLastRowAsync(command, cancellationToken, CountColumn))[0]);
        }

        /// <summary>Names the count, so that its result set is told from one a trigger returns.</summary>
        internal const string CountColumn = "bifrost_row_count";

        /// <summary>
        /// The row of the SELECT that ends the command, told by its <paramref name="columns"/>. A
        /// trigger's result sets come before it. Their values stay unread, since the driver throws on
        /// one that no CLR type holds, but they are passed through: the driver raises an error of the
        /// statement or its triggers only on reaching it.
        /// </summary>
        internal static async Task<object[]> ReadLastRowAsync(DbCommand command, CancellationToken cancellationToken, params string[] columns)
        {
            object[]? last = null;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            do
            {
                if (!Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).SequenceEqual(columns))
                    continue;
                while (await reader.ReadAsync(cancellationToken))
                {
                    last = new object[columns.Length];
                    for (var i = 0; i < last.Length; i++)
                        last[i] = reader.GetValue(i);
                }
            } while (await reader.NextResultAsync(cancellationToken));

            return last ?? throw new InvalidOperationException("The database did not report how many rows the write changed.");
        }

        internal static int ToCount(object value) => Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }
}
