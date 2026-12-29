using BifrostQL.Server.Grpc;
using FluentAssertions;
using Grpc.Core;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// The gRPC contract of SQLite's declared types. <see cref="GrpcProtoTypeMapper"/> read SQL Server's
    /// names, so a SQLite <c>BOOLEAN</c>, <c>INTEGER</c> (the rowid alias), <c>DOUBLE</c> and
    /// <c>DOUBLE PRECISION</c> were proto <c>string</c>s, and a boolean or integer filter literal was refused
    /// with "requires a string". SQLite stores every integer as 64 bits whatever the declared name, so
    /// <c>INT</c> was an <c>int32</c> that a value past 2^31 overflowed.
    /// </summary>
    public sealed class GrpcSqliteTypeTests : IAsyncLifetime
    {
        private GrpcRealDbHarness _harness = null!;
        private GrpcWireTestClient _client = null!;

        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS kinds",
            "CREATE TABLE kinds (id INTEGER PRIMARY KEY, big INTEGER NULL, i INT NULL, b BOOLEAN NULL, " +
                "dbl DOUBLE NULL, dp DOUBLE PRECISION NULL, t TEXT NULL)",
            "INSERT INTO kinds VALUES (1, 9223372036854775807, 3000000000, 1, 1e300, -1e-300, 'one')",
            "INSERT INTO kinds VALUES (2, -9223372036854775808, -3000000000, 0, 0.1, 2.5, 'two')",
            "INSERT INTO kinds (id) VALUES (3)",
        };

        public async ValueTask InitializeAsync()
        {
            _harness = await GrpcRealDbHarness.StartAsync(nameof(GrpcSqliteTypeTests), new[] { "*.kinds { grpc-write: enabled }" }, SeedSql,
                new GrpcWireOptions { EnableWrites = true });
            _client = new GrpcWireTestClient(_harness.Invoker, _harness.Contract);
        }

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static Metadata User() => GrpcRealDbHarness.Identity("u1", roles: "member");

        private string Token(string field)
            => GrpcProtoTypeMapper.ProtoToken(_harness.Contract.Messages.Single(m => m.Name == "kindsRow")
                .Fields.Single(f => f.Name == field).Scalar!.Value);

        [Fact]
        public void Each_sqlite_column_maps_to_the_proto_type_that_holds_it()
        {
            var expected = new Dictionary<string, string>
            {
                ["id"] = "int64", ["big"] = "int64", ["i"] = "int64", ["b"] = "bool",
                ["dbl"] = "double", ["dp"] = "double", ["t"] = "string",
            };
            expected.ToDictionary(e => e.Key, e => Token(e.Key)).Should().Equal(expected);
        }

        [Fact]
        public async Task Get_and_List_carry_each_value_in_its_proto_type_and_a_null_as_absent()
        {
            var listed = await _client.ListAsync("kinds", User(), orderBy: "id");
            listed.Should().HaveCount(3);
            var got = (await _client.GetAsync("kinds", new Dictionary<string, object?> { ["id"] = 1L }, User()))!;

            foreach (var row in new[] { listed[0], got })
            {
                row["id"].Should().Be(1L);
                row["big"].Should().Be(long.MaxValue);
                row["i"].Should().Be(3000000000L);
                row["b"].Should().Be(true);
                row["dbl"].Should().Be(1e300);
                row["dp"].Should().Be(-1e-300);
            }
            listed[1]["b"].Should().Be(false);
            listed[1]["i"].Should().Be(-3000000000L);
            listed[1]["dbl"].Should().Be(0.1);
            listed[2].Keys.Should().BeEquivalentTo(new[] { "id" }, "every nullable column of row 3 is NULL: absent, never 0 or false");
        }

        [Fact]
        public async Task Filters_take_typed_literals_and_refuse_a_string_for_a_boolean()
        {
            async Task<long[]> Ids(string filter)
                => (await _client.ListAsync("kinds", User(), filter: filter, orderBy: "id")).Select(r => (long)r["id"]!).ToArray();

            (await Ids("""{"b":{"_eq":true}}""")).Should().Equal(1L);
            (await Ids("""{"b":{"_eq":false}}""")).Should().Equal(2L);
            (await Ids("""{"big":{"_eq":9223372036854775807}}""")).Should().Equal(1L);
            (await Ids("""{"i":{"_gt":2147483647}}""")).Should().Equal(1L);
            (await Ids("""{"dbl":{"_lt":1}}""")).Should().Equal(2L);
            (await Ids("""{"id":{"_in":[1,3]}}""")).Should().Equal(1L, 3L);

            var asText = async () => await Ids("""{"b":{"_eq":"1"}}""");
            (await asText.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        }

        [Fact]
        public async Task Insert_and_update_write_booleans_wide_integers_and_doubles()
        {
            (await _client.InsertAsync("kinds", new Dictionary<string, object?>
            {
                ["id"] = 4L, ["big"] = long.MinValue, ["i"] = 4000000000L, ["b"] = false, ["dbl"] = -1e300, ["dp"] = 0.5,
            }, User())).AffectedRows.Should().Be(1);
            var row = (await _client.GetAsync("kinds", new Dictionary<string, object?> { ["id"] = 4L }, User()))!;
            row["big"].Should().Be(long.MinValue);
            row["i"].Should().Be(4000000000L);
            row["b"].Should().Be(false);
            row["dbl"].Should().Be(-1e300);
            row["dp"].Should().Be(0.5);

            (await _client.UpdateAsync("kinds", new Dictionary<string, object?> { ["id"] = 4L, ["b"] = true }, User()))
                .AffectedRows.Should().Be(1);
            row = (await _client.GetAsync("kinds", new Dictionary<string, object?> { ["id"] = 4L }, User()))!;
            row["b"].Should().Be(true);
            row["i"].Should().Be(4000000000L, "control: an unsent column keeps its value");
        }
    }
}
