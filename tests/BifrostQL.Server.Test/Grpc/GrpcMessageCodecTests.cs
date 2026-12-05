using BifrostQL.Core.Model;
using BifrostQL.Server.Grpc;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// The contract-driven wire codec (no compiled stubs) round-trips a row correctly: server-side
    /// <c>GrpcMessageCodec.EncodeRow</c> → client-side decode. Covers the type strategy (decimal as
    /// string, bit as bool, datetime as Timestamp) and proto3 presence (a NULL nullable column is
    /// simply absent, so a masked/denied column never surfaces on the wire).
    /// </summary>
    public class GrpcMessageCodecTests
    {
        private static GrpcMessage RowMessage()
        {
            var model = Model(Table("Widgets",
                Col("id", "int", pk: true),
                Col("name", "varchar"),
                Col("total", "decimal"),
                Col("active", "bit"),
                Col("created", "datetime"),
                Col("nickname", "varchar", nullable: true)));
            var artifacts = GrpcSchemaGenerator.Generate(model, GrpcFieldNumberManifest.Empty(), Admin());
            return artifacts.Contract.Messages.Single(m => m.Name == "WidgetsRow");
        }

        [Fact]
        public void Encodes_and_decodes_scalars_with_the_type_strategy()
        {
            var rowMessage = RowMessage();
            var created = new DateTime(2026, 7, 18, 3, 4, 5, DateTimeKind.Utc);
            var row = new Dictionary<string, object?>
            {
                ["id"] = 7,
                ["name"] = "hi",
                ["total"] = 12.5m,
                ["active"] = true,
                ["created"] = created,
                ["nickname"] = null, // NULL nullable column → absent on the wire
            };

            var decoded = GrpcWireTestClient.DecodeRow(rowMessage, GrpcMessageCodec.EncodeRow(rowMessage, row));

            Convert.ToInt32(decoded["id"]).Should().Be(7);
            decoded["name"].Should().Be("hi");
            decoded["total"].Should().Be("12.5");        // decimal carried as canonical string
            decoded["active"].Should().Be(true);         // bit → bool
            ((DateTime)decoded["created"]!).Should().Be(created); // datetime → Timestamp round-trip
            decoded.Should().NotContainKey("nickname");  // proto3 presence: NULL is absent
        }

        /// <summary>
        /// A binary column is a proto <c>bytes</c> field, but the shared read path (ReaderEnum)
        /// hands a binary value over as base64 text, the form the JSON doors return. The codec
        /// cast that text to <c>byte[]</c>, so List and Get on any table with a binary column
        /// failed with Internal (found by the TypeMuseum scenario on SQL Server).
        /// </summary>
        [Fact]
        public void Encodes_a_binary_column_read_as_base64_text_as_its_bytes()
        {
            var model = Model(Table("Blobs",
                Col("id", "int", pk: true),
                Col("pair", "varbinary", nullable: true),
                Col("raw", "varbinary", nullable: true),
                Col("empty", "binary", nullable: true)));
            var rowMessage = GrpcSchemaGenerator.Generate(model, GrpcFieldNumberManifest.Empty(), Admin())
                .Contract.Messages.Single(m => m.Name == "BlobsRow");
            var row = new Dictionary<string, object?>
            {
                ["id"] = 1,
                ["pair"] = "AP8=",                      // what the read path produces for 0x00FF
                ["raw"] = new byte[] { 0xDE, 0xAD },    // a byte[] still passes through
                ["empty"] = "",
            };

            var decoded = GrpcWireTestClient.DecodeRow(rowMessage, GrpcMessageCodec.EncodeRow(rowMessage, row));

            decoded["pair"].Should().BeEquivalentTo(new byte[] { 0x00, 0xFF });
            decoded["raw"].Should().BeEquivalentTo(new byte[] { 0xDE, 0xAD });
            (decoded.TryGetValue("empty", out var empty) ? (byte[]?)empty : Array.Empty<byte>()).Should().BeEmpty();
        }

        /// <summary>
        /// PostgreSQL's temporal columns read as the text the dialect casts them to. A
        /// <c>timestamptz</c> carries its offset ("+05:30"), which places the instant; a
        /// <c>timestamp</c> or <c>date</c> has none and reads as UTC, as a DateTime does.
        /// Convert.ToDateTime shifted an offset value into the host's time zone first.
        /// </summary>
        [Fact]
        public void Encodes_a_date_time_read_as_text_at_the_instant_its_offset_names()
        {
            var model = Model(Table("Times",
                Col("id", "int", pk: true),
                Col("tz", "datetimeoffset", nullable: true),
                Col("utc", "datetimeoffset", nullable: true),
                Col("plain", "datetime2", nullable: true),
                Col("day", "date", nullable: true)));
            var rowMessage = GrpcSchemaGenerator.Generate(model, GrpcFieldNumberManifest.Empty(), Admin())
                .Contract.Messages.Single(m => m.Name == "TimesRow");
            var row = new Dictionary<string, object?>
            {
                ["id"] = 1,
                ["tz"] = "2024-03-31 01:30:00.123456+05:30",
                ["utc"] = "9999-12-31 23:59:59.999999+00",
                ["plain"] = "2024-03-10 02:30:00.000001",
                ["day"] = "2024-02-29",
            };

            var decoded = GrpcWireTestClient.DecodeRow(rowMessage, GrpcMessageCodec.EncodeRow(rowMessage, row));

            decoded["tz"].Should().Be(new DateTime(2024, 3, 30, 20, 0, 0, DateTimeKind.Utc).AddTicks(1234560));
            decoded["utc"].Should().Be(new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9999990));
            decoded["plain"].Should().Be(new DateTime(2024, 3, 10, 2, 30, 0, DateTimeKind.Utc).AddTicks(10));
            decoded["day"].Should().Be(new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc));
        }

        private static IDictionary<string, object?> Admin() =>
            new Dictionary<string, object?> { ["user_id"] = "u", ["roles"] = new[] { "admin" } };

        private static IDbModel Model(params IDbTable[] tables)
        {
            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(tables);
            return model;
        }

        private static IDbTable Table(string name, params ColumnDto[] columns)
        {
            var table = Substitute.For<IDbTable>();
            table.GraphQlName.Returns(name);
            table.DbName.Returns(name);
            table.TableSchema.Returns("dbo");
            table.Columns.Returns(columns);
            table.GetMetadataValue(MetadataKeys.Policy.Actions).Returns((string?)null);
            table.GetMetadataValue(MetadataKeys.Policy.ReadDeny).Returns((string?)null);
            return table;
        }

        private static ColumnDto Col(string name, string dataType, bool pk = false, bool nullable = false) => new()
        {
            ColumnName = name,
            GraphQlName = name,
            DataType = dataType,
            IsPrimaryKey = pk,
            IsNullable = nullable,
        };
    }
}
