using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A table the caller may read, with one <c>policy-read-deny</c> column (refused by default):
    /// GET, MGET and HGETALL serve the readable columns and leave the denied one out, as the
    /// RESP guide documents. Before the fix the row query named EVERY model column, so the policy
    /// refused the whole read with <c>-NOPERM</c> and no row of such a table was reachable over
    /// RESP, while pgwire's <c>SELECT *</c> (the same projection, invariant 9) served it.
    /// </summary>
    public sealed class RespDeniedColumnReadTests : IAsyncLifetime
    {
        private static readonly string[] MetadataRules =
        {
            "*.members { policy-actions: read; policy-read-deny: secret }",
            "*.grants { policy-actions: read; policy-read-deny: secret }",
        };

        private static readonly string[] SeedSql =
        {
            "CREATE TABLE members (id INTEGER PRIMARY KEY, handle TEXT NOT NULL, secret TEXT NOT NULL)",
            "INSERT INTO members (id, handle, secret) VALUES (1, 'ash', 'tok-ash'), (2, 'brim', 'tok-brim')",
            "CREATE TABLE grants (member_id INTEGER NOT NULL, slot INTEGER NOT NULL, item TEXT NOT NULL, secret TEXT NOT NULL, PRIMARY KEY (member_id, slot))",
            "INSERT INTO grants (member_id, slot, item, secret) VALUES (1, 0, 'axe', 'tok-g10'), (1, 1, 'rope', 'tok-g11')",
            // Control: a table with no policy serves every column.
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL, secret TEXT NOT NULL)",
            "INSERT INTO notes (id, body, secret) VALUES (1, 'visible', 'plain')",
        };

        private RespRealDbHarness _harness = null!;

        public async ValueTask InitializeAsync()
            => _harness = await RespRealDbHarness.StartAsync(nameof(RespDeniedColumnReadTests), MetadataRules, SeedSql);

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static ClaimsPrincipal Caller() =>
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, authenticationType: "resp"));

        private static string[] Keys(string? json)
        {
            json.Should().NotBeNull();
            using var doc = JsonDocument.Parse(json!);
            return doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        }

        [Fact]
        public async Task Get_serves_the_readable_columns_without_the_denied_one()
        {
            var json = await _harness.GetAsync(Caller(), "members:1");
            Keys(json).Should().Equal("id", "handle");
            json.Should().Contain("\"ash\"").And.NotContain("tok-");
        }

        [Fact]
        public async Task Get_on_a_composite_key_serves_the_readable_columns_without_the_denied_one()
        {
            var json = await _harness.GetAsync(Caller(), "grants:1:1");
            Keys(json).Should().Equal("member_id", "slot", "item");
            json.Should().Contain("\"rope\"").And.NotContain("tok-");
        }

        [Fact]
        public async Task HGetAll_serves_the_readable_columns_without_the_denied_one()
        {
            var hash = await _harness.HGetAllAsync(Caller(), "members:2");
            hash.Should().Equal(new Dictionary<string, string?> { ["id"] = "2", ["handle"] = "brim" });
        }

        [Fact]
        public async Task MGet_across_single_and_composite_keys_serves_every_row_without_the_denied_column()
        {
            var replies = await _harness.RunAsync(Caller(), async client =>
            {
                await client.SendCommandAsync("MGET", "members:1", "members:2", "grants:1:0", "grants:1:1", "members:9");
                var reply = await client.ReadReplyAsync();
                if (reply is RespError error)
                    throw new RespWireException(error.Message);
                return ((RespArray)reply!).Items!.Select(v => v is RespBulkString { Value: { } b } ? Encoding.UTF8.GetString(b) : null).ToList();
            });

            replies.Should().HaveCount(5);
            Keys(replies[0]).Should().Equal("id", "handle");
            Keys(replies[1]).Should().Equal("id", "handle");
            Keys(replies[2]).Should().Equal("member_id", "slot", "item");
            Keys(replies[3]).Should().Equal("member_id", "slot", "item");
            replies[4].Should().BeNull("a missing key is nil");
            string.Concat(replies).Should().Contain("brim").And.Contain("axe").And.NotContain("tok-");
        }

        [Fact]
        public async Task A_table_without_a_column_policy_still_serves_every_column()
        {
            Keys(await _harness.GetAsync(Caller(), "notes:1")).Should().Equal("id", "body", "secret");
        }
    }
}
