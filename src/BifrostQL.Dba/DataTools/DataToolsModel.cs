using BifrostQL.Core.Model;

namespace BifrostQL.Dba.DataTools;

/// <summary>What the loaded model says about a catalog table or column: served, hidden, labelled, linked.</summary>
public static class DataToolsModel
{
    /// <summary>The model's table for a catalog name, hidden tables included; schema-qualified only.</summary>
    public static IDbTable? FindTable(IDbModel model, string schema, string name)
    {
        if (model.TryGetTableFromDbName(schema, name, out var table))
            return table;
        return model.HiddenTables.FirstOrDefault(t =>
            string.Equals(t.TableSchema, schema, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.DbName, name, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsHidden(IDbModel model, IDbTable table) =>
        model.HiddenTables.Contains(table) || table.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden);

    public static bool IsHidden(ColumnDto column) => column.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden);

    public static ColumnDto? FindColumn(IDbTable table, string name) =>
        table.Columns.FirstOrDefault(c => string.Equals(c.DbName, name, StringComparison.Ordinal))
        ?? table.Columns.FirstOrDefault(c => string.Equals(c.DbName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The column's <c>label</c> metadata, or null.</summary>
    public static string? Label(ColumnDto column) =>
        column.GetMetadataValue(MetadataKeys.Ui.Label) is { Length: > 0 } label ? label : null;

    /// <summary>The parent column a to-one link maps <paramref name="column"/> to (each part of a composite key to its own parent column).</summary>
    public static (IDbTable Parent, ColumnDto ParentColumn)? LinkTarget(IDbTable table, ColumnDto column)
    {
        foreach (var link in table.SingleLinks.Values.OrderBy(l => l.RelationshipKind).ThenBy(l => l.Name, StringComparer.Ordinal))
        {
            if (link.TypePredicate is not null || link.ChildIds.Count != link.ParentIds.Count)
                continue;
            for (var i = 0; i < link.ChildIds.Count; i++)
            {
                if (string.Equals(link.ChildIds[i].DbName, column.DbName, StringComparison.OrdinalIgnoreCase))
                    return (link.ParentTable, link.ParentIds[i]);
            }
        }
        return null;
    }
}
