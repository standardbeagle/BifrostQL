using System.Security.Claims;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A write command names a table by the same rule as a read command: a table the caller may
    /// neither read nor write with that command is an unknown table, whatever the rest of the
    /// command looks like. Permission to write without permission to read is enough to write.
    /// </summary>
    public sealed class RespWriteTableAnswerTests
    {
        private static readonly string[] MetadataRules =
        {
            "*.secrets { policy-read-deny: v }",
            "*.drops { policy-actions: update }",
        };

        private static readonly string[] SeedSql =
        {
            "CREATE TABLE secrets (id INTEGER NOT NULL PRIMARY KEY, v VARCHAR(50) NOT NULL)",
            "INSERT INTO secrets (id, v) VALUES (1, 'kept')",
            "CREATE TABLE drops (id INTEGER NOT NULL PRIMARY KEY, v VARCHAR(50) NOT NULL)",
            "INSERT INTO drops (id, v) VALUES (1, 'first')",
            "CREATE TABLE notes (id INTEGER NOT NULL PRIMARY KEY, v VARCHAR(50) NOT NULL)",
            "INSERT INTO notes (id, v) VALUES (1, 'kept')",
        };

        // The same length as "secrets", so the answers compare byte for byte.
        private const string Missing = "missing";

        private static ClaimsPrincipal Caller() =>
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, authenticationType: "resp"));

        private static Task<RespEngineDbHarness> StartAsync(TestEngine engine)
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
            return RespEngineDbHarness.StartAsync(engine, "resp-write-answers", SeedSql, MetadataRules, enableWrites: true);
        }

        private static async Task<string> SendAsync(RespTestClient client, params string[] command)
        {
            await client.SendCommandAsync(command);
            return RespFakes.Text((await client.ReadReplyAsync())!);
        }

        private static string[][] Commands(string table) => new[]
        {
            new[] { "GET", $"{table}:1" },
            new[] { "SET", $"{table}:1", "{\"v\":\"changed\"}" },
            new[] { "SET", $"{table}:1", "{\"nosuch\":1}" },
            new[] { "SET", $"{table}:1", "{\"id\":2}" },
            new[] { "SET", $"{table}:1", "not json" },
            new[] { "SET", $"{table}:1:2", "{\"v\":\"changed\"}" },
            new[] { "SET", $"{table}:abc", "{\"v\":\"changed\"}" },
            new[] { "SET", table, "{\"v\":\"changed\"}" },
            new[] { "HSET", $"{table}:1", "v", "changed" },
            new[] { "HSET", $"{table}:1", "nosuch", "1" },
            new[] { "HSET", $"{table}:1", "id", "2" },
            new[] { "MSET", $"{table}:1", "{\"v\":\"changed\"}" },
            new[] { "MSET", "notes:1", "{\"v\":\"changed\"}", $"{table}:1", "{\"nosuch\":1}" },
            new[] { "DEL", $"{table}:1" },
            new[] { "DEL", $"{table}:1:2" },
            new[] { "DEL", "notes:1", $"{table}:1" },
        };

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        public async Task Every_command_on_a_table_the_caller_may_not_use_answers_unknown_table(TestEngine engine)
        {
            await using var harness = await StartAsync(engine);
            await harness.RunAsync(Caller(), async client =>
            {
                foreach (var (denied, missing) in Commands("secrets").Zip(Commands(Missing)))
                {
                    var answer = await SendAsync(client, denied);
                    answer.Should().Contain("unknown table 'secrets'", string.Join(' ', denied));
                    answer.Should().Be((await SendAsync(client, missing)).Replace(Missing, "secrets"), string.Join(' ', denied));
                }
                (await SendAsync(client, "GET", "notes:1")).Should().Contain("kept", "a refused command writes nothing");
                return true;
            });
        }

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        public async Task A_caller_who_may_update_but_not_read_updates_and_gets_ordinary_shape_errors(TestEngine engine)
        {
            await using var harness = await StartAsync(engine);
            await harness.RunAsync(Caller(), async client =>
            {
                (await SendAsync(client, "HSET", "drops:1", "v", "second")).Should().Contain("1").And.NotContain("ERR");
                (await SendAsync(client, "HSET", "drops:1", "nosuch", "1")).Should().Contain("unknown column 'nosuch'");
                (await SendAsync(client, "GET", "drops:1")).Should().Contain("unknown table 'drops'");
                (await SendAsync(client, "DEL", "drops:1")).Should().Contain("unknown table 'drops'");

                // Control: a table the caller reads and writes still explains a malformed key.
                (await SendAsync(client, "DEL", "notes:1:2")).Should().Contain("segment");
                (await SendAsync(client, "DEL", "notes:1")).Should().Contain("1").And.NotContain("ERR");
                return true;
            });
        }
    }
}
