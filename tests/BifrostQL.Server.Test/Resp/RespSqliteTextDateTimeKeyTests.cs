using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A SQLite DATETIME primary key is text: whatever spelling the writer chose is what the row
    /// holds and what the database compares. Microsoft.Data.Sqlite writes
    /// <c>yyyy-MM-dd HH:mm:ss.FFFFFFF</c>; many apps write ISO 8601 with a <c>T</c>, a padded
    /// fraction or a zone. A key SCAN emits for such a row must read the same row back with GET,
    /// HGET, MGET and EXISTS, and SCAN must visit each row once, whichever spelling it holds.
    /// </summary>
    public sealed class RespSqliteTextDateTimeKeyTests
    {
        private static readonly ClaimsPrincipal Caller =
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "reader") }, authenticationType: "resp"));

        private static readonly string[] Seed =
        {
            "CREATE TABLE logs (at DATETIME NOT NULL PRIMARY KEY, label TEXT NOT NULL)",
            // Microsoft.Data.Sqlite's own spelling: no fraction when there is none, trailing zeros dropped.
            "INSERT INTO logs (at, label) VALUES ('2024-01-02 03:04:05', 'm0'), ('2024-01-02 03:04:05.1', 'm1'), ('2024-01-02 03:04:05.25', 'm2')",
            // ISO 8601 with a T: whole seconds, a padded millisecond fraction, a UTC zone, an offset.
            "INSERT INTO logs (at, label) VALUES ('2024-01-02T03:04:05', 'i0'), ('2024-01-02T03:04:05.100', 'i1'), " +
                "('2024-01-02T03:04:05.200Z', 'i2'), ('2024-01-02T03:04:06+02:00', 'i3')",
            // A composite key with a text datetime part.
            "CREATE TABLE slots (at DATETIME NOT NULL, n INTEGER NOT NULL, label TEXT NOT NULL, PRIMARY KEY (at, n))",
            "INSERT INTO slots (at, n, label) VALUES ('2024-01-02 03:04:05.1', 1, 'a'), ('2024-01-02 03:04:05.1', 2, 'b'), " +
                "('2024-01-02T03:04:05.100', 1, 'c')",
        };

        private static string? Text(RespValue value) => value switch
        {
            RespBulkString { Value: { } bytes } => Encoding.UTF8.GetString(bytes),
            RespSimpleString s => s.Value,
            _ => null,
        };

        private static string? Label(RespValue value) =>
            Text(value) is { } json ? JsonDocument.Parse(json).RootElement.GetProperty("label").GetString() : null;

        private static async Task<RespValue> SendAsync(RespTestClient client, params string[] command)
        {
            await client.SendCommandAsync(command);
            return await client.ReadReplyAsync() ?? throw new InvalidOperationException("connection closed");
        }

        [Theory]
        [InlineData("logs", new[] { "m0", "m1", "m2", "i0", "i1", "i2", "i3" })]
        [InlineData("slots", new[] { "a", "b", "c" })]
        public async Task Every_key_scan_emits_reads_its_own_row_and_each_row_is_paged_once(string table, string[] labels)
        {
            await using var harness = await RespRealDbHarness.StartAsync($"sqlite_text_dt_{table}", Array.Empty<string>(), Seed);

            // One session: the SCAN cursor is bound to it.
            var (keys, gets, hgets, mget, exists) = await harness.RunAsync(Caller, async client =>
            {
                var found = new List<string>();
                var cursor = RespProtocol.ScanStartCursor;
                for (var page = 0; page < 20; page++)
                {
                    var reply = await SendAsync(client, RespProtocol.Scan, cursor, RespProtocol.ScanMatchOption,
                        table + RespProtocol.ScanWildcardSuffix, RespProtocol.ScanCountOption, "1");
                    reply.Should().BeOfType<RespArray>($"SCAN answers an array, not {reply}");
                    var items = ((RespArray)reply).Items!;
                    cursor = Text(items[0])!;
                    found.AddRange(((RespArray)items[1]).Items!.Select(i => Text(i)!));
                    if (cursor == RespProtocol.ScanStartCursor)
                        break;
                }

                var getLabels = new List<string?>();
                var hgetLabels = new List<string?>();
                foreach (var key in found)
                {
                    getLabels.Add(Label(await SendAsync(client, RespProtocol.Get, key)));
                    hgetLabels.Add(Text(await SendAsync(client, RespProtocol.HGet, key, "label")));
                }
                var mgetReply = (RespArray)await SendAsync(client, new[] { RespProtocol.MGet }.Concat(found).ToArray());
                var existsReply = await SendAsync(client, new[] { RespProtocol.Exists }.Concat(found).ToArray());
                return (found, getLabels, hgetLabels, mgetReply.Items!.Select(Label).ToList(), existsReply);
            });

            keys.Should().OnlyHaveUniqueItems("SCAN pages each row once");
            keys.Should().HaveCount(labels.Length, $"SCAN visits every row; keys: {string.Join(", ", keys)}");
            keys.Should().OnlyContain(k => k.Count(c => c == RespProtocol.KeySeparator) == (table == "slots" ? 2 : 1),
                "a datetime key part carries no ':' separator");
            gets.Should().BeEquivalentTo(labels, $"GET of each SCAN key reads that key's row; keys: {string.Join(", ", keys)}");
            hgets.Should().Equal(gets, "HGET reads the same rows");
            mget.Should().Equal(gets, "MGET reads the same rows");
            exists.Should().BeOfType<RespInteger>().Which.Value.Should().Be(labels.Length);
        }
    }
}
