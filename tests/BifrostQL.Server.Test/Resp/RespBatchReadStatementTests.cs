using System.Security.Claims;
using System.Text;
using BifrostQL.Server.Resp;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// MGET and EXISTS read one table's keys in ONE statement, whatever the key type, hits and
    /// misses alike, and still answer what GET answers for each key.
    /// </summary>
    public sealed class RespBatchReadStatementTests
    {
        private static readonly ClaimsPrincipal Reader = new(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "user-reader") }, "resp"));

        private static readonly string[] Seed =
        {
            "CREATE TABLE users (name VARCHAR(40) PRIMARY KEY)",
            "INSERT INTO users (name) VALUES ('alice'), ('bob')",
            "CREATE TABLE days (d DATE PRIMARY KEY)",
            "INSERT INTO days (d) VALUES ('2026-01-02'), ('2026-01-03')",
            "CREATE TABLE things (id UNIQUEIDENTIFIER PRIMARY KEY)",
            "INSERT INTO things (id) VALUES ('0f8fad5b-d9cb-469f-a165-70867728950e'), ('7c9e6679-7425-40de-944b-e07fc1f90ae7')",
            "CREATE TABLE stock (product INT, region VARCHAR(20), PRIMARY KEY (product, region))",
            "INSERT INTO stock (product, region) VALUES (1, 'west'), (2, 'east')",
        };

        [Theory]
        [InlineData("users", "users:alice users:bob users:carol users:dan users:erin", 2)]
        [InlineData("days", "days:2026-01-02 days:20260103 days:2026-02-01 days:2026-02-02 days:2026-02-03", 2)]
        [InlineData("things", "things:0F8FAD5B-D9CB-469F-A165-70867728950E things:7c9e6679-7425-40de-944b-e07fc1f90ae7 things:11111111-1111-1111-1111-111111111111 things:22222222-2222-2222-2222-222222222222 things:33333333-3333-3333-3333-333333333333", 2)]
        [InlineData("stock", "stock:1:west stock:2:east stock:1:east stock:3:north stock:4:south", 2)]
        public async Task Hits_and_misses_of_one_table_are_one_statement(string table, string keys, int hits)
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
            await using var harness = await RespEngineDbHarness.StartAsync(TestEngine.SqlServer, "resp batch reads", Seed);

            var found = await CountAsync(harness, ["EXISTS", .. keys.Split(' ')]);

            found.Should().Be(hits);
            harness.ReadStatements(table).Should().Be(1);
        }

        [Fact]
        public async Task A_key_the_database_equates_in_another_spelling_is_still_found()
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
            await using var harness = await RespEngineDbHarness.StartAsync(TestEngine.SqlServer, "resp batch aliases", Seed);

            // The default collation is case-insensitive and ignores trailing spaces, and a datetime
            // literal spells a date column's value too.
            (await CountAsync(harness, ["EXISTS", "users:ALICE", "users:nobody"])).Should().Be(1);
            (await CountAsync(harness, ["EXISTS", "users:alice", "users:Alice", "users:alice ", "users:nobody"])).Should().Be(3);
            (await CountAsync(harness, ["EXISTS", "days:2026-01-02", "days:20260102T000000", "days:2026-02-01"])).Should().Be(2);
            (await CountAsync(harness, ["EXISTS", "stock:1:west", "stock:1:WEST", "stock:9:west"])).Should().Be(2);
        }

        private static Task<long> CountAsync(RespEngineDbHarness harness, string[] command)
            => harness.RunAsync(Reader, async client =>
            {
                await client.SendCommandAsync(command);
                var reply = await client.ReadReplyAsync();
                return reply is RespInteger integer
                    ? integer.Value
                    : throw new RespWireException((reply as RespError)?.Message ?? reply?.ToString() ?? "no reply");
            });
    }
}
