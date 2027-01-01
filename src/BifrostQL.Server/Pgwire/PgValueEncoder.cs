using System.Globalization;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// Renders a materialized query value to its PostgreSQL <b>text</b> representation for
    /// a DataRow. The simple query protocol carries every value as text, so the client's
    /// driver parses these strings back into typed values using the column's advertised
    /// type OID (see <see cref="PgTypeMap"/>).
    ///
    /// <para>A <c>null</c> return means SQL NULL, which the DataRow encodes as a value of
    /// length <see cref="PgWireProtocol.NullValueLength"/> (-1) — distinct from an empty
    /// string (length 0).</para>
    /// </summary>
    internal static class PgValueEncoder
    {
        /// <summary>
        /// The text of <paramref name="value"/> in a column advertised as <paramref name="dataType"/>.
        /// A column advertised as <c>bytea</c> (PostgreSQL's own bytea) carries pg's <c>\x</c> hex:
        /// the shared read path hands a binary value over as base64, the form the JSON doors
        /// return, and a pg client decoding that as bytea text would read other bytes. A column
        /// advertised as <c>date</c> carries the day alone, also when the driver reads it as a
        /// <see cref="DateTime"/> at midnight (SqlClient, MySqlConnector).
        /// </summary>
        public static string? ToText(object? value, string dataType)
        {
            if (value is string base64 && PgTypeMap.Map(dataType).Oid == PgTypeMap.OidBytea)
            {
                var buffer = new byte[(base64.Length / 4 + 1) * 3];
                if (Convert.TryFromBase64String(base64, buffer, out var length))
                    return ToText(buffer.AsSpan(0, length).ToArray());
            }
            if (value is DateTime day && PgTypeMap.Map(dataType).Oid == PgTypeMap.OidDate)
                return ToText(DateOnly.FromDateTime(day));
            return ToText(value);
        }

        public static string? ToText(object? value)
        {
            return value switch
            {
                null => null,
                DBNull => null,

                // pg text bool literals are 't'/'f', not "True"/"False".
                bool b => b ? "t" : "f",

                // ISO-8601 without a 'T' separator matches pg's timestamp text output and
                // round-trips through Npgsql/psql. Preserve sub-second precision.
                // A UTC DateTime is how the driver reads a timestamptz column, which is advertised
                // as timestamptz, so it carries the zone pg's own timestamptz text output does.
                DateTime { Kind: DateTimeKind.Utc } utc => utc.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + "+00",
                DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),

                Guid g => g.ToString("d", CultureInfo.InvariantCulture),

                // Byte arrays render as pg hex bytea ("\x...."); rare on this path but
                // deterministic rather than a culture-dependent ToString.
                byte[] bytes => "\\x" + Convert.ToHexString(bytes).ToLowerInvariant(),

                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString(),
            };
        }
    }
}
