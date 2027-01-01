using System.Security.Claims;
using System.Text;
using BifrostQL.Server.Resp;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// What a write the database refuses answers, on a real engine: a value its column cannot hold
    /// answers the invalid-value reply and a constraint conflict its own reply, never
    /// <c>ERR internal error</c>, and never the database's text or a table or constraint name.
    /// </summary>
    public sealed class RespWriteFaultReplyTests
    {
        private const string InvalidValue = "ERR a value in the command is not valid for its column";
        private const string Constraint = "ERR the write conflicts with a constraint or with the stored data";

        private static readonly ClaimsPrincipal Writer = new(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "user-writer") }, "resp"));

        private static readonly string[] Seed =
        {
            "CREATE TABLE customers (id INT PRIMARY KEY)",
            "INSERT INTO customers (id) VALUES (1)",
            "CREATE TABLE products (id INT PRIMARY KEY, name VARCHAR(10) NOT NULL, price DECIMAL(10,2) NOT NULL, " +
                "qty INT NOT NULL, made DATE NOT NULL, code VARCHAR(10) NOT NULL UNIQUE, " +
                "customer_id INT NOT NULL REFERENCES customers(id), CONSTRAINT ck_qty CHECK (qty >= 0))",
            "INSERT INTO products (id, name, price, qty, made, code, customer_id) VALUES " +
                "(1, 'tent', 249.00, 1, '2026-01-02', 'a', 1), (2, 'mug', 9.00, 1, '2026-01-02', 'b', 1)",
        };

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        [InlineData(TestEngine.MySql)]
        public async Task A_refused_write_says_why_without_naming_anything(TestEngine engine)
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
            var seed = engine == TestEngine.MySql
                ? Seed.Select(s => s.Replace("INT NOT NULL REFERENCES customers(id)", "INT NOT NULL, FOREIGN KEY (customer_id) REFERENCES customers(id)")).ToArray()
                : Seed;
            await using var harness = await RespEngineDbHarness.StartAsync(engine, "resp write faults", seed, enableWrites: true);

            var cases = new (string Expected, string[] Command)[]
            {
                (InvalidValue, ["SET", "products:1", """{"price":"abc"}"""]),
                (InvalidValue, ["HSET", "products:1", "price", "abc"]),
                (InvalidValue, ["HSET", "products:1", "price", "123456789012.00"]),
                (InvalidValue, ["HSET", "products:1", "qty", "many"]),
                (InvalidValue, ["HSET", "products:1", "qty", "99999999999"]),
                (InvalidValue, ["HSET", "products:1", "made", "not-a-date"]),
                (InvalidValue, ["HSET", "products:1", "name", "far too long a name"]),
                (InvalidValue, ["SET", "products:1", """{"name":null}"""]),
                (Constraint, ["HSET", "products:1", "customer_id", "999"]),
                (Constraint, ["HSET", "products:1", "code", "b"]),
                (Constraint, ["HSET", "products:1", "qty", "-1"]),
                (Constraint, ["DEL", "customers:1"]),
                (InvalidValue, ["MSET", "products:1", """{"qty":2}""", "products:2", """{"price":"abc"}"""]),
                (Constraint, ["MSET", "products:1", """{"qty":2}""", "products:2", """{"customer_id":999}"""]),
            };

            var replies = await harness.RunAsync(Writer, async client =>
            {
                var answers = new List<string>();
                foreach (var (_, command) in cases)
                {
                    await client.SendCommandAsync(command);
                    var reply = await client.ReadReplyAsync();
                    answers.Add($"{string.Join(' ', command)} => {(reply as RespError)?.Message ?? reply?.ToString()}");
                }
                return answers;
            });

            replies.Should().Equal(cases.Select(c => $"{string.Join(' ', c.Command)} => {c.Expected}"));
        }
    }
}
