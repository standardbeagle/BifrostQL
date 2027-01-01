using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Workflows;

/// <summary>
/// Carries the key of an inserted row from the insert pipeline back to the workflow step that wrote it.
/// The <c>insert</c> field's own value cannot: it holds one column, and on a composite key does not say
/// which.
///
/// <para>Travels in the write's user context, like <see cref="WorkflowUpdateCount"/>, and only this type
/// under the key is read. The last report stands: a write that a hook or an observer issues under the
/// same context reports before the insert it observed does.</para>
/// </summary>
internal sealed class WorkflowInsertedKey
{
    internal const string ContextKey = "_bifrost_workflow_inserted_key";

    /// <summary>
    /// The key columns whose value is known, by GraphQL field as a query step names them; empty when no
    /// row was written.
    /// </summary>
    internal IReadOnlyDictionary<string, object?> Fields { get; private set; } = new Dictionary<string, object?>();

    internal static WorkflowInsertedKey? In(IDictionary<string, object?> userContext)
        => userContext.TryGetValue(ContextKey, out var value) ? value as WorkflowInsertedKey : null;

    /// <summary>
    /// The key columns to read back from the insert. PostgreSQL returns one column, and none for a
    /// composite key: there the column the database numbers is the one the step does not know.
    /// </summary>
    internal static IReadOnlyList<string> ReadBack(IDbTable table)
    {
        var keys = table.KeyColumns.ToList();
        var numbered = keys.Count > 1 ? keys.FirstOrDefault(k => k.IsIdentity) : null;
        return (numbered is null ? keys.Select(k => k.ColumnName) : new[] { numbered.ColumnName }).ToList();
    }

    /// <summary>
    /// Reports the key of the row written with <paramref name="data"/> (by database name). A value the
    /// insert sent is the key; one it did not send is <paramref name="identity"/> when that is this
    /// column's. A key column a default or a trigger filled stays unknown and is left out.
    /// </summary>
    internal void Report(
        ISqlDialect dialect, IDbTable table, IReadOnlyDictionary<string, object?> data, object? identity, int affectedRows)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var column in affectedRows > 0 ? table.KeyColumns : Enumerable.Empty<ColumnDto>())
        {
            var value = data.FirstOrDefault(kv => string.Equals(kv.Key, column.ColumnName, StringComparison.OrdinalIgnoreCase)).Value;
            if (value is null && (column.IsIdentity || dialect.InsertReturnsKeyColumn(table.KeyColumns.Select(k => k.ColumnName).ToList())))
                value = identity;
            if (value is not null and not DBNull)
                fields[column.GraphQlName] = value;
        }
        Fields = fields;
    }
}
