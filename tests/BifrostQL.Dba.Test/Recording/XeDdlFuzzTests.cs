using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Recording;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// The Extended Events DDL carries no client text (spec 3.3, slice D fuzz): whatever a client
/// sends to <c>dba-recording-start</c> (hostile strings anywhere in the payload, any duration),
/// the DDL is the fixed template with only digits and hex in its variable slots, and ScriptDom
/// parses it as exactly one CREATE EVENT SESSION plus its ALTER ... STATE = START.
/// </summary>
public sealed class XeDdlFuzzTests
{
    private static readonly string[] Hostile =
    [
        "]; DROP TABLE orders; --", "' OR 1=1 --", "\"x\"", "`x`", "\n", "/* */", "N'bifrostui-dba'", "$$;$$", "ø", "%_[]",
    ];

    /// <summary>The DDL with its variable slots (digits, the 8-hex parts of the name) blanked.</summary>
    private static string Shape(string ddl) =>
        Regex.Replace(Regex.Replace(ddl, "bifrostui_rec_[0-9a-f]{8}_[0-9a-f]{24}_[0-9a-f]{8}", "bifrostui_rec_H_O_R"), "[0-9]+", "N");

    private static string RandomString(Random rng)
    {
        if (rng.Next(3) == 0)
            return Hostile[rng.Next(Hostile.Length)];
        var sb = new StringBuilder();
        var len = rng.Next(0, 40);
        for (var i = 0; i < len; i++)
            sb.Append((char)rng.Next(32, 0x2FF));
        return sb.ToString();
    }

    [Theory]
    [Trait("Category", "Fuzz")]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(4242)]
    [InlineData(90210)]
    public void Client_payloads_only_ever_change_digits_and_hex(int seed)
    {
        var rng = new Random(seed);
        var baselines = new Dictionary<bool, string>();
        for (var i = 0; i < 200; i++)
        {
            // A client payload: a random duration and hostile strings in every free-text position.
            var payload = JsonSerializer.Serialize(new
            {
                minDurationMs = rng.Next(0, 60_001),
                databaseScope = rng.Next(2) == 0 ? "current" : "all",
                includeServer = true,
                includeOwn = rng.Next(2) == 0,
                sampleIntervalMs = rng.Next(100, 2001),
            });
            var request = DbaPayload.RecordingStart(JsonDocument.Parse(payload).RootElement);
            var hostileEverywhere = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["minDurationMs"] = request.MinDurationMs,
                [RandomString(rng)] = RandomString(rng),
            });
            // Unknown keys with hostile text are refused outright: they never reach a recorder.
            var refused = () => DbaPayload.RecordingStart(JsonDocument.Parse(hostileEverywhere).RootElement);
            refused.Should().Throw<ArgumentException>();

            var recordingId = Convert.ToHexStringLower(BitConverter.GetBytes(rng.NextInt64()));
            var name = SqlServerXeSql.SessionName(SqlServerXeSql.HostTag(RandomString(rng)), new XeSessionOwner(rng.Next(), (uint)rng.Next(), (uint)rng.Next()), recordingId);
            var ddl = SqlServerXeSql.CreateAndStart(
                name, request.MinDurationMs * 1000, request.AllDatabases ? null : rng.Next(1, 32_767), rng.Next(1, 32_767),
                databaseScoped: false, maxDuration: true);

            ddl.Should().MatchRegex("^[A-Za-z0-9_ ,.()\\[\\]=<>'\\r\\n;-]+$", "only template characters, digits and hex");
            // One fixed shape per scope: only numbers and hex vary inside it.
            var shape = Shape(ddl);
            if (!baselines.TryGetValue(request.AllDatabases, out var baseline))
                baselines[request.AllDatabases] = baseline = shape;
            shape.Should().Be(baseline, "nothing but numbers and hex varies");
            ParsesAsOneSession(ddl);
        }
    }

    [Theory]
    [InlineData("not-hex-at-all")]
    [InlineData("]; DROP")]
    [InlineData("ABCDEF12")]
    public void A_name_that_is_not_hex_is_refused(string recordingId)
    {
        var act = () => SqlServerXeSql.SessionName("0123abcd", XeSessionOwner.Current, recordingId);
        act.Should().Throw<ArgumentException>();
        var drop = () => SqlServerXeSql.Drop("bifrostui_rec_x", databaseScoped: false);
        drop.Should().Throw<ArgumentException>();
        var lockName = () => MySqlHistoryLong.LockName("", recordingId);
        lockName.Should().Throw<ArgumentException>();
        var scope = () => MySqlHistoryLong.LockName(recordingId, "0123456789abcdef");
        scope.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_MySQL_recording_lock_is_built_from_hex_and_its_pattern_matches_only_its_scope()
    {
        MySqlHistoryLong.LockName("", "0123456789abcdef").Should().Be("bifrostui_rec_0123456789abcdef");
        MySqlHistoryLong.LockName("0123abcd", "0123456789abcdef").Should().Be("bifrostui_rec_0123abcd_0123456789abcdef");
        MySqlHistoryLong.LockPattern("").Should().Be(@"bifrostui\_rec\_%");
        MySqlHistoryLong.LockPattern("0123abcd").Should().Be(@"bifrostui\_rec\_0123abcd\_%");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Every_variant_parses_as_one_session_and_its_start(bool databaseScoped, bool maxDuration)
    {
        var ddl = SqlServerXeSql.CreateAndStart("bifrostui_rec_0123abcd_89abcdef", 5000, databaseScoped ? null : 5, 61, databaseScoped, maxDuration);
        ParsesAsOneSession(ddl);
        ddl.Contains("MAX_DURATION = 70 MINUTES", StringComparison.Ordinal).Should().Be(maxDuration);
        ddl.Should().Contain(databaseScoped ? "ON DATABASE" : "ON SERVER");
        ddl.Should().Contain("STARTUP_STATE = OFF");
        ddl.Should().Contain("[sqlserver].[client_app_name], N'bifrostui-dba'");
    }

    /// <summary>
    /// ScriptDom (TSql170Parser) predates SQL Server 2025's MAX_DURATION session option, so the
    /// option is checked against the documented grammar
    /// (<c>MAX_DURATION = { n { SECONDS | MINUTES | HOURS | DAYS } | UNLIMITED }</c>) as exactly one
    /// trailing WITH option, and the rest of the batch is parsed without it.
    /// </summary>
    private const string MaxDurationOption = ", MAX_DURATION = 70 MINUTES);";

    private static void ParsesAsOneSession(string ddl)
    {
        var at = ddl.IndexOf(", MAX_DURATION", StringComparison.Ordinal);
        if (at >= 0)
        {
            ddl.IndexOf("MAX_DURATION", at + 3, StringComparison.Ordinal).Should().Be(-1, "the option appears once");
            ddl.Substring(at, MaxDurationOption.Length).Should().Be(MaxDurationOption, "it is the last WITH option");
            ddl = ddl.Remove(at, MaxDurationOption.Length - 2);
        }
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(ddl), out var errors);
        errors.Should().BeEmpty(string.Join("; ", errors.Select(e => e.Message)));
        var statements = ((TSqlScript)fragment).Batches.SelectMany(b => b.Statements).ToArray();
        statements.Should().HaveCount(2);
        statements[0].Should().BeOfType<CreateEventSessionStatement>();
        statements[1].Should().BeOfType<AlterEventSessionStatement>();
    }
}
