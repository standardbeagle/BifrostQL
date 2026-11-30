using BifrostQL.Core.Utils;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Utils;

/// <summary>
/// .NET 11 changed the double → decimal conversion from "round to 15 significant digits" to the
/// exact binary value, so 19.99 read from a SQLite REAL serialized as
/// 19.989999999999998436805981328. These facts pin the pre-.NET 11 result on every target
/// framework; on net11.0 they fail against a plain <c>(decimal)</c> cast.
/// </summary>
public sealed class DecimalConvertTests
{
    [Theory]
    [InlineData(19.99, "19.99")]
    [InlineData(89.97, "89.97")]
    [InlineData(0.1, "0.1")]
    [InlineData(-1234.5678, "-1234.5678")]
    [InlineData(1e-5, "0.00001")]
    public void FromDouble_KeepsFifteenSignificantDigits(double value, string expected)
    {
        DecimalConvert.FromDouble(value).ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(expected);
    }

    [Fact]
    public void ToDecimal_Double_MatchesFromDouble_AndASumOfDoubles()
    {
        // The aggregate case: SUM over a REAL column comes back as one double.
        DecimalConvert.ToDecimal(19.99 + 29.99 + 39.99).Should().Be(89.97m);
    }

    [Fact]
    public void ToDecimal_Float_KeepsSevenSignificantDigits()
    {
        DecimalConvert.ToDecimal(19.99f).Should().Be(19.99m);
    }

    [Fact]
    public void ToDecimal_NonFloatingTypes_ConvertExactly()
    {
        DecimalConvert.ToDecimal(42L).Should().Be(42m);
        DecimalConvert.ToDecimal(19.99m).Should().Be(19.99m);
        DecimalConvert.ToDecimal("12.5").Should().Be(12.5m);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1e30)]
    public void FromDouble_OutsideDecimalRange_Throws(double value)
    {
        var act = () => DecimalConvert.FromDouble(value);
        act.Should().Throw<OverflowException>();
    }
}
