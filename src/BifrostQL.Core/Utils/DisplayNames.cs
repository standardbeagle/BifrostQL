using System.Text.RegularExpressions;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Utils
{
    /// <summary>
    /// The server's copy of the clients' display labels (<c>@bifrostql/react</c>'s
    /// <c>utils/display-names.ts</c>), for the few sentences the server words for a person: a
    /// refusal names "Orders" and "Customer Id", the labels the editor shows, not
    /// <c>orders</c> and <c>customer_id</c>. Same rules: split on <c>_</c>, <c>-</c>, spaces and
    /// camelCase, Title Case each word, drop a legacy <c>tbl</c> prefix from a table, and a
    /// column's <c>label</c> metadata wins. Pinned against the TypeScript cases by
    /// <c>DisplayNamesTests</c>.
    /// </summary>
    internal static partial class DisplayNames
    {
        /// <summary><c>customer_id</c>, <c>customerId</c> and <c>dbo.customer_id</c> all read "Customer Id".</summary>
        public static string Humanize(string name)
        {
            if (string.IsNullOrEmpty(name))
                return name;
            var bare = StripSchema(name);
            var split = AcronymBoundary().Replace(CamelBoundary().Replace(bare, "$1 $2"), "$1 $2");
            var words = Separators().Split(split).Where(w => w.Length > 0)
                .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant());
            return string.Join(' ', words);
        }

        /// <summary><see cref="Humanize"/> for a table, also dropping a legacy <c>tbl</c> prefix: <c>dbo.tblOrderHdr</c> reads "Order Hdr".</summary>
        public static string Table(IDbTable table)
        {
            var bare = StripSchema(table.DbName);
            var stripped = LegacyTablePrefix().Replace(bare, string.Empty, 1);
            return Humanize(stripped.Length > 0 ? stripped : bare);
        }

        /// <summary>A column's <c>label</c> metadata when it has one, else <see cref="Humanize"/> of its database name.</summary>
        public static string Column(ColumnDto column)
            => column.GetMetadataValue(MetadataKeys.Ui.Label)?.Trim() is { Length: > 0 } label ? label : Humanize(column.ColumnName);

        private static string StripSchema(string name)
        {
            var dot = name.LastIndexOf('.');
            return dot >= 0 ? name[(dot + 1)..] : name;
        }

        [GeneratedRegex(@"([a-z\d])([A-Z])", RegexOptions.CultureInvariant)]
        private static partial Regex CamelBoundary();

        [GeneratedRegex(@"([A-Z]+)([A-Z][a-z])", RegexOptions.CultureInvariant)]
        private static partial Regex AcronymBoundary();

        [GeneratedRegex(@"[_\-\s]+", RegexOptions.CultureInvariant)]
        private static partial Regex Separators();

        [GeneratedRegex(@"^(?:tbl(?=[A-Z_])|Tbl(?=[A-Z_])|TBL_)_?", RegexOptions.CultureInvariant)]
        private static partial Regex LegacyTablePrefix();
    }
}
