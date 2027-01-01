using System.Globalization;
using System.Security.Claims;
using System.Text;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A Redis client reads the SCAN cursor as an unsigned integer (<c>redis-cli --scan</c> with
    /// <c>strtoull</c>, StackExchange.Redis as a signed 64-bit number) and sends that number back.
    /// A cursor that is not one ends <c>redis-cli --scan</c> after the first page with no error.
    /// </summary>
    public sealed class RespScanRedisCursorTests
    {
        private static readonly ClaimsPrincipal Reader = new(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "user-scan") }, "resp"));

        [Fact]
        public async Task A_client_that_reads_the_cursor_as_a_number_reaches_every_key()
        {
            var seed = new[]
            {
                "DROP TABLE IF EXISTS many",
                "CREATE TABLE many (id INTEGER PRIMARY KEY)",
                "INSERT INTO many(id) WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 25) SELECT i FROM n",
            };
            await using var harness = await RespRealDbHarness.StartAsync(
                nameof(RespScanRedisCursorTests), Array.Empty<string>(), seed);

            var keys = await harness.RunAsync(Reader, async client =>
            {
                var found = new List<string>();
                ulong cursor = 0;
                do
                {
                    await client.SendCommandAsync("SCAN", cursor.ToString(CultureInfo.InvariantCulture), "MATCH", "many:*");
                    var page = (RespArray)(await client.ReadReplyAsync())!;
                    var next = Encoding.UTF8.GetString(((RespBulkString)page.Items![0]).Value!);
                    found.AddRange(((RespArray)page.Items[1]).Items!.Select(k => Encoding.UTF8.GetString(((RespBulkString)k).Value!)));
                    ulong.TryParse(next, NumberStyles.None, CultureInfo.InvariantCulture, out cursor)
                        .Should().BeTrue($"a Redis client parses the cursor as an unsigned integer, and got '{next}'");
                    cursor.Should().BeLessThanOrEqualTo(long.MaxValue, "StackExchange.Redis reads it signed");
                }
                while (cursor != 0);
                return found;
            });

            keys.Should().Equal(Enumerable.Range(1, 25).Select(i => $"many:{i}"));
        }
    }
}
