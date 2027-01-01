using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Server.Resp;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// RESP keys whose primary key is a datetime, a datetimeoffset/timestamptz, a
    /// uniqueidentifier/uuid or a decimal, on the engines that hand those back typed. SCAN rendered
    /// each key part with <c>Convert.ToString(value, InvariantCulture)</c>: a datetime became
    /// <c>01/02/2024 03:04:05</c>, which carries the <c>:</c> key separator (so the key SCAN emitted
    /// could not be read back with GET) and drops the fraction of a second (so a cursor resumed at
    /// the whole second and paged the same sub-second keys again). A key SCAN emits must be
    /// readable with GET, MGET, EXISTS and HGET, and SCAN must visit every key exactly once.
    /// </summary>
    public sealed class RespTypedKeyEngineTests
    {
        private static readonly ClaimsPrincipal Caller =
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "reader") }, authenticationType: "resp"));

        public static IEnumerable<object[]> Engines => new[]
        {
            new object[] { TestEngine.SqlServer },
            new object[] { TestEngine.Postgres },
        };

        private static string[] Seed(TestEngine engine)
        {
            var sqlServer = engine == TestEngine.SqlServer;
            var dateTime = sqlServer ? "DATETIME2(7)" : "TIMESTAMP(6)";
            var offset = sqlServer ? "DATETIMEOFFSET(7)" : "TIMESTAMPTZ(6)";
            var guid = sqlServer ? "UNIQUEIDENTIFIER" : "UUID";
            return new[]
            {
                $"CREATE TABLE events (at {dateTime} NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                // Three keys inside one second, then one on the next: a cursor that drops the
                // fraction resumes at 03:04:05 and pages .1/.2/.3 again.
                "INSERT INTO events (at, label) VALUES ('2024-01-02 03:04:05.100', 'e1'), ('2024-01-02 03:04:05.200', 'e2'), " +
                    "('2024-01-02 03:04:05.300', 'e3'), ('2024-01-02 03:04:06', 'e4')",
                $"CREATE TABLE stamps (at {offset} NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                "INSERT INTO stamps (at, label) VALUES ('2024-01-02 03:04:05.100+00:00', 's1'), ('2024-01-02 03:04:05.200+00:00', 's2'), " +
                    "('2024-01-02 03:04:06+00:00', 's3')",
                $"CREATE TABLE things (id {guid} NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                "INSERT INTO things (id, label) VALUES ('8d3c9a5e-1f2b-4c6d-9e8f-0a1b2c3d4e5f', 't1'), ('2a7b8c9d-0e1f-4a2b-8c3d-4e5f6a7b8c9d', 't2')",
                "CREATE TABLE prices (amount DECIMAL(10,2) NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                "INSERT INTO prices (amount, label) VALUES (1.50, 'p1'), (2.00, 'p2'), (10.25, 'p3')",
                // A composite key mixing a datetime and an integer.
                $"CREATE TABLE slots (at {dateTime} NOT NULL, n INT NOT NULL, label VARCHAR(20) NOT NULL, PRIMARY KEY (at, n))",
                "INSERT INTO slots (at, n, label) VALUES ('2024-01-02 03:04:05.100', 1, 'a'), ('2024-01-02 03:04:05.100', 2, 'b'), " +
                    "('2024-01-02 03:04:05.200', 1, 'c')",
            };
        }

        private static async Task<RespValue> SendAsync(RespEngineDbHarness harness, params string[] command) =>
            await harness.RunAsync(Caller, async client =>
            {
                await client.SendCommandAsync(command);
                return await client.ReadReplyAsync() ?? throw new InvalidOperationException("connection closed");
            });

        private static string? Text(RespValue value) => value switch
        {
            RespBulkString { Value: { } bytes } => Encoding.UTF8.GetString(bytes),
            RespSimpleString s => s.Value,
            _ => null,
        };

        /// <summary>SCAN with COUNT 1 to the end, bounded so a cursor that never advances fails instead of hanging.</summary>
        private static async Task<List<string>> ScanAllAsync(RespEngineDbHarness harness, string table)
        {
            var keys = new List<string>();
            // One connection for the whole iteration: a cursor means nothing on another.
            return await harness.RunAsync(Caller, async client =>
            {
                var cursor = RespProtocol.ScanStartCursor;
                for (var page = 0; page < 20; page++)
                {
                    await client.SendCommandAsync(RespProtocol.Scan, cursor, RespProtocol.ScanMatchOption,
                        table + RespProtocol.ScanWildcardSuffix, RespProtocol.ScanCountOption, "1");
                    var reply = await client.ReadReplyAsync() ?? throw new InvalidOperationException("connection closed");
                    reply.Should().BeOfType<RespArray>($"SCAN answers an array, not {reply}");
                    var items = ((RespArray)reply).Items!;
                    cursor = Text(items[0])!;
                    keys.AddRange(((RespArray)items[1]).Items!.Select(i => Text(i)!));
                    if (cursor == RespProtocol.ScanStartCursor)
                        return keys;
                }
                throw new Xunit.Sdk.XunitException($"SCAN of {table} did not finish in 20 pages; keys so far: {string.Join(", ", keys)}");
            });
        }

        private static string Label(string json) =>
            JsonDocument.Parse(json).RootElement.GetProperty("label").GetString()!;

        [Theory]
        [MemberData(nameof(Engines))]
        public async Task Scan_visits_every_typed_key_once_and_each_key_reads_back(TestEngine engine)
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
            await using var db = await RespEngineDbHarness.StartAsync(engine, "resp typed scan", Seed(engine));
            var harness = db;

            var expected = new Dictionary<string, string[]>
            {
                ["events"] = new[] { "e1", "e2", "e3", "e4" },
                ["stamps"] = new[] { "s1", "s2", "s3" },
                ["things"] = new[] { "t2", "t1" }, // uuid order differs per engine; compared as a set
                ["prices"] = new[] { "p1", "p2", "p3" },
                ["slots"] = new[] { "a", "b", "c" },
            };

            foreach (var (table, labels) in expected)
            {
                var keys = await ScanAllAsync(harness, table);
                keys.Should().OnlyHaveUniqueItems($"SCAN of {table} pages each key once");
                keys.Should().HaveCount(labels.Length, $"SCAN of {table} visits every key");

                var read = new List<string>();
                foreach (var key in keys)
                {
                    var get = await SendAsync(harness, RespProtocol.Get, key);
                    var json = Text(get);
                    json.Should().NotBeNull($"GET {key} reads back the row SCAN named (reply: {get})");
                    read.Add(Label(json!));

                    var hget = await SendAsync(harness, RespProtocol.HGet, key, "label");
                    Text(hget).Should().Be(Label(json!), $"HGET {key} label");
                }
                read.Should().BeEquivalentTo(labels, $"the keys SCAN emits for {table} name its rows");

                var mget = (RespArray)await SendAsync(harness, new[] { RespProtocol.MGet }.Concat(keys).ToArray());
                mget.Items!.Select(i => Text(i) is { } j ? Label(j) : null).Should().Equal(read, $"MGET of {table}'s SCAN keys");
                var exists = await SendAsync(harness, new[] { RespProtocol.Exists }.Concat(keys).ToArray());
                exists.Should().BeOfType<RespInteger>().Which.Value.Should().Be(keys.Count);
            }
        }

        // MySQL reports DATETIME(6) as "datetime" and TIMESTAMP(6) as "timestamp", and its driver
        // hands both back as DateTime. Sub-second keys inside one second, a composite datetime
        // key, and a hand-written canonical key, read through SCAN, GET, HGET, MGET and EXISTS.
        [Fact]
        public async Task MySql_datetime_keys_scan_once_each_and_read_back()
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
            await using var harness = await RespEngineDbHarness.StartAsync(TestEngine.MySql, "resp mysql datetime", new[]
            {
                "CREATE TABLE events (at DATETIME(6) NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                "INSERT INTO events (at, label) VALUES ('2024-01-02 03:04:05.100', 'e1'), ('2024-01-02 03:04:05.200', 'e2'), " +
                    "('2024-01-02 03:04:05.300', 'e3'), ('2024-01-02 03:04:06', 'e4')",
                "CREATE TABLE ticks (at TIMESTAMP(6) NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                "INSERT INTO ticks (at, label) VALUES ('2024-01-02 03:04:05.100', 'k1'), ('2024-01-02 03:04:05.200', 'k2'), " +
                    "('2024-01-02 03:04:06', 'k3')",
                "CREATE TABLE slots (at DATETIME(6) NOT NULL, n INT NOT NULL, label VARCHAR(20) NOT NULL, PRIMARY KEY (at, n))",
                "INSERT INTO slots (at, n, label) VALUES ('2024-01-02 03:04:05.100', 1, 'a'), ('2024-01-02 03:04:05.100', 2, 'b'), " +
                    "('2024-01-02 03:04:05.200', 1, 'c')",
            });

            var expected = new Dictionary<string, string[]>
            {
                ["events"] = new[] { "e1", "e2", "e3", "e4" },
                ["ticks"] = new[] { "k1", "k2", "k3" },
                ["slots"] = new[] { "a", "b", "c" },
            };
            foreach (var (table, labels) in expected)
                await AssertScanRoundTripsAsync(harness, table, labels);

            Text(await SendAsync(harness, RespProtocol.HGet, "events:20240102T030405.2", "label")).Should().Be("e2");
            var events = (RespArray)await SendAsync(harness, RespProtocol.MGet,
                "events:20240102T030405.1", "events:20240102T030405.2000000", "events:20240102T030407");
            events.Items!.Select(i => Text(i) is { } j ? Label(j) : null).Should().Equal("e1", "e2", null);
        }

        // A MySQL BIGINT UNSIGNED key above long.MaxValue: the key segment parsed as a long and was
        // refused ("not valid for key segment"), so the row was unreachable through every read
        // command and through SCAN's own keys.
        [Fact]
        public async Task MySql_bigint_unsigned_key_above_long_max_reads_back()
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
            await using var harness = await RespEngineDbHarness.StartAsync(TestEngine.MySql, "resp mysql unsigned", new[]
            {
                "CREATE TABLE big (k BIGINT UNSIGNED NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                "INSERT INTO big (k, label) VALUES (0, 'zero'), (9223372036854775808, 'past'), (18446744073709551615, 'max')",
            });

            var max = Text(await SendAsync(harness, RespProtocol.Get, "big:18446744073709551615"));
            max.Should().NotBeNull("GET of the largest unsigned key reads its row");
            Label(max!).Should().Be("max");
            Text(await SendAsync(harness, RespProtocol.HGet, "big:9223372036854775808", "label")).Should().Be("past");
            var mget = (RespArray)await SendAsync(harness, RespProtocol.MGet, "big:0", "big:18446744073709551615", "big:18446744073709551614");
            mget.Items!.Select(i => Text(i) is { } j ? Label(j) : null).Should().Equal("zero", "max", null);
            await AssertScanRoundTripsAsync(harness, "big", new[] { "zero", "past", "max" });
        }

        private static async Task AssertScanRoundTripsAsync(RespEngineDbHarness harness, string table, string[] labels)
        {
            var keys = await ScanAllAsync(harness, table);
            keys.Should().OnlyHaveUniqueItems($"SCAN of {table} pages each key once");
            keys.Should().HaveCount(labels.Length, $"SCAN of {table} visits every key");

            var read = new List<string>();
            foreach (var key in keys)
            {
                var json = Text(await SendAsync(harness, RespProtocol.Get, key));
                json.Should().NotBeNull($"GET {key} reads back the row SCAN named");
                read.Add(Label(json!));
                Text(await SendAsync(harness, RespProtocol.HGet, key, "label")).Should().Be(Label(json!), $"HGET {key} label");
            }
            read.Should().BeEquivalentTo(labels, $"the keys SCAN emits for {table} name its rows");

            var mget = (RespArray)await SendAsync(harness, new[] { RespProtocol.MGet }.Concat(keys).ToArray());
            mget.Items!.Select(i => Text(i) is { } j ? Label(j) : null).Should().Equal(read, $"MGET of {table}'s SCAN keys");
            var exists = await SendAsync(harness, new[] { RespProtocol.Exists }.Concat(keys).ToArray());
            exists.Should().BeOfType<RespInteger>().Which.Value.Should().Be(keys.Count);
        }

        // Item 2: a key spelled differently from the stored value but equal to the engine (a GUID
        // in upper case) reads the same row through GET, MGET, EXISTS and HGET. MGET/EXISTS batch,
        // so this pins that the batch path agrees with the single-key path for these types.
        [Theory]
        [MemberData(nameof(Engines))]
        public async Task A_key_the_engine_equates_reads_alike_on_every_read_command(TestEngine engine)
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
            await using var db = await RespEngineDbHarness.StartAsync(engine, "resp typed equate", Seed(engine));
            var harness = db;

            var keys = new[]
            {
                "things:8D3C9A5E-1F2B-4C6D-9E8F-0A1B2C3D4E5F",
                "things:2a7b8c9d-0e1f-4a2b-8c3d-4e5f6a7b8c9d",
                "things:00000000-0000-0000-0000-000000000001",
                "prices:1.5",
                "prices:2",
                "prices:3.00",
            };
            var singles = new List<string?>();
            foreach (var key in keys)
                singles.Add(Text(await SendAsync(harness, RespProtocol.Get, key)) is { } j ? Label(j) : null);
            singles.Should().Equal("t1", "t2", null, "p1", "p2", null);

            var mget = (RespArray)await SendAsync(harness, new[] { RespProtocol.MGet }.Concat(keys).ToArray());
            mget.Items!.Select(i => Text(i) is { } j ? Label(j) : null).Should().Equal(singles);
            var exists = await SendAsync(harness, new[] { RespProtocol.Exists }.Concat(keys).ToArray());
            exists.Should().BeOfType<RespInteger>().Which.Value.Should().Be(4);
            Text(await SendAsync(harness, RespProtocol.HGet, keys[0], "label")).Should().Be("t1");

            // A datetime key in the canonical form SCAN emits, written by hand.
            Text(await SendAsync(harness, RespProtocol.HGet, "events:20240102T030405.2000000", "label")).Should().Be("e2");
            var events = (RespArray)await SendAsync(harness, RespProtocol.MGet,
                "events:20240102T030405.1", "events:20240102T030405.2000000", "events:20240102T030407");
            events.Items!.Select(i => Text(i) is { } j ? Label(j) : null).Should().Equal("e1", "e2", null);
        }
    }
}
