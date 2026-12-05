using BifrostQL.Server.Grpc;
using BifrostQL.TestDb;
using FluentAssertions;
using Grpc.Core;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// The gRPC contract of a real PostgreSQL table. <see cref="GrpcProtoTypeMapper"/> read SQL Server's
    /// type names only, so PostgreSQL's <c>integer</c>, <c>boolean</c>, <c>double precision</c>,
    /// <c>timestamp without time zone</c>, <c>timestamp with time zone</c> and <c>bytea</c> fell into
    /// "anything else is a string": every such field was a proto <c>string</c>, and an integer filter
    /// literal (<c>{"id":{"_eq":1}}</c>) was refused with "requires a string".
    /// </summary>
    public sealed class GrpcPostgresTypeTests : IAsyncLifetime
    {
        private static readonly byte[] Blob = { 0x00, 0xFF, 0x10, 0x7F };

        private static readonly string[] SeedSql =
        {
            "CREATE TYPE mood AS ENUM ('calm', 'ecstatic')",
            "CREATE TABLE typed (id integer PRIMARY KEY, si smallint NULL, bi bigint NULL, b boolean NULL, " +
                "r real NULL, d double precision NULL, n numeric(12,3) NULL, m money NULL, ts timestamp(6) NULL, " +
                "tz timestamptz(6) NULL, dt date NULL, by bytea NULL, u uuid NULL, t text NULL, vc varchar(20) NULL, " +
                "tm time NULL, iv interval NULL, j jsonb NULL, arr integer[] NULL, md mood NULL)",
            "INSERT INTO typed VALUES (1, 32767, 9223372036854775807, true, 1.5, 1e300, 12345.678, 12.34, " +
                "'2024-03-10 02:30:00.000001', '2024-03-31 02:30:00.123456+01', '2024-02-29', '\\x00ff107f', " +
                "'0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0', 'text', 'vc', '12:34:56', '1 day', '{\"a\":1}', '{1,2}', 'calm')",
            "INSERT INTO typed (id) VALUES (2)",
        };

        private GrpcRealDbHarness _harness = null!;
        private GrpcWireTestClient _client = null!;

        public async Task InitializeAsync()
        {
            if (!TestDatabases.IsConfigured(TestEngine.Postgres))
                return;
            _harness = await GrpcRealDbHarness.StartOnEngineAsync(TestEngine.Postgres, "grpc postgres types",
                new[] { "*.typed { grpc-write: enabled }" }, SeedSql, new GrpcWireOptions { EnableWrites = true });
            _client = new GrpcWireTestClient(_harness.Invoker, _harness.Contract);
        }

        public async Task DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }

        private static void SkipUnlessConfigured()
            => Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));

        private static Metadata User() => GrpcRealDbHarness.Identity("u1", roles: "member");

        private string Token(string message, string field)
            => GrpcProtoTypeMapper.ProtoToken(_harness.Contract.Messages.Single(m => m.Name == message)
                .Fields.Single(f => f.Name == field).Scalar!.Value);

        [SkippableFact]
        public void Each_postgres_column_maps_to_the_proto_type_that_holds_it()
        {
            SkipUnlessConfigured();
            var expected = new Dictionary<string, string>
            {
                ["id"] = "int32", ["si"] = "int32", ["bi"] = "int64", ["b"] = "bool",
                ["r"] = "float", ["d"] = "double",
                ["n"] = "string", ["m"] = "string",
                ["ts"] = "google.protobuf.Timestamp", ["tz"] = "google.protobuf.Timestamp", ["dt"] = "google.protobuf.Timestamp",
                ["by"] = "bytes",
                ["u"] = "string", ["t"] = "string", ["vc"] = "string", ["tm"] = "string", ["iv"] = "string",
                ["j"] = "string", ["arr"] = "string", ["md"] = "string",
            };
            expected.ToDictionary(e => e.Key, e => Token("typedRow", e.Key)).Should().Equal(expected);
            Token("GettypedRequest", "id").Should().Be("int32");
        }

        [SkippableFact]
        public async Task Get_and_List_carry_each_value_in_its_proto_type_and_a_null_as_absent()
        {
            SkipUnlessConfigured();
            var listed = await _client.ListAsync("typed", User(), orderBy: "id");
            listed.Should().HaveCount(2);
            var got = await _client.GetAsync("typed", new Dictionary<string, object?> { ["id"] = 1 }, User());
            got.Should().NotBeNull();

            foreach (var row in new[] { listed[0], got! })
            {
                row["id"].Should().Be(1);
                row["si"].Should().Be(32767);
                row["bi"].Should().Be(long.MaxValue);
                row["b"].Should().Be(true);
                row["r"].Should().Be(1.5f);
                row["d"].Should().Be(1e300);
                row["n"].Should().Be("12345.678");
                row["ts"].Should().Be(new DateTime(2024, 3, 10, 2, 30, 0, DateTimeKind.Utc).AddTicks(10));
                row["tz"].Should().Be(new DateTime(2024, 3, 31, 1, 30, 0, DateTimeKind.Utc).AddTicks(1234560));
                row["dt"].Should().Be(new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc));
                row["by"].Should().BeOfType<byte[]>().Which.Should().Equal(Blob);
                row["u"].Should().Be("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
                row["t"].Should().Be("text");
                row["md"].Should().Be("calm");
            }

            // Every nullable column of row 2 is NULL: absent on the wire, never a zero or "".
            var nulls = listed[1];
            nulls["id"].Should().Be(2);
            nulls.Keys.Should().BeEquivalentTo(new[] { "id" });
        }

        [SkippableFact]
        public async Task Filters_take_typed_literals_and_refuse_a_string_for_an_integer()
        {
            SkipUnlessConfigured();
            async Task<int[]> Ids(string filter)
                => (await _client.ListAsync("typed", User(), filter: filter, orderBy: "id")).Select(r => (int)r["id"]!).ToArray();

            (await Ids("""{"id":{"_eq":1}}""")).Should().Equal(1);
            (await Ids("""{"id":{"_in":[1,2]}}""")).Should().Equal(1, 2);
            (await Ids("""{"si":{"_eq":32767}}""")).Should().Equal(1);
            (await Ids("""{"bi":{"_gte":9223372036854775807}}""")).Should().Equal(1);
            (await Ids("""{"b":{"_eq":true}}""")).Should().Equal(1);
            (await Ids("""{"d":{"_gt":1}}""")).Should().Equal(1);
            (await Ids("""{"r":{"_eq":1.5}}""")).Should().Equal(1);
            (await Ids("""{"b":{"_null":true}}""")).Should().Equal(2);

            var asText = async () => await Ids("""{"id":{"_eq":"1"}}""");
            (await asText.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        }

        [SkippableFact]
        public async Task Insert_update_and_delete_write_each_typed_value()
        {
            SkipUnlessConfigured();
            var ts = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(70);
            var inserted = await _client.InsertAsync("typed", new Dictionary<string, object?>
            {
                ["id"] = 3, ["si"] = -32768, ["bi"] = long.MinValue, ["b"] = false, ["r"] = -2.25f, ["d"] = -1e-300,
                ["n"] = "-0.001", ["ts"] = ts, ["tz"] = ts, ["dt"] = new DateTime(1999, 12, 31, 0, 0, 0, DateTimeKind.Utc),
                ["by"] = Blob, ["t"] = "inserted",
            }, User());
            inserted.AffectedRows.Should().Be(1);

            var row = (await _client.GetAsync("typed", new Dictionary<string, object?> { ["id"] = 3 }, User()))!;
            row["si"].Should().Be(-32768);
            row["bi"].Should().Be(long.MinValue);
            row["b"].Should().Be(false);
            row["r"].Should().Be(-2.25f);
            row["d"].Should().Be(-1e-300);
            row["n"].Should().Be("-0.001");
            row["ts"].Should().Be(ts);
            row["tz"].Should().Be(ts);
            row["dt"].Should().Be(new DateTime(1999, 12, 31, 0, 0, 0, DateTimeKind.Utc));
            row["by"].Should().BeOfType<byte[]>().Which.Should().Equal(Blob);

            var updated = await _client.UpdateAsync("typed", new Dictionary<string, object?>
            {
                ["id"] = 3, ["b"] = true, ["bi"] = 42L, ["by"] = new byte[] { 1, 2 },
            }, User());
            updated.AffectedRows.Should().Be(1);
            row = (await _client.GetAsync("typed", new Dictionary<string, object?> { ["id"] = 3 }, User()))!;
            row["b"].Should().Be(true);
            row["bi"].Should().Be(42L);
            row["by"].Should().BeOfType<byte[]>().Which.Should().Equal(new byte[] { 1, 2 });
            row["si"].Should().Be(-32768, "control: an unsent column keeps its value");

            (await _client.DeleteAsync("typed", new Dictionary<string, object?> { ["id"] = 3 }, User())).AffectedRows.Should().Be(1);
            (await _client.GetAsync("typed", new Dictionary<string, object?> { ["id"] = 3 }, User())).Should().BeNull();
        }
    }
}
