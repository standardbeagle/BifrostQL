using System.Text.RegularExpressions;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Utils
{
    /// <summary>
    /// The server's copy of the clients' display labels (<c>@bifrostql/react</c>'s
    /// <c>utils/display-names.ts</c>), for the few sentences the server words for a person: a
    /// refusal names "Orders" and "Customer ID", the labels the editor shows, not
    /// <c>orders</c> and <c>customer_id</c>. Same rules: split on <c>_</c>, <c>-</c>, spaces,
    /// camelCase and letter-to-digit boundaries, spell known initialisms in capitals (ID, GUID,
    /// URL, ...), keep a run of capitals a mixed-case name spells, Title Case the other words,
    /// drop a legacy <c>tbl</c>/<c>vw</c>/<c>v</c> prefix from a table, and a column's
    /// <c>label</c> metadata wins. Pinned against the TypeScript cases by
    /// <c>ForeignKeyRefusalWordingTests.Humanize_MatchesTheClients</c>.
    /// </summary>
    internal static partial class DisplayNames
    {
        /// <summary>Initialisms read in capitals in any case (<c>customer_id</c> reads "Customer ID").</summary>
        private static readonly Dictionary<string, string> Acronyms = new[]
        {
            "ID", "GUID", "UUID", "URL", "URI", "IP", "IPv4", "IPv6", "API", "HTML", "XML", "JSON",
            "SQL", "HTTP", "HTTPS", "PDF", "CSV", "UTC", "ISBN", "SKU", "SSN", "VAT", "ISO", "UI",
            "PK", "FK", "SSL", "TLS", "DNS", "GPS", "MIME", "QR", "UPC", "EAN", "IBAN",
        }.ToDictionary(a => a.ToLowerInvariant(), a => a, StringComparer.Ordinal);

        /// <summary><c>customer_id</c>, <c>customerId</c> and <c>dbo.customer_id</c> all read "Customer ID"; <c>Wide001</c> reads "Wide 001".</summary>
        public static string Humanize(string name)
        {
            if (string.IsNullOrEmpty(name))
                return name;
            var bare = StripSchema(name);
            var keepCapitals = bare.Any(char.IsAsciiLetterLower);
            var split = LetterDigitBoundary().Replace(
                AcronymBoundary().Replace(CamelBoundary().Replace(IpVersion().Replace(bare, "_Ipv$1_"), "$1 $2"), "$1 $2"),
                "$1 $2");
            var words = new List<string>();
            foreach (var word in Separators().Split(split).Where(w => w.Length > 0))
            {
                // IPv4 / IPv6 stay one word: the digit split alone reads them "Ipv 4".
                if (words.Count > 0 && words[^1] == "Ipv" && word is "4" or "6")
                    words[^1] += word;
                else
                    words.Add(word);
            }
            return string.Join(' ', words.Select(w => DisplayWord(w, keepCapitals)));
        }

        private static string DisplayWord(string word, bool keepCapitals)
        {
            var lower = word.ToLowerInvariant();
            if (Acronyms.TryGetValue(lower, out var acronym))
                return acronym;
            if (lower.Length > 2 && lower.EndsWith('s') && Acronyms.TryGetValue(lower[..^1], out var singular))
                return singular + "s";
            // A run of capitals a mixed-case name spells (HTTPStatus) is the author's initialism.
            if (keepCapitals && word.Length > 1 && word.All(char.IsAsciiLetterUpper))
                return word;
            return char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();
        }

        /// <summary>A table's <c>title</c> metadata when it has one, else <see cref="Humanize"/> of its name, also dropping a legacy <c>tbl</c>/<c>vw</c>/<c>v</c> prefix: <c>dbo.tblOrderHdr</c> reads "Order Hdr", <c>vOpenOrders</c> "Open Orders".</summary>
        public static string Table(IDbTable table)
        {
            if (table.GetMetadataValue(MetadataKeys.DataType.Title)?.Trim() is { Length: > 0 } title)
                return title;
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

        [GeneratedRegex(@"([A-Za-z])(\d)", RegexOptions.CultureInvariant)]
        private static partial Regex LetterDigitBoundary();

        [GeneratedRegex(@"ipv([46])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex IpVersion();

        [GeneratedRegex(@"[_\-\s]+", RegexOptions.CultureInvariant)]
        private static partial Regex Separators();

        [GeneratedRegex(@"^(?:tbl(?=[A-Z_])|Tbl(?=[A-Z_])|TBL_|vw(?=[A-Z_])|VW_|v(?=[A-Z][a-z])|v(?=_))_?", RegexOptions.CultureInvariant)]
        private static partial Regex LegacyTablePrefix();
    }
}
