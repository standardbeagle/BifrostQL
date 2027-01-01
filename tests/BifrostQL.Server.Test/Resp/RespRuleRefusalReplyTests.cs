using System.Security.Claims;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A value one of the model's declared rules refuses is the caller's bad value too: it answers
    /// the invalid-value reply, not <c>ERR internal error</c>.
    /// </summary>
    public sealed class RespRuleRefusalReplyTests
    {
        private static readonly ClaimsPrincipal Writer = new(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "user-writer") }, "resp"));

        [Fact]
        public async Task A_value_a_declared_rule_refuses_answers_the_invalid_value_reply()
        {
            var seed = new[]
            {
                "DROP TABLE IF EXISTS goods",
                "CREATE TABLE goods (id INTEGER PRIMARY KEY, name TEXT, price INTEGER NOT NULL)",
                "INSERT INTO goods(id, name, price) VALUES (1, 'tent', 5)",
            };
            var rules = new[] { "main.goods.price { min: 0 }", "main.goods.name { required: true }" };
            await using var harness = await RespRealDbHarness.StartAsync(
                nameof(RespRuleRefusalReplyTests), rules, seed, enableWrites: true);

            var replies = await harness.RunAsync(Writer, async client =>
            {
                var answers = new List<string>();
                foreach (var json in new[] { """{"price":-1}""", """{"name":null}""", """{"price":null}""" })
                {
                    await client.SendCommandAsync("SET", "goods:1", json);
                    var reply = await client.ReadReplyAsync();
                    answers.Add((reply as RespError)?.Message ?? reply?.ToString() ?? "no reply");
                }
                return answers;
            });

            replies.Should().Equal(Enumerable.Repeat(RespProtocol.InvalidValueError, 3));
        }
    }
}
