using System.Text.Json;
using BifrostQL.UI.NativeBridge;
using FluentAssertions;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// `save-file` with `encoding: "base64"` writes a binary file (a chart's PNG).
/// The encoding is read, and the bytes decoded, before the save dialog opens,
/// so a bad request is refused without asking the user for a path.
/// </summary>
public sealed class FileBridgeEncodingTests
{
    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Base64_encoding_is_binary_and_absent_or_null_is_text()
    {
        FileBridgeHandlers.IsBase64(Payload("""{"content":"x","encoding":"base64"}""")).Should().BeTrue();
        FileBridgeHandlers.IsBase64(Payload("""{"content":"x"}""")).Should().BeFalse();
        FileBridgeHandlers.IsBase64(Payload("""{"content":"x","encoding":null}""")).Should().BeFalse();
    }

    [Theory]
    [InlineData("\"utf8\"")]
    [InlineData("\"BASE64\"")]
    [InlineData("1")]
    public void Any_other_encoding_is_refused(string encoding)
    {
        var act = () => FileBridgeHandlers.IsBase64(Payload($$"""{"content":"x","encoding":{{encoding}}}"""));
        act.Should().Throw<ArgumentException>().WithMessage("*'encoding' must be \"base64\"*");
    }

    [Fact]
    public void Base64_content_decodes_to_its_bytes()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF };
        FileBridgeHandlers.DecodeBase64(Convert.ToBase64String(png)).Should().Equal(png);
    }

    [Fact]
    public void Malformed_base64_is_refused_as_a_bad_request()
    {
        var act = () => FileBridgeHandlers.DecodeBase64("not base64!");
        act.Should().Throw<ArgumentException>().WithMessage("save-file content is not valid base64.");
    }
}
