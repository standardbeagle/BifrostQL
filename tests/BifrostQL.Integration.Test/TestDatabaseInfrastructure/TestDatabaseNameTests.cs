using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.TestDatabaseInfrastructure;

public sealed class TestDatabaseNameTests
{
    private static readonly string Guid32 = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void New_RoundTripsThroughTheName()
    {
        var created = new DateTime(2026, 12, 4, 13, 5, 59, 123, DateTimeKind.Utc);
        var name = TestDatabaseName.New("Write Scope", created);

        TestDatabaseName.TryParse(name.ToString(), out var parsed).Should().BeTrue();

        parsed.Should().Be(name);
        parsed.CreatedUtc.Should().Be(new DateTime(2026, 12, 4, 13, 5, 59, DateTimeKind.Utc), "the name has second resolution");
        parsed.CreatedUtc.Kind.Should().Be(DateTimeKind.Utc);
        parsed.Host.Should().Be(TestDatabaseName.ThisHost);
        parsed.ProcessId.Should().Be(Environment.ProcessId);
        parsed.Purpose.Should().Be("write_scope");
        name.ToString().Should().StartWith("bft_20261204130559_");
    }

    [Fact]
    public void New_GivesDistinctNames_ForTheSamePurposeInTheSameSecond()
    {
        var now = DateTime.UtcNow;
        var names = Enumerable.Range(0, 50).Select(_ => TestDatabaseName.New("same", now).ToString()).ToList();

        names.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public void LongestName_FitsEveryEngine_AndIsLowercaseAndQuoteSafe(int pid)
    {
        var name = new TestDatabaseName(DateTime.UtcNow, TestDatabaseName.ThisHost, pid, 0xFFFF,
            TestDatabaseName.SanitizePurpose(new string('x', 200))).ToString();

        name.Length.Should().BeLessThanOrEqualTo(TestDatabaseName.MaxLength);
        name.Length.Should().BeLessThanOrEqualTo(63, "Postgres's identifier limit is the tightest of the three");
        name.Should().MatchRegex("^[a-z0-9_]+$");
        TestDatabaseName.TryParse(name, out var parsed).Should().BeTrue();
        parsed.ProcessId.Should().Be(pid);
    }

    [Theory]
    [InlineData("Write-Scope__X", "write_scope_x")]
    [InlineData("  pivot ai  ", "pivot_ai")]
    [InlineData("", "db")]
    [InlineData("!!!", "db")]
    [InlineData("abcdefghij_klmnopqrst_uvwxyz", "abcdefghij_klmnopqrs")]
    [InlineData("abcdefghijklmnopqrs_tuv", "abcdefghijklmnopqrs")]
    public void SanitizePurpose_KeepsOnlyLowercaseLettersDigitsAndSingleUnderscores(string purpose, string expected)
        => TestDatabaseName.SanitizePurpose(purpose).Should().Be(expected);

    [Theory]
    [InlineData("bifrost_ci")]
    [InlineData("postgres")]
    [InlineData("master")]
    [InlineData("bft_")]
    [InlineData("bft_20261204130559_abcdef_123_00ff")]
    [InlineData("BFT_20261204130559_ABCDEF_123_00FF_X")]
    [InlineData("bft_20261304130559_abcdef_123_00ff_x")]
    [InlineData("xbft_20261204130559_abcdef_123_00ff_x")]
    public void TryParse_RefusesAnythingItDidNotProduce(string name)
        => TestDatabaseName.TryParse(name, out _).Should().BeFalse();

    [Theory]
    [InlineData("bifrost_test_" + "0123456789abcdef0123456789abcdef", TestEngine.SqlServer)]
    [InlineData("bifrost_test_" + "0123456789abcdef0123456789abcdef", TestEngine.MySql)]
    [InlineData("bifrost_bulk_" + "0123456789abcdef0123456789abcdef", TestEngine.Postgres)]
    [InlineData("BifrostFullInt_" + "0123456789abcdef0123456789abcdef", TestEngine.SqlServer)]
    [InlineData("bq_pivot_ai_" + "0123456789abcdef0123456789abcdef", TestEngine.SqlServer)]
    // "bifrost_operation_id_concurrency_" + Guid is 65 characters; Postgres kept the first 63.
    [InlineData("bifrost_operation_id_concurrency_" + "0123456789abcdef0123456789abcd", TestEngine.Postgres)]
    public void TryParseLegacy_MatchesTheNamesThePreHelperTestsCreated(string name, TestEngine engine)
        => TestDatabaseName.TryParseLegacy(name, engine).Should().BeTrue();

    [Theory]
    [InlineData("bifrost_ci", TestEngine.Postgres)]
    [InlineData("bifrost_test", TestEngine.Postgres)]
    [InlineData("bifrost_test_0123", TestEngine.Postgres)]
    [InlineData("bifrost_test_" + "0123456789ABCDEF0123456789ABCDEF", TestEngine.SqlServer)]
    [InlineData("someone_else_" + "0123456789abcdef0123456789abcdef", TestEngine.Postgres)]
    [InlineData("bifrost_test_" + "0123456789abcdef0123456789abcdef_x", TestEngine.Postgres)]
    // A truncated Guid is only legacy on Postgres, and only at exactly 63 characters.
    [InlineData("bifrost_operation_id_concurrency_" + "0123456789abcdef0123456789abcd", TestEngine.SqlServer)]
    [InlineData("bifrost_test_" + "0123456789abcdef0123", TestEngine.Postgres)]
    public void TryParseLegacy_RefusesEverythingElse(string name, TestEngine engine)
        => TestDatabaseName.TryParseLegacy(name, engine).Should().BeFalse();

    [Fact]
    public void NewNames_AreNeverMistakenForLegacy()
        => TestDatabaseName.TryParseLegacy(TestDatabaseName.New("test " + Guid32).ToString(), TestEngine.Postgres).Should().BeFalse();
}
