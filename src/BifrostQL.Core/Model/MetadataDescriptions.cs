using System;
using System.Collections.Generic;

namespace BifrostQL.Core.Model
{
    /// <summary>
    /// The one parse of the <c>description</c> metadata key (<see cref="MetadataKeys.Ui.Description"/>)
    /// for tables and columns. <see cref="ModelConfigValidator"/> calls it at model load, and the
    /// chat connectors and MCP schema tools read descriptions through it, so the text a model sees
    /// is exactly the text model load accepted.
    /// </summary>
    public static class MetadataDescriptions
    {
        /// <summary>The separator between a column's label and its description in <see cref="ForColumn"/>.</summary>
        public const string LabelSeparator = " — ";

        /// <summary>
        /// The table's trimmed <c>description</c>, or null when it has none. A key that is present
        /// but blank throws <see cref="InvalidOperationException"/>: a blank description says
        /// nothing, and model load refuses it.
        /// </summary>
        public static string? Of(IDbTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            return Read(table.Metadata);
        }

        /// <summary>The column's trimmed <c>description</c>, or null; blank throws, as for a table.</summary>
        public static string? Of(ColumnDto column)
        {
            ArgumentNullException.ThrowIfNull(column);
            return Read(column.Metadata);
        }

        /// <summary>
        /// What a tool schema says about a column: <c>label — description</c> when the column has
        /// both, either one alone, or null when it has neither (the schema then carries no
        /// description and the model reads the column's GraphQL name).
        /// </summary>
        public static string? ForColumn(ColumnDto column)
        {
            var description = Of(column);
            var label = column.GetMetadataValue(MetadataKeys.Ui.Label)?.Trim();
            if (string.IsNullOrEmpty(label))
                return description;
            return description is null ? label : label + LabelSeparator + description;
        }

        private static string? Read(IDictionary<string, object?> metadata)
        {
            if (!metadata.TryGetValue(MetadataKeys.Ui.Description, out var raw))
                return null;
            var text = raw?.ToString();
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException(
                    $"'{MetadataKeys.Ui.Description}' is set but empty; remove the key or describe what it holds.");
            return text.Trim();
        }
    }
}
