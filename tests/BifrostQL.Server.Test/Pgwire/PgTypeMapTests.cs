using BifrostQL.Server.Pgwire;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Pgwire
{
    /// <summary>
    /// A Postgres backing database reports <c>information_schema.data_type</c>, whose spellings
    /// are the long forms. Each one must advertise its own pg type in RowDescription rather than
    /// falling through to <c>text</c>.
    /// </summary>
    public sealed class PgTypeMapTests
    {
        [Theory]
        [InlineData("character varying", PgTypeMap.OidVarchar)]
        [InlineData("character varying(50)", PgTypeMap.OidVarchar)]
        [InlineData("character", PgTypeMap.OidVarchar)]
        [InlineData("bpchar", PgTypeMap.OidVarchar)]
        [InlineData("timestamp without time zone", PgTypeMap.OidTimestamp)]
        [InlineData("timestamp with time zone", PgTypeMap.OidTimestamptz)]
        [InlineData("timestamptz", PgTypeMap.OidTimestamptz)]
        [InlineData("datetimeoffset", PgTypeMap.OidTimestamptz)]
        [InlineData("time without time zone", PgTypeMap.OidTime)]
        [InlineData("time", PgTypeMap.OidTime)]
        [InlineData("json", PgTypeMap.OidJson)]
        [InlineData("jsonb", PgTypeMap.OidJsonb)]
        [InlineData("bytea", PgTypeMap.OidBytea)]
        public void A_postgres_type_spelling_maps_to_its_own_pg_type(string dataType, int expectedOid)
        {
            PgTypeMap.Map(dataType).Oid.Should().Be(expectedOid);
        }

        [Fact]
        public void The_row_description_advertises_the_mapped_oid()
        {
            // The production consumer of the map: one column per long-form spelling.
            var body = PgBackend.RowDescription(new[]
            {
                new PgResultColumn("created", "timestamp with time zone"),
                new PgResultColumn("doc", "jsonb"),
            });

            ReadOids(body).Should().Equal(PgTypeMap.OidTimestamptz, PgTypeMap.OidJsonb);
        }

        [Fact]
        public void An_unknown_type_still_falls_back_to_text()
        {
            // Control: the fallback the long forms used to hit is still the fallback.
            PgTypeMap.Map("geography").Oid.Should().Be(PgTypeMap.OidText);
        }

        [Fact]
        public void A_utc_value_carries_the_zone_its_timestamptz_column_advertises()
        {
            var utc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            PgValueEncoder.ToText(utc).Should().Be("2026-01-02 03:04:05+00");

            // Control: a timestamp-without-zone value (the driver reads it Unspecified) has none.
            var local = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
            PgValueEncoder.ToText(local).Should().Be("2026-01-02 03:04:05");
        }

        [Fact]
        public void A_date_column_carries_a_date_when_the_driver_reads_it_as_a_DateTime()
        {
            // SqlClient and MySqlConnector read a DATE as a DateTime at midnight. The column is
            // advertised as pg's date, and a client that parses it strictly refuses a time part.
            var day = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified);
            PgValueEncoder.ToText(day, "date").Should().Be("2026-12-01");
            PgValueEncoder.ToText(DateTime.SpecifyKind(day, DateTimeKind.Utc), "date").Should().Be("2026-12-01");

            // Control: a timestamp column keeps its time, midnight included.
            PgValueEncoder.ToText(day, "datetime2").Should().Be("2026-12-01 00:00:00");
        }

        [Fact]
        public void A_bytea_column_carries_pg_hex_for_the_base64_the_read_path_hands_over()
        {
            // The read path hands a binary value over as base64 (the JSON doors' form); a column
            // advertised as bytea must still carry pg's \x text, which its client decodes.
            PgValueEncoder.ToText("AP8Q", "bytea").Should().Be("\\x00ff10");
            PgValueEncoder.ToText("", "bytea").Should().Be("\\x");

            // Control: a binary column advertised as text (SQL Server varbinary) keeps the base64.
            PgValueEncoder.ToText("AP8Q", "varbinary").Should().Be("AP8Q");
        }

        private static int[] ReadOids(byte[] body)
        {
            var count = (body[0] << 8) | body[1];
            var oids = new int[count];
            var pos = 2;
            for (var i = 0; i < count; i++)
            {
                while (body[pos] != 0) pos++;
                pos++;                    // name terminator
                pos += 4 + 2;             // table oid, attribute number
                oids[i] = (body[pos] << 24) | (body[pos + 1] << 16) | (body[pos + 2] << 8) | body[pos + 3];
                pos += 4 + 2 + 4 + 2;     // type oid, length, typmod, format
            }
            return oids;
        }
    }
}
