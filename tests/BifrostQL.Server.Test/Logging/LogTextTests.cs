using BifrostQL.Server.Logging;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Logging;

/// <summary>
/// LogText.Escape is the one "client text to log-safe text" helper: control characters and
/// the Unicode line separators come out as \uXXXX, long text is cut with a marker, null reads
/// (null).
/// </summary>
public sealed class LogTextTests
{
    [Theory]
    [InlineData("a\r\nb", "a\\u000d\\u000ab")]
    [InlineData("tab\there", "tab\\u0009here")]
    [InlineData("esc\u001b[31m", "esc\\u001b[31m")]
    [InlineData("nel\u0085x", "nel\\u0085x")]
    [InlineData("ls\u2028ps\u2029", "ls\\u2028ps\\u2029")]
    [InlineData("plain text, \"quoted\" and C:\\path", "plain text, \"quoted\" and C:\\path")]
    [InlineData("", "")]
    public void Control_characters_are_escaped_and_the_rest_is_kept(string input, string expected)
    {
        LogText.Escape(input).Should().Be(expected);
    }

    [Fact]
    public void Null_reads_null_in_parentheses()
    {
        LogText.Escape(null).Should().Be("(null)");
    }

    [Fact]
    public void Text_past_the_cap_is_cut_with_a_count_of_what_was_dropped()
    {
        var input = new string('x', LogText.MaxLength + 50);

        LogText.Escape(input).Should().Be(new string('x', LogText.MaxLength) + "…(+50 chars)");
    }

    [Fact]
    public void Text_at_the_cap_is_kept_whole()
    {
        var input = new string('x', LogText.MaxLength);

        LogText.Escape(input).Should().Be(input);
    }

    [Fact]
    public void The_cut_never_splits_a_surrogate_pair()
    {
        var input = new string('x', LogText.MaxLength - 1) + "\U0001F600" + "tail";

        var escaped = LogText.Escape(input);

        escaped.Should().Be(new string('x', LogText.MaxLength - 1) + "…(+6 chars)");
    }

    [Fact]
    public void Control_characters_past_the_cap_are_dropped_not_kept_raw()
    {
        var input = new string('x', LogText.MaxLength) + "\r\nforged";

        LogText.Escape(input).Should().NotContain("\r").And.NotContain("\n");
    }
}
