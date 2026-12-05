using System.Security.Claims;
using System.Text;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A multi-key read must agree with a single GET of each key. A single GET asks the database
    /// whether the row matches; the MGET/EXISTS batch asked the database too, but then mapped the
    /// returned rows back to the requested keys by comparing invariant strings. Where the database
    /// equates values the string compare does not (a case-insensitive collation; on SQL Server also
    /// a uniqueidentifier key written in upper case, or a datetime key in another format), GET found
    /// the row and MGET answered nil for the same key. Driven over the real wire into the real read
    /// pipeline (seeded SQLite, keys declared <c>COLLATE NOCASE</c>).
    /// </summary>
    public sealed class RespMultiKeyAgreementTests
    {
        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS tags",
            "CREATE TABLE tags (code TEXT COLLATE NOCASE PRIMARY KEY, label TEXT NOT NULL)",
            "INSERT INTO tags(code, label) VALUES ('alpha','A'),('beta','B')",
            "DROP TABLE IF EXISTS scoped_tags",
            "CREATE TABLE scoped_tags (ns TEXT COLLATE NOCASE NOT NULL, code TEXT COLLATE NOCASE NOT NULL, label TEXT NOT NULL, PRIMARY KEY (ns, code))",
            "INSERT INTO scoped_tags(ns, code, label) VALUES ('x','alpha','XA'),('x','beta','XB')",
        };

        private static readonly ClaimsPrincipal Caller =
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "reader") }, authenticationType: "resp"));

        private static Task<RespValue> SendAsync(RespRealDbHarness harness, params string[] command) =>
            harness.RunAsync(Caller, async client =>
            {
                await client.SendCommandAsync(command);
                return await client.ReadReplyAsync() ?? throw new InvalidOperationException("connection closed");
            });

        private static IReadOnlyList<string?> BulkTexts(RespValue reply)
        {
            reply.Should().BeOfType<RespArray>();
            return ((RespArray)reply).Items!.Select(item => item switch
            {
                RespBulkString { Value: { } bytes } => Encoding.UTF8.GetString(bytes),
                _ => null,
            }).ToList();
        }

        [Theory]
        [InlineData("tags:ALPHA", "tags:beta", "tags:Beta")]
        [InlineData("scoped_tags:X:ALPHA", "scoped_tags:x:beta", "scoped_tags:x:BETA")]
        public async Task MGet_and_Exists_agree_with_a_single_Get_of_each_key(string first, string second, string third)
        {
            await using var harness = await RespRealDbHarness.StartAsync(
                nameof(MGet_and_Exists_agree_with_a_single_Get_of_each_key) + first.Length, Array.Empty<string>(), SeedSql);
            var keys = new[] { first, second, third, first.Split(':')[0] + ":missing" + (first.Count(c => c == ':') == 2 ? ":k" : "") };

            var singles = new List<string?>();
            foreach (var key in keys)
                singles.Add(await harness.GetAsync(Caller, key));
            singles.Take(3).Should().OnlyContain(s => s != null, "the database matches each key case-insensitively");
            singles[3].Should().BeNull();

            var batch = BulkTexts(await SendAsync(harness, new[] { RespProtocol.MGet }.Concat(keys).ToArray()));
            batch.Should().Equal(singles, "MGET answers each key exactly as GET does");

            var exists = await SendAsync(harness, new[] { "EXISTS" }.Concat(keys).ToArray());
            exists.Should().BeOfType<RespInteger>().Which.Value.Should().Be(3);
        }
    }
}
