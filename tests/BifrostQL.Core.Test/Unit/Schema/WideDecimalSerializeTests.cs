using System.Numerics;
using BifrostQL.Core.Schema;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Schema;

/// <summary>
/// A <c>Decimal</c> output field writes an exact number wider than .NET decimal (the text the
/// cell reader returns for a PostgreSQL <c>numeric</c>, SQL Server <c>decimal(38)</c> or MySQL
/// <c>decimal(65)</c> past 28–29 digits) as that text, digit for digit. Before, the scalar parsed
/// the text as a decimal, which refused a wide integer part and rounded a long fraction.
/// </summary>
public sealed class WideDecimalSerializeTests
{
    [Theory]
    [InlineData("10000000000000000000000000000000000000")]
    [InlineData("-123456789012345678901234567890123456.78")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    // Fits decimal's range, but a decimal rounds it to 28 places.
    [InlineData("0.123456789012345678901234567890123456789")]
    public void Decimal_scalar_writes_wide_text_exactly(string text)
    {
        new ExactDecimalGraphType().Serialize(text).Should().Be(text);
        new AggregateNumberGraphType().Serialize(AggregateNumberGraphType.Coerce(text, "Decimal")).Should().Be(text);
    }

    [Fact]
    public void Decimal_scalar_writes_a_wide_BigInteger_exactly()
        => new ExactDecimalGraphType().Serialize(BigInteger.Pow(10, 40)).Should().Be("1" + new string('0', 40));

    [Theory]
    // Controls: text a decimal holds keeps the old form (scale kept, leading zeros dropped).
    [InlineData("12.50", "12.50")]
    [InlineData("007.50", "7.50")]
    [InlineData("1e3", "1000")]
    public void Decimal_scalar_writes_narrow_text_as_before(string text, string expected)
        => new ExactDecimalGraphType().Serialize(text).Should().Be(expected);

    [Theory]
    // Not a plain number: still refused naming no data.
    [InlineData("N/A")]
    [InlineData("1e400")]
    public void Decimal_scalar_still_refuses_text_that_is_not_a_plain_number(string text)
    {
        var act = () => new ExactDecimalGraphType().Serialize(text);
        act.Should().Throw<Exception>().Which.Message.Should().NotContain(text);
    }
}
