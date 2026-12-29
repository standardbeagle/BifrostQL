using BifrostQL.Server.Grpc;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// A SQLite <c>REAL</c> is an 8-byte IEEE double, but the gRPC contract mapped every
    /// <c>real</c> to proto <c>float</c> (4 bytes, the SQL Server / PostgreSQL meaning): 1e300
    /// arrived as Infinity and 0.1 as 0.100000001490116. On SQLite it is now proto <c>double</c>.
    /// </summary>
    public sealed class GrpcSqliteRealTests : IAsyncLifetime
    {
        private GrpcRealDbHarness _harness = null!;
        private GrpcWireTestClient _client = null!;

        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS measures",
            "CREATE TABLE measures (id INTEGER PRIMARY KEY, r REAL NOT NULL)",
            "INSERT INTO measures(id, r) VALUES (1, 1e300), (2, 0.1), (3, -1e300)",
        };

        public async ValueTask InitializeAsync()
        {
            _harness = await GrpcRealDbHarness.StartAsync(nameof(GrpcSqliteRealTests), Array.Empty<string>(), SeedSql);
            _client = new GrpcWireTestClient(_harness.Invoker, _harness.Contract);
        }

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static global::Grpc.Core.Metadata User() => GrpcRealDbHarness.Identity("u1", roles: "member");

        [Fact]
        public void The_contract_carries_a_sqlite_real_as_proto_double()
        {
            var row = _harness.Contract.Messages.Single(m => m.Name == "measuresRow");
            row.Fields.Single(f => f.Name == "r").Scalar.Should().Be(GrpcScalarKind.Double);
        }

        [Fact]
        public async Task Get_and_List_return_each_real_exactly()
        {
            (await _client.GetAsync("measures", new Dictionary<string, object?> { ["id"] = 1 }, User()))!["r"].Should().Be(1e300);
            (await _client.GetAsync("measures", new Dictionary<string, object?> { ["id"] = 2 }, User()))!["r"].Should().Be(0.1);

            var rows = await _client.ListAsync("measures", User());
            rows.Select(r => r["r"]).Should().Equal(1e300, 0.1, -1e300);
        }

        [Fact]
        public void A_real_on_another_engine_stays_proto_float()
        {
            // Control: SQL Server and PostgreSQL store real as a 4-byte single.
            GrpcProtoTypeMapper.Map("real", BifrostQL.SqlServer.SqlServerTypeMapper.Instance).Should().Be(GrpcScalarKind.Float);
            GrpcProtoTypeMapper.Map("real", BifrostQL.Sqlite.SqliteTypeMapper.Instance).Should().Be(GrpcScalarKind.Double);
        }
    }
}
