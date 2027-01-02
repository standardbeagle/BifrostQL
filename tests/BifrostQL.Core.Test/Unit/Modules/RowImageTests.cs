using BifrostQL.Core.Modules.History;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

public sealed class RowImageTests
{
    private static readonly HashSet<string> Columns = new(StringComparer.OrdinalIgnoreCase) { "name", "age" };

    [Theory]
    [InlineData("""{"id":1,"name":"ann"}""", true)]
    [InlineData("""{"id":1,"NAME":"ann"}""", true)]
    [InlineData("""{"id":1,"age":0}""", true)]
    [InlineData("""{"id":1,"age":false}""", true)]
    [InlineData("""{"id":1,"name":"","age":null}""", false)]
    [InlineData("""{"id":1,"name":"     "}""", false)]
    [InlineData("""{"id":1,"email":"ann"}""", false)]
    [InlineData("null", false)]
    [InlineData("ann was here", true)]
    [InlineData("""["ann"]""", true)]
    public void HoldsAny_IsTrueForAValueOfAColumn_AndForAnImageItCannotRead(string image, bool holds)
        => RowImage.HoldsAny(image, Columns).Should().Be(holds);

    [Fact]
    public void WhatIsLeftAfterWithout_HoldsNone()
    {
        var rest = RowImage.Without("""{"id":1,"Name":"ann","age":3,"limit":12.50}""", Columns)!;

        rest.Should().Be("""{"id":1,"limit":12.50}""");
        RowImage.HoldsAny(rest, Columns).Should().BeFalse();
    }
}
