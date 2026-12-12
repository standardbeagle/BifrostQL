using System.Globalization;
using System.Numerics;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>
    /// Puts a raw SQL result's cells into the form the bridge sends to the grid: every value the
    /// webview's <c>JSON.parse</c> would change is sent as its exact text. The SQL console
    /// (<c>exec-sql</c>) and the query builder's Run (<c>build-and-exec</c>) both send their rows
    /// through here.
    /// <para>A JSON number is a double in the browser, so an integer past 2^53 lost its last
    /// digits (<c>9007199254740993</c> showed and exported as <c>…992</c>) and a decimal lost its
    /// cents (<c>1234567890123456.78</c> as <c>…456.8</c>). An integer the double holds exactly
    /// stays a number. A decimal is always text, as the GraphQL <c>Decimal</c> scalar writes it,
    /// so a column's cells share one JSON type and keep the database's scale. A NaN or infinity is
    /// written by the bridge's serializer options (<see cref="BifrostQL.Core.Utils.WireJson"/>).</para>
    /// </summary>
    public static class SqlResultCells
    {
        /// <summary>The largest integer a double holds exactly with all its neighbours: 2^53 − 1.</summary>
        public const long MaxSafeInteger = (1L << 53) - 1;

        /// <summary>The rows with each cell in its wire form (<see cref="ToWire(object?)"/>).</summary>
        public static object?[][] ToWire(IReadOnlyList<object?[]> rows)
        {
            var wire = new object?[rows.Count][];
            for (var r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                var cells = new object?[row.Length];
                for (var c = 0; c < row.Length; c++)
                    cells[c] = ToWire(row[c]);
                wire[r] = cells;
            }
            return wire;
        }

        /// <summary>
        /// One cell: an integer beyond ±(2^53 − 1), any <see cref="decimal"/> and any
        /// <see cref="BigInteger"/> becomes its invariant decimal text; everything else is unchanged.
        /// </summary>
        public static object? ToWire(object? value) => value switch
        {
            long l when l is > MaxSafeInteger or < -MaxSafeInteger => l.ToString(CultureInfo.InvariantCulture),
            ulong u when u > MaxSafeInteger => u.ToString(CultureInfo.InvariantCulture),
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            BigInteger big => big.ToString(CultureInfo.InvariantCulture),
            _ => value,
        };
    }
}
