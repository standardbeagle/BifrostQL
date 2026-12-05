using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// The proto3 wire type a database column maps to on the gRPC surface. All
    /// kinds except <see cref="Timestamp"/> are protobuf scalars; Timestamp is the
    /// well-known message <c>google.protobuf.Timestamp</c>.
    /// </summary>
    public enum GrpcScalarKind
    {
        Int32,
        Int64,
        /// <summary>proto <c>uint64</c>: an unsigned 64-bit column (MySQL <c>BIGINT UNSIGNED</c>).</summary>
        UInt64,
        Double,
        Float,
        Bool,
        String,
        Bytes,
        Timestamp,
    }

    /// <summary>
    /// Maps a column's effective SQL data type to its proto3 wire type, per the
    /// gRPC Schema Contract ADR. Two decisions this centralizes and must preserve:
    /// <list type="bullet">
    /// <item><b>decimal → string.</b> <c>decimal</c>/<c>numeric</c>/<c>money</c>
    /// carry canonical decimal text as proto <c>string</c>, never <c>double</c> —
    /// correcting the lossy float mapping of the seed generator (same "exact
    /// numerics as decimal strings" rule the client stack uses for Decimal keys).</item>
    /// <item><b>bigint stays int64.</b> Exact on the protobuf wire.</item>
    /// </list>
    /// Nullable presence is orthogonal to the type and handled by the contract
    /// builder (proto3 explicit presence), not here.
    /// </summary>
    public static class GrpcProtoTypeMapper
    {
        /// <param name="effectiveDataType">The column's <see cref="ColumnDto.EffectiveDataType"/>.</param>
        /// <param name="typeMapper">
        /// The model's dialect mapper, which decides what a bare <c>timestamp</c> is: SQL Server's
        /// rowversion (<see cref="ITypeMapper.IsRowVersion"/>, bytes) or, on every other engine, a
        /// date-time (<c>google.protobuf.Timestamp</c>), and whether a <c>real</c> is a 4-byte single
        /// (proto <c>float</c>) or, on SQLite, an 8-byte double (proto <c>double</c>;
        /// <see cref="ITypeMapper.IsSinglePrecisionFloat"/>). Without one, <c>timestamp</c> keeps the
        /// rowversion reading and <c>real</c> the single.
        /// </param>
        public static GrpcScalarKind Map(string effectiveDataType, ITypeMapper? typeMapper = null)
        {
            var normalized = StringNormalizer.NormalizeType(effectiveDataType);
            if (normalized == "timestamp" && typeMapper is not null && !typeMapper.IsRowVersion(effectiveDataType))
                return GrpcScalarKind.Timestamp;
            if (TryBitWidth(normalized, out var bits) && bits > 1)
                return bits < 64 ? GrpcScalarKind.Int64 : GrpcScalarKind.UInt64;

            return normalized switch
            {
                "int" or "smallint" or "tinyint" => GrpcScalarKind.Int32,
                "bigint" => GrpcScalarKind.Int64,
                // MySQL's refinements of the integer names (ColumnDto.NativeDataType): TINYINT(1) is
                // its BOOL; UNSIGNED takes the proto type that holds the whole range.
                "tinyint(1)" => GrpcScalarKind.Bool,
                "tinyint unsigned" or "smallint unsigned" or "mediumint unsigned" => GrpcScalarKind.Int32,
                "int unsigned" => GrpcScalarKind.Int64,
                "bigint unsigned" => GrpcScalarKind.UInt64,
                // ADR decimal strategy: exact decimal text, never a lossy double.
                "decimal" or "numeric" or "money" or "smallmoney" => GrpcScalarKind.String,
                "float" => GrpcScalarKind.Double,
                "real" => typeMapper is null || typeMapper.IsSinglePrecisionFloat(effectiveDataType)
                    ? GrpcScalarKind.Float
                    : GrpcScalarKind.Double,
                "bit" => GrpcScalarKind.Bool,
                "datetime" or "datetime2" or "datetimeoffset" or "smalldatetime" or "date"
                    => GrpcScalarKind.Timestamp,
                // SQL Server rowversion/timestamp is an 8-byte binary token, not temporal.
                "binary" or "varbinary" or "image" or "rowversion" or "timestamp"
                    => GrpcScalarKind.Bytes,
                _ => GrpcScalarKind.String,
            };
        }

        /// <summary>The declared width of a MySQL <c>bit(n)</c>.</summary>
        private static bool TryBitWidth(string normalized, out int bits)
        {
            bits = 0;
            return normalized.StartsWith("bit(", StringComparison.Ordinal) && normalized.EndsWith(')')
                && int.TryParse(normalized.AsSpan(4, normalized.Length - 5), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out bits);
        }

        /// <summary>
        /// The proto-source type token for a scalar kind (e.g. <c>int64</c>,
        /// <c>google.protobuf.Timestamp</c>). This is the value recorded in the
        /// field-number manifest so an incompatible type change on an existing
        /// number can be detected and fails generation.
        /// </summary>
        public static string ProtoToken(GrpcScalarKind kind) => kind switch
        {
            GrpcScalarKind.Int32 => "int32",
            GrpcScalarKind.Int64 => "int64",
            GrpcScalarKind.UInt64 => "uint64",
            GrpcScalarKind.Double => "double",
            GrpcScalarKind.Float => "float",
            GrpcScalarKind.Bool => "bool",
            GrpcScalarKind.String => "string",
            GrpcScalarKind.Bytes => "bytes",
            GrpcScalarKind.Timestamp => "google.protobuf.Timestamp",
            _ => "string",
        };
    }
}
