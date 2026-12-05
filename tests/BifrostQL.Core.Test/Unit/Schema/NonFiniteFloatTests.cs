using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Utils;
using FluentAssertions;
using GraphQLParser.AST;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Schema;

/// <summary>
/// A NaN or infinity has no JSON number, so every JSON door spells it as the string
/// <c>"NaN"</c>, <c>"Infinity"</c> or <c>"-Infinity"</c> (<see cref="WireJson"/>), and the GraphQL
/// <c>Float</c> accepts the same strings on input. Before, System.Text.Json refused to write the
/// value at all: a GraphQL read answered an empty body and the other doors an internal error.
/// </summary>
public sealed class NonFiniteFloatTests
{
    [Theory]
    [InlineData(double.NaN, "\"NaN\"")]
    [InlineData(double.PositiveInfinity, "\"Infinity\"")]
    [InlineData(double.NegativeInfinity, "\"-Infinity\"")]
    [InlineData(1.5, "1.5")]
    public void WireJson_writes_each_special_as_its_string_and_a_finite_value_as_a_number(double value, string json)
    {
        JsonSerializer.Serialize(value, WireJson.Options).Should().Be(json);
        JsonSerializer.Serialize<object>(new Dictionary<string, object?> { ["v"] = value }, WireJson.Options).Should().Be($"{{\"v\":{json}}}");
    }

    [Fact]
    public void WireJson_writes_a_single_precision_special_the_same_way()
    {
        JsonSerializer.Serialize<object>(float.NegativeInfinity, WireJson.Options).Should().Be("\"-Infinity\"");
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void Float_accepts_each_spelling_as_a_variable_and_a_literal(string text)
    {
        var scalar = new JsonNumberFloatGraphType();
        WireJson.TryParseNonFinite(text, out var expected).Should().BeTrue();

        scalar.CanParseValue(text).Should().BeTrue();
        scalar.ParseValue(text).Should().Be(expected);
        var literal = new GraphQLStringValue(text);
        scalar.CanParseLiteral(literal).Should().BeTrue();
        scalar.ParseLiteral(literal).Should().Be(expected);
    }

    [Theory]
    [InlineData("nan")]
    [InlineData("INF")]
    [InlineData("1.5")]
    [InlineData("")]
    public void Float_refuses_any_other_string(string text)
    {
        var scalar = new JsonNumberFloatGraphType();

        scalar.CanParseValue(text).Should().BeFalse();
        scalar.CanParseLiteral(new GraphQLStringValue(text)).Should().BeFalse();
        var parse = () => scalar.ParseValue(text);
        parse.Should().Throw<Exception>();
    }

    [Fact]
    public void Float_still_refuses_a_number_too_large_for_a_double()
    {
        var scalar = new JsonNumberFloatGraphType();
        using var doc = JsonDocument.Parse("1e999");

        var parse = () => scalar.ParseValue(doc.RootElement.Clone());
        parse.Should().Throw<Exception>();
    }

    private static IDbTable Table(params (string Name, string Type)[] columns)
    {
        var lookup = columns.ToDictionary(c => c.Name, c => new ColumnDto { ColumnName = c.Name, GraphQlName = c.Name, DataType = c.Type },
            StringComparer.OrdinalIgnoreCase);
        return new DbTable
        {
            TableSchema = "main",
            DbName = "readings",
            GraphQlName = "readings",
            NormalizedName = "readings",
            TableType = "BASE TABLE",
            ColumnLookup = lookup,
            GraphQlLookup = lookup,
        };
    }

    [Fact]
    public void A_write_binds_the_double_a_spelling_names_for_a_float_column_only()
    {
        // The non-GraphQL doors (MCP, RESP) hand a write its JSON string as is: SQLite stored the
        // characters "Infinity" in its REAL column.
        var table = Table(("v", "REAL"), ("d", "double precision"), ("f", "float"), ("label", "TEXT"), ("n", "integer"));
        var data = new Dictionary<string, object?> { ["v"] = "Infinity", ["d"] = "-Infinity", ["f"] = "NaN", ["label"] = "NaN", ["n"] = "NaN" };

        NonFiniteInputDecoder.Decode(table, data);

        data["v"].Should().Be(double.PositiveInfinity);
        data["d"].Should().Be(double.NegativeInfinity);
        data["f"].Should().Be(double.NaN);
        data["label"].Should().Be("NaN", "a text column keeps the text");
        data["n"].Should().Be("NaN", "an integer column has no NaN; the engine refuses the text");
    }
}
