using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.QueryModel;

/// <summary>Whether two canonical values (<see cref="KeyValueCanonicalizer"/>) are one value to the column that held them.</summary>
internal static class ColumnEquality
{
    public static async ValueTask<bool> HoldsAsync(
        DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, IDbTable table, ColumnDto column,
        object? left, object? right, CancellationToken cancellationToken)
    {
        if (Equals(left, right))
            return true;
        if (left is not string a || right is not string b)
            return false;
        if (DeclaredTypeFacts.PadsText(dialect, column) && a.TrimEnd(' ') == b.TrimEnd(' '))
            return true;
        if (ValidationRules.IsBinaryType(column.DataType))
            return false;

        // The column lends its type and collation to the first value through a UNION ALL that reads none of its rows:
        // the row may be gone, and only SQL Server's schema read names a column's collation.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"SELECT COUNT(*) FROM (SELECT {dialect.EscapeIdentifier(column.ColumnName)} FROM {dialect.TableReference(table.TableSchema, table.DbName)} WHERE 1=0 " +
            $"UNION ALL SELECT {dialect.CastParameterReference("@left_value", column.ParameterDataType)}) {dialect.EscapeIdentifier("one")} " +
            $"WHERE {DbParameterBinder.KeyComparison(dialect, table, column.ColumnName, b, "right_value")};";
        DbParameterBinder.AddParameters(command, new Dictionary<string, object?> { ["left_value"] = a, ["right_value"] = b });
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }
}
