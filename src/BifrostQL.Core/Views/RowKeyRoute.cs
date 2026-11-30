using System.Globalization;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Views
{
    /// <summary>
    /// The one encoding of a row's address in the URLs the server-side HTML builders
    /// (<see cref="ListViewBuilder"/>, <see cref="DetailViewBuilder"/>,
    /// <see cref="Forms.BifrostFormBuilder"/>) emit: one path segment per primary-key column,
    /// in the table's declared key order, each percent-encoded so a <c>/</c>, <c>?</c> or
    /// <c>#</c> inside a value cannot change the route. A composite key is never addressed by
    /// its first column alone.
    /// </summary>
    internal static class RowKeyRoute
    {
        /// <summary>A literal path segment (a table name or key value), percent-encoded.</summary>
        public static string Segment(string value) => Uri.EscapeDataString(value);

        /// <summary>
        /// The key path (<c>k1</c> or <c>k1/k2/…</c>) of the row whose column values
        /// <paramref name="valueOf"/> returns, or null when the table has no key or any key
        /// value is missing (a partial key must not address some other row).
        /// </summary>
        public static string? KeyPath(IDbTable table, Func<string, object?> valueOf)
        {
            var keys = table.KeyColumns.ToList();
            if (keys.Count == 0)
                return null;

            var segments = new string[keys.Count];
            for (var i = 0; i < keys.Count; i++)
            {
                var value = valueOf(keys[i].ColumnName);
                if (value is null or DBNull)
                    return null;
                var text = Convert.ToString(value, CultureInfo.InvariantCulture);
                if (string.IsNullOrEmpty(text))
                    return null;
                segments[i] = Segment(text);
            }
            return string.Join('/', segments);
        }

        /// <summary><see cref="KeyPath(IDbTable, Func{string, object?})"/> over a record dictionary.</summary>
        public static string? KeyPath<T>(IDbTable table, IReadOnlyDictionary<string, T> record)
            => KeyPath(table, column => record.TryGetValue(column, out var value) ? value : null);
    }
}
