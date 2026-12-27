using Xunit.Sdk;

namespace BifrostQL.Core.Test.Unit.Utils;

/// <summary>
/// The judge of the declarative tests, judged: for every kind of value a passing expectation is made
/// wrong in one place, and it must fail and name that place.
/// </summary>
public sealed class FactsTests
{
    private enum Colour { Red, Blue }

    /// <summary>A value, and one that must not pass for it.</summary>
    public static TheoryData<object?, object?> Different => new()
    {
        { "a", "A" }, { "a", "a " }, { "", null }, { "1", 1 }, { "null", null }, { "a\nb", "a b" },
        { 1, 2 }, { 1, 1L }, { 1L, 1m }, { 1.0m, 1.00m }, { 1d, 1m }, { 0.1d, 0.1d + 1e-17 + 1e-16 },
        { true, false }, { false, null }, { Colour.Red, Colour.Blue },
        { new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTime(2026, 1, 2, 3, 4, 5) },
        { new DateTimeOffset(2026, 1, 2, 3, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.FromHours(1)) },
        { Guid.Empty, Guid.Empty.ToString() }, { new byte[] { 1, 2 }, new byte[] { 2, 1 } },
        { Array.Empty<int>(), null }, { new[] { 1, 2 }, new[] { 2, 1 } }, { new[] { 1 }, new[] { 1, 1 } },
        { new Dictionary<string, object?> { ["a"] = 1 }, new Dictionary<string, object?> { ["a"] = null } },
        { new Dictionary<string, object?> { ["a"] = 1 }, new Dictionary<string, object?>() },
    };

    [Theory]
    [MemberData(nameof(Different))]
    public void A_value_passes_for_itself_and_for_no_other(object? value, object? other)
    {
        var facts = new Facts();
        facts.Add("before", 1);
        facts.Add("value", value);

        facts.Verify($"before = 1\nvalue = {Facts.Show(value)}");
        var failure = Assert.Throws<XunitException>(() => facts.Verify($"before = 1\nvalue = {Facts.Show(other)}"));

        Assert.Contains("1 difference(s)", failure.Message);
        Assert.Contains($"value: expected {Facts.Show(other)}, observed {Facts.Show(value)}", failure.Message);
    }

    [Fact]
    public void Every_difference_is_reported_at_once()
    {
        var facts = new Facts();
        facts.AddText("reply", "-ERR no such table");
        facts.Add("rows", 2);
        facts.Add("extra", "x");

        facts.Verify("reply ~ no such\nrows = 2\nextra = \"x\"");
        var failure = Assert.Throws<XunitException>(() => facts.Verify("reply ~ No such\nrows = 3\nmissing = 1"));

        Assert.Equal("""
            4 difference(s):
              reply: expected a part No such, observed -ERR no such table
              rows: expected 3, observed 2
              missing: expected 1, observed nothing
              extra: not expected, observed "x"
            """, failure.Message, ignoreLineEndingDifferences: true);
    }

    [Fact]
    public void Only_changed_rows_are_facts()
    {
        var before = Rows(("t(1)", "a", 1), ("t(2)", "a", 1), ("t(3)", "a", 1));
        var after = Rows(("t(1)", "a", 1), ("t(2)", "a", 2), ("t(4)", "a", 1));

        var facts = new Facts();
        facts.AddChanges(before, after);
        facts.Verify("t(2).a = 2\nt(3) = gone\nt(4) = new {a: 1}");

        var unchanged = new Facts();
        unchanged.Add("reply", 1);
        unchanged.AddChanges(before, before);
        unchanged.Verify("reply = 1");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n ")]
    [InlineData("value")]
    [InlineData("value 1")]
    [InlineData("value = ")]
    [InlineData("value ~ ")]
    [InlineData("value = 1\nvalue = 1")]
    public void An_expectation_that_compares_nothing_or_cannot_be_read_is_the_tests_fault(string expected)
    {
        var facts = new Facts();
        facts.Add("value", 1);
        Assert.Throws<TestFaultException>(() => facts.Verify(expected));
    }

    [Fact]
    public void What_cannot_be_observed_faithfully_is_the_tests_fault()
    {
        var facts = new Facts();
        facts.Add("value", 1);
        Assert.Throws<TestFaultException>(() => facts.Add("value", 1));
        Assert.Throws<TestFaultException>(() => facts.Add("two words", 1));
        Assert.Throws<TestFaultException>(() => facts.AddText("text", "two\nlines"));
        Assert.Throws<TestFaultException>(() => facts.AddText("text", "padded "));
        Assert.Throws<TestFaultException>(() => facts.Add("object", new object()));
    }

    private static Dictionary<string, IReadOnlyDictionary<string, object?>> Rows(params (string Key, string Column, object? Value)[] rows) =>
        rows.ToDictionary(r => r.Key, r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { [r.Column] = r.Value });
}
