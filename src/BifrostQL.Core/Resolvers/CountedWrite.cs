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
            if (dialect.StatementRowCountExpression is not { } rowCount)
                return await command.ExecuteNonQueryAsync(cancellationToken);

            // On its own line, so a statement that ends in a comment does not swallow it.
            command.CommandText = $"{command.CommandText.TrimEnd(';', ' ', '\r', '\n')}\n;SELECT {rowCount};";
            var last = await ReadLastRowAsync(command, columns: 1, cancellationToken);
            return ToCount(last[0]);
        }

        /// <summary>
        /// The first <paramref name="columns"/> values of the last row the command returns: that of
        /// the SELECT that ends it, since a trigger's result sets come before it. Everything is read,
        /// because the driver raises an error of the statement or its triggers only on reaching it.
        /// </summary>
        internal static async Task<object[]> ReadLastRowAsync(DbCommand command, int columns, CancellationToken cancellationToken)
        {
            object[]? last = null;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            do
            {
                last = null;
                while (await reader.ReadAsync(cancellationToken))
                {
                    // A trigger's result set can be narrower; it is never the last one.
                    last = new object[Math.Min(columns, reader.FieldCount)];
                    for (var i = 0; i < last.Length; i++)
                        last[i] = reader.GetValue(i);
                }
            } while (await reader.NextResultAsync(cancellationToken));

            return last is not null && last.Length == columns
                ? last
                : throw new InvalidOperationException("The database did not report how many rows the write changed.");
        }

        internal static int ToCount(object value) => Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }
}
