using BifrostQL.Server.Grpc;
using BifrostQL.Server.Test.Resp;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// The gRPC contract of a real MySQL table. A MySQL TIMESTAMP is a date-time (only SQL Server's
    /// <c>timestamp</c> is a rowversion), but it was mapped to <c>bytes</c>; INT UNSIGNED was
    /// <c>int32</c> and BIGINT UNSIGNED <c>int64</c>, so their upper halves overflowed; TINYINT(1)
    /// (MySQL's BOOL) was <c>int32</c>. Encoding the row the driver returns failed, which every List
    /// and Get answered as Internal.
    /// </summary>
    public sealed class GrpcMySqlTypeTests
    {
        [SkippableFact]
        public async Task MySql_row_maps_timestamp_unsigned_and_bool_to_wire_types_that_hold_their_values()
        {
            Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
            await using var harness = await RespEngineDbHarness.StartAsync(TestEngine.MySql, "grpc mysql types", new[]
            {
                "CREATE TABLE typed (id BIGINT UNSIGNED NOT NULL PRIMARY KEY, ts TIMESTAMP(6) NULL, su SMALLINT UNSIGNED NULL, " +
                    "iu INT UNSIGNED NULL, flag TINYINT(1) NULL, ti TINYINT NULL)",
                "INSERT INTO typed (id, ts, su, iu, flag, ti) VALUES " +
                    "(18446744073709551615, '2038-01-19 03:14:07.999999', 65535, 4294967295, 1, -128)",
            });

            var model = await harness.Reads.GetModelAsync(harness.EndpointPathValue);
            var visible = GrpcSchemaVisibility.ProjectAll(model);
            var manifest = GrpcFieldNumberManifest.Empty().Reconcile(visible);
            var contract = GrpcSchemaGenerator.BuildContract(visible, manifest);

            var rowMessage = contract.Messages.Single(m => m.Name == "typedRow");
            Token(rowMessage, "ts").Should().Be("google.protobuf.Timestamp");
            Token(rowMessage, "su").Should().Be("int32");
            Token(rowMessage, "iu").Should().Be("int64");
            Token(rowMessage, "id").Should().Be("uint64");
            Token(rowMessage, "flag").Should().Be("bool");
            Token(rowMessage, "ti").Should().Be("int32");
            Token(contract.Messages.Single(m => m.Name == "GettypedRequest"), "id").Should().Be("uint64");

            // The values the read path hands the codec are the driver's: ulong, DateTime, ushort,
            // uint, bool, sbyte. Every one must encode under its mapped type.
            var row = new Dictionary<string, object?>();
            await using (var conn = new MySqlConnector.MySqlConnection(harness.ConnectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, ts, su, iu, flag, ti FROM typed";
                await using var reader = await cmd.ExecuteReaderAsync();
                (await reader.ReadAsync()).Should().BeTrue();
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.GetValue(i);
            }
            var encode = () => GrpcMessageCodec.EncodeRow(rowMessage, row);
            encode.Should().NotThrow();
        }

        /// <summary>
        /// MySQL reports DOUBLE as data type <c>double</c>, a name the mapper did not know, so the
        /// column was a proto <c>string</c> carrying decimal text. It shares the name with SQLite's DOUBLE.
        /// </summary>
        [SkippableFact]
        public async Task MySql_double_is_proto_double()
        {
            Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
            await using var harness = await RespEngineDbHarness.StartAsync(TestEngine.MySql, "grpc mysql double", new[]
            {
                "CREATE TABLE measures (id INT NOT NULL PRIMARY KEY, dbl DOUBLE NULL)",
            });

            var model = await harness.Reads.GetModelAsync(harness.EndpointPathValue);
            var visible = GrpcSchemaVisibility.ProjectAll(model);
            var contract = GrpcSchemaGenerator.BuildContract(visible, GrpcFieldNumberManifest.Empty().Reconcile(visible));

            var rowMessage = contract.Messages.Single(m => m.Name == "measuresRow");
            Token(rowMessage, "dbl").Should().Be("double");
            var decoded = GrpcWireTestClient.DecodeRow(rowMessage,
                GrpcMessageCodec.EncodeRow(rowMessage, new Dictionary<string, object?> { ["id"] = 1, ["dbl"] = 1e300 }));
            decoded["dbl"].Should().Be(1e300);
        }

        private static string Token(GrpcMessage message, string field)
            => GrpcProtoTypeMapper.ProtoToken(message.Fields.Single(f => f.Name == field).Scalar!.Value);
    }
}
