using System.Net;
using BifrostQL.Server.Resp;
using FluentAssertions;
using StackExchange.Redis;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// StackExchange.Redis picks commands by the version INFO and HELLO report: below 2.8 it lists
    /// keys with KEYS, which this front door does not serve, and from 4.0 it deletes with UNLINK,
    /// which it does not serve either.
    /// </summary>
    public sealed class RespServerVersionTests : IAsyncLifetime
    {
        private const string LoginUser = "u";
        private const string LoginSecret = "pw";

        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS notes",
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL, author TEXT)",
            "INSERT INTO notes(id, body) VALUES (1,'a'),(2,'b'),(3,'c'),(4,'d'),(5,'e')",
        };

        private RespTcpServerHarness _server = null!;
        private ConnectionMultiplexer _mux = null!;

        public async ValueTask InitializeAsync()
        {
            var store = new FakeRespCredentialStore()
                .Add(LoginUser, LoginSecret, RespTcpServerHarness.TenantPrincipal("user-a", "tenant-a"));
            var options = new RespWireOptions { RequireAuthentication = true, EnableWrites = true, Endpoint = "/graphql", AllowCleartextAuth = true };
            _server = await RespTcpServerHarness.StartAsync(
                nameof(RespServerVersionTests), Array.Empty<string>(), SeedSql, store, options);
            _mux = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
            {
                EndPoints = { { "127.0.0.1", _server.Port } },
                User = LoginUser,
                Password = LoginSecret,
                AbortOnConnectFail = false,
                ConnectTimeout = 5000,
                SyncTimeout = 5000,
            });
        }

        public async ValueTask DisposeAsync()
        {
            if (_mux is not null) await _mux.DisposeAsync();
            await _server.DisposeAsync();
        }

        [Fact]
        public void RealClient_ListsKeys_WithScan()
        {
            var server = _mux.GetServer(IPAddress.Loopback, _server.Port);

            var keys = server.Keys(pattern: "notes:*", pageSize: 2).Select(k => (string)k!).ToList();

            keys.Should().Equal("notes:1", "notes:2", "notes:3", "notes:4", "notes:5");
        }

        [Fact]
        public async Task RealClient_DeletesAKey_WithACommandTheServerServes()
        {
            var db = _mux.GetDatabase();

            (await db.KeyDeleteAsync("notes:5")).Should().BeTrue();
            (await db.KeyExistsAsync("notes:5")).Should().BeFalse();
        }

        [Fact]
        public async Task RealClient_ReadsSeveralFields_InOneCall()
        {
            var values = await _mux.GetDatabase().HashGetAsync("notes:2", new RedisValue[] { "body", "no_such_field", "id" });

            values.Select(v => (string?)v).Should().Equal("b", null, "2");
        }

        [Fact]
        public async Task RealClient_WritesSeveralFields_InOneCall()
        {
            var db = _mux.GetDatabase();

            await db.HashSetAsync("notes:3", new HashEntry[] { new("body", "changed"), new("author", "ada") });

            (await db.HashGetAllAsync("notes:3")).ToDictionary(e => (string)e.Name!, e => (string?)e.Value)
                .Should().Contain("body", "changed").And.Contain("author", "ada");
        }

        [Fact]
        public async Task RealClient_IsTold_WhenAWriteOfSeveralFieldsReachesNoRow()
        {
            var write = () => _mux.GetDatabase().HashSetAsync("notes:99", new HashEntry[] { new("body", "x"), new("author", "y") });

            await write.Should().ThrowAsync<RedisException>();
        }
    }
}
