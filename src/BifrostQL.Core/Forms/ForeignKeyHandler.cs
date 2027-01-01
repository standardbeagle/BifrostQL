using System.Net;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Forms
{
    /// <summary>
    /// Detects foreign key relationships from the database model and generates
    /// HTML select elements for FK columns. Options are populated with data
    /// from the referenced table.
    /// </summary>
    public sealed class ForeignKeyHandler
    {

        // A column of a composite key is not a foreign key by itself: a list of the values of one
        // referenced column would offer pairs that exist on no row.
        private static bool IsKeyedBy(TableLinkDto link, ColumnDto column) =>
            !link.IsComposite
            && string.Equals(link.ChildId.ColumnName, column.ColumnName, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Returns true when the column participates in a single-link relationship
        /// as the child (foreign key) side.
        /// </summary>
        public static bool IsForeignKey(ColumnDto column, IDbTable table)
        {
            foreach (var link in table.SingleLinks.Values)
            {
                if (IsKeyedBy(link, column))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Returns the referenced (parent) table for a foreign key column,
        /// or null if the column is not a foreign key.
        /// </summary>
        public static IDbTable? GetReferencedTable(ColumnDto column, IDbTable table)
        {
            foreach (var link in table.SingleLinks.Values)
            {
                if (IsKeyedBy(link, column))
                    return link.ParentTable;
            }
            return null;
        }

        /// <summary>
        /// Returns the primary key column name of the referenced table for a foreign key column,
        /// or null if the column is not a foreign key.
        /// </summary>
        public static string? GetReferencedKeyColumn(ColumnDto column, IDbTable table)
        {
            foreach (var link in table.SingleLinks.Values)
            {
                if (IsKeyedBy(link, column))
                    return link.ParentId.ColumnName;
            }
            return null;
        }

        /// <summary>
        /// Selects the column a select dropdown shows for each row of the referenced table:
        /// the same record label <c>_dbSchema.labelColumn</c> publishes (a column named
        /// name/title/label, else a text column that identifies a row), and otherwise the
        /// primary key column.
        /// <para>
        /// The choice is made only in <see cref="LookupTableDetector.DetectColumnRoles"/>. This
        /// method kept its own list once ("description", then any text column), so a form named an
        /// order by its status while the grid named it by its key.
        /// </para>
        /// </summary>
        public static string GetDisplayColumn(IDbTable referencedTable)
        {
            var columns = referencedTable.Columns.ToList();
            var label = referencedTable.KeyColumns.Any()
                ? LookupTableDetector.DetectColumnRoles(referencedTable).LabelColumn
                : null;
            if (label != null)
                return label;
            var pk = columns.FirstOrDefault(c => c.IsPrimaryKey);
            return pk?.ColumnName ?? columns.First().ColumnName;
        }

        /// <summary>
        /// Selects the display column using lookup column roles when available.
        /// Falls back to standard heuristic detection if roles have no label column.
        /// </summary>
        public static string GetDisplayColumn(IDbTable referencedTable, LookupColumnRoles? roles)
        {
            if (roles?.LabelColumn != null)
                return roles.LabelColumn;
            return GetDisplayColumn(referencedTable);
        }

        /// <summary>
        /// Generates a complete HTML select element for a foreign key column.
        /// Options are provided as key-value pairs (value, display text).
        /// </summary>
        /// <param name="column">The FK column on the current table.</param>
        /// <param name="options">Available options as (value, displayText) pairs.</param>
        /// <param name="currentValue">The currently selected value, used to mark the selected option.</param>
        /// <param name="uiMode">Optional UI mode override for lookup-aware rendering.</param>
        public static string GenerateSelect(ColumnDto column, IReadOnlyList<(string value, string displayText)> options,
            string? currentValue = null, LookupUiMode? uiMode = null)
        {
            var sb = new StringBuilder();
            var columnId = column.ColumnName.ToLowerInvariant().Replace(' ', '-');

            sb.Append($"<select id=\"{Encode(columnId)}\" name=\"{Encode(column.ColumnName)}\"");

            if (uiMode == LookupUiMode.Autocomplete)
                sb.Append(" data-autocomplete=\"true\"");

            if (!column.IsNullable && !column.IsIdentity)
            {
                if (column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker) == null)
                {
                    sb.Append(" required");
                    sb.Append(" aria-required=\"true\"");
                }
            }

            sb.Append('>');

            // Empty placeholder option
            sb.Append("<option value=\"\">-- Select --</option>");

            foreach (var (value, displayText) in options)
            {
                sb.Append($"<option value=\"{Encode(value)}\"");
                if (currentValue != null && string.Equals(value, currentValue, StringComparison.Ordinal))
                    sb.Append(" selected");
                sb.Append($">{Encode(displayText)}</option>");
            }

            sb.Append("</select>");
            return sb.ToString();
        }

        private static string Encode(string value) => WebUtility.HtmlEncode(value);
    }
}
