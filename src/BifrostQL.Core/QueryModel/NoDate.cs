using BifrostQL.Core.Model;

namespace BifrostQL.Core.QueryModel
{
    /// <summary>
    /// SQL over a column that treats a stored zero date (<see cref="ColumnDto.MayHoldZeroDate"/>)
    /// as the NULL it is read as. For every other column each member gives the plain SQL.
    /// </summary>
    internal static class NoDate
    {
        public static string IsNull(ISqlDialect dialect, ColumnDto? column, string columnRef)
            => Predicate(dialect, column, columnRef) is { } zero ? $"({columnRef} IS NULL OR {zero})" : $"{columnRef} IS NULL";

        public static string IsNotNull(ISqlDialect dialect, ColumnDto? column, string columnRef)
            => Predicate(dialect, column, columnRef) is { } zero ? $"({columnRef} IS NOT NULL AND NOT ({zero}))" : $"{columnRef} IS NOT NULL";

        /// <summary><paramref name="comparison"/> of the column with a value, which a row with no date does not meet.</summary>
        public static string Compared(ISqlDialect dialect, ColumnDto? column, string columnRef, string comparison)
            => Predicate(dialect, column, columnRef) is { } zero ? $"(({comparison}) AND NOT ({zero}))" : comparison;

        /// <summary>The column as an expression that is NULL for no date, for a group key or an aggregate's operand.</summary>
        public static string Value(ISqlDialect dialect, ColumnDto? column, string columnRef)
            => Predicate(dialect, column, columnRef) is { } zero ? $"CASE WHEN {zero} THEN NULL ELSE {columnRef} END" : columnRef;

        private static string? Predicate(ISqlDialect dialect, ColumnDto? column, string columnRef)
            => column is { MayHoldZeroDate: true } ? dialect.ZeroDatePredicate(columnRef, column.DataType) : null;
    }
}
