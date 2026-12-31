using System.Text.Json;
using BifrostQL.UI.NativeBridge;
using FluentAssertions;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// A bridge payload of the wrong shape is answered in plain words that name the property, not with
/// the serializer's message and its .NET type names; and it is always answered.
/// </summary>
public sealed class BridgePayloadRefusalTests
{
    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Theory]
    [InlineData("""{"tables":5,"columns":[],"joins":[]}""", "'tables' must be a list.")]
    [InlineData("""{"tables":[{"table":1}],"columns":[],"joins":[]}""", "'tables[0].table' must be a string.")]
    [InlineData("""{"tables":[],"columns":[{"show":"yes"}],"joins":[]}""", "'columns[0].show' must be true or false.")]
    [InlineData("""{"tables":[],"columns":[],"joins":[],"rowLimit":"all"}""", "'rowLimit' must be a whole number.")]
    [InlineData("""{"tables":[],"columns":[],"joins":[],"filter":{"criterion":[]}}""", "'filter.criterion' must be an object.")]
    public async Task A_query_builder_spec_of_the_wrong_shape_names_the_property(string payload, string expected)
    {
        var dispatcher = new BridgeDispatcher(_ => { });
        dispatcher.Register("build-sql", (value, _) => Task.FromResult<object?>(VisualQueryBridge.Parse(value)));

        var (_, _, error) = await dispatcher.InvokeAsync("build-sql", Json(payload), CancellationToken.None);

        error!.Message.Should().Be(expected);
        error.ClientCaused.Should().BeTrue();
    }

    [Fact]
    public async Task A_handler_that_fails_on_JSON_still_answers_the_webview()
    {
        var sent = new List<string>();
        var dispatcher = new BridgeDispatcher(sent.Add);
        dispatcher.Register("read", (_, _) => throw new JsonException("unreadable"));

        await dispatcher.DispatchAsync("""{"id":"1","kind":"read"}""");

        sent.Should().ContainSingle().Which.Should().Contain("unreadable");
    }
}
