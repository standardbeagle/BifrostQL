using BifrostQL.Server.Grpc;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// Criterion 2: the type mapping covers scalar numerics, bool, bytes, string,
    /// Timestamp, and the ADR decimal strategy (decimal -> string, never a lossy double).
    /// </summary>
    public class GrpcProtoTypeMapperTests
    {
        [Theory]
        [InlineData("int", GrpcScalarKind.Int32)]
        [InlineData("smallint", GrpcScalarKind.Int32)]
        [InlineData("tinyint", GrpcScalarKind.Int32)]
        [InlineData("bigint", GrpcScalarKind.Int64)]
        [InlineData("float", GrpcScalarKind.Double)]
        [InlineData("real", GrpcScalarKind.Float)]
        [InlineData("bit", GrpcScalarKind.Bool)]
        [InlineData("varchar", GrpcScalarKind.String)]
        [InlineData("nvarchar", GrpcScalarKind.String)]
        [InlineData("uniqueidentifier", GrpcScalarKind.String)]
        [InlineData("varbinary", GrpcScalarKind.Bytes)]
        [InlineData("binary", GrpcScalarKind.Bytes)]
        [InlineData("image", GrpcScalarKind.Bytes)]
        [InlineData("rowversion", GrpcScalarKind.Bytes)]
        [InlineData("datetime", GrpcScalarKind.Timestamp)]
        [InlineData("datetime2", GrpcScalarKind.Timestamp)]
        [InlineData("datetimeoffset", GrpcScalarKind.Timestamp)]
        [InlineData("date", GrpcScalarKind.Timestamp)]
        public void Map_covers_each_scalar_family(string dataType, GrpcScalarKind expected)
        {
            GrpcProtoTypeMapper.Map(dataType).Should().Be(expected);
        }

        // MySQL's refined names (ColumnDto.NativeDataType) take the proto type that holds the whole range.
        [Theory]
        [InlineData("tinyint(1)", GrpcScalarKind.Bool)]
        [InlineData("bit(8)", GrpcScalarKind.Int64)]
        [InlineData("bit(64)", GrpcScalarKind.UInt64)]
        [InlineData("tinyint unsigned", GrpcScalarKind.Int32)]
        [InlineData("smallint unsigned", GrpcScalarKind.Int32)]
        [InlineData("mediumint unsigned", GrpcScalarKind.Int32)]
        [InlineData("int unsigned", GrpcScalarKind.Int64)]
        [InlineData("bigint unsigned", GrpcScalarKind.UInt64)]
        public void Map_reads_mysql_refined_names(string dataType, GrpcScalarKind expected)
        {
            GrpcProtoTypeMapper.Map(dataType).Should().Be(expected);
        }

        // PostgreSQL's names (information_schema data_type, and the short aliases a type override may
        // use) through the PostgreSQL mapper; every one of them fell to string before.
        [Theory]
        [InlineData("integer", GrpcScalarKind.Int32)]
        [InlineData("int4", GrpcScalarKind.Int32)]
        [InlineData("int2", GrpcScalarKind.Int32)]
        [InlineData("int8", GrpcScalarKind.Int64)]
        [InlineData("boolean", GrpcScalarKind.Bool)]
        [InlineData("bool", GrpcScalarKind.Bool)]
        [InlineData("float4", GrpcScalarKind.Float)]
        [InlineData("double precision", GrpcScalarKind.Double)]
        [InlineData("float8", GrpcScalarKind.Double)]
        [InlineData("timestamp", GrpcScalarKind.Timestamp)]
        [InlineData("timestamp without time zone", GrpcScalarKind.Timestamp)]
        [InlineData("timestamp with time zone", GrpcScalarKind.Timestamp)]
        [InlineData("timestamptz", GrpcScalarKind.Timestamp)]
        [InlineData("bytea", GrpcScalarKind.Bytes)]
        [InlineData("numeric", GrpcScalarKind.String)]
        [InlineData("money", GrpcScalarKind.String)]
        [InlineData("uuid", GrpcScalarKind.String)]
        [InlineData("time without time zone", GrpcScalarKind.String)]
        [InlineData("interval", GrpcScalarKind.String)]
        [InlineData("jsonb", GrpcScalarKind.String)]
        [InlineData("ARRAY", GrpcScalarKind.String)]
        [InlineData("USER-DEFINED", GrpcScalarKind.String)]
        public void Map_reads_postgres_names(string dataType, GrpcScalarKind expected)
        {
            GrpcProtoTypeMapper.Map(dataType, BifrostQL.Ngsql.PostgresTypeMapper.Instance).Should().Be(expected);
        }

        // An integer name's width comes from the engine's range for it: SQLite stores 64 bits under
        // every name, so the name PostgreSQL reads as int32 is int64 there.
        [Fact]
        public void Map_takes_an_integer_names_width_from_the_dialects_range()
        {
            GrpcProtoTypeMapper.Map("integer", BifrostQL.Ngsql.PostgresTypeMapper.Instance).Should().Be(GrpcScalarKind.Int32);
            GrpcProtoTypeMapper.Map("int", BifrostQL.SqlServer.SqlServerTypeMapper.Instance).Should().Be(GrpcScalarKind.Int32);
            GrpcProtoTypeMapper.Map("tinyint", BifrostQL.SqlServer.SqlServerTypeMapper.Instance).Should().Be(GrpcScalarKind.Int32);
            GrpcProtoTypeMapper.Map("int", BifrostQL.MySql.MySqlTypeMapper.Instance).Should().Be(GrpcScalarKind.Int32);
            GrpcProtoTypeMapper.Map("INTEGER", BifrostQL.Sqlite.SqliteTypeMapper.Instance).Should().Be(GrpcScalarKind.Int64);
            GrpcProtoTypeMapper.Map("INT", BifrostQL.Sqlite.SqliteTypeMapper.Instance).Should().Be(GrpcScalarKind.Int64);
            GrpcProtoTypeMapper.Map("smallint", BifrostQL.Sqlite.SqliteTypeMapper.Instance).Should().Be(GrpcScalarKind.Int64);
            GrpcProtoTypeMapper.Map("integer").Should().Be(GrpcScalarKind.Int32, "no mapper keeps the name's own reading");
        }

        // "timestamp" is SQL Server's rowversion (bytes) and every other engine's date-time; the
        // dialect's mapper decides, and without one the rowversion reading stays.
        [Fact]
        public void Map_asks_the_dialect_what_timestamp_is()
        {
            GrpcProtoTypeMapper.Map("timestamp").Should().Be(GrpcScalarKind.Bytes);
            GrpcProtoTypeMapper.Map("timestamp", BifrostQL.SqlServer.SqlServerTypeMapper.Instance).Should().Be(GrpcScalarKind.Bytes);
            GrpcProtoTypeMapper.Map("timestamp", BifrostQL.MySql.MySqlTypeMapper.Instance).Should().Be(GrpcScalarKind.Timestamp);
        }

        [Theory]
        [InlineData("decimal")]
        [InlineData("numeric")]
        [InlineData("money")]
        [InlineData("smallmoney")]
        public void Map_carries_decimal_as_string_not_double(string dataType)
        {
            // ADR: exact decimal text on the wire, never a precision-losing double.
            GrpcProtoTypeMapper.Map(dataType).Should().Be(GrpcScalarKind.String);
            GrpcProtoTypeMapper.Map(dataType).Should().NotBe(GrpcScalarKind.Double);
        }

        [Fact]
        public void Map_is_case_and_whitespace_insensitive()
        {
            GrpcProtoTypeMapper.Map("  BigInt ").Should().Be(GrpcScalarKind.Int64);
        }

        [Fact]
        public void ProtoToken_renders_timestamp_as_well_known_type()
        {
            GrpcProtoTypeMapper.ProtoToken(GrpcScalarKind.Timestamp)
                .Should().Be("google.protobuf.Timestamp");
            GrpcProtoTypeMapper.ProtoToken(GrpcScalarKind.Int64).Should().Be("int64");
        }
    }
}
