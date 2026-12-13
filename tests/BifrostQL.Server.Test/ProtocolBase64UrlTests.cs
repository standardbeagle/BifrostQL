using System.Security.Cryptography;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The protocol tokens (gRPC, OData, S3, RESP and MCP cursors, LDAP page cookies) decode their
/// parts through <see cref="ProtocolBase64Url.Decode"/>. The BCL decoder ignores a final
/// character's unused bits, so before this rule "AB" decoded to the same byte as "AA" and a
/// test that tampered only a token's last character could hand back the very bytes it was
/// issued with. One text per byte string makes every edit to a token's text a refusal.
/// </summary>
public sealed class ProtocolBase64UrlTests
{
    [Fact]
    public void The_canonical_text_round_trips()
    {
        var mac = RandomNumberGenerator.GetBytes(32);
        ProtocolBase64Url.Decode(ProtocolBase64Url.Encode(mac)).Should().Equal(mac);
        ProtocolBase64Url.Decode(ProtocolBase64Url.Encode([0])).Should().Equal(new byte[] { 0 });
    }

    [Theory]
    [InlineData("AB")]   // one byte: the last character's low four bits are unused
    [InlineData("AAB")]  // two bytes: the low two bits are unused
    [InlineData("AA==")] // padding is never emitted
    [InlineData("+/8")]  // nor the standard alphabet
    public void A_text_the_encoder_never_emits_is_refused(string text)
    {
        var act = () => ProtocolBase64Url.Decode(text);
        act.Should().Throw<FormatException>();
    }

    [Fact]
    public void A_32_byte_mac_with_only_its_unused_bits_changed_is_refused()
    {
        // The exact shape of every token's MAC part: 43 characters, two unused bits at the end.
        var text = ProtocolBase64Url.Encode(new byte[32]);
        text[^1].Should().Be('A');
        var act = () => ProtocolBase64Url.Decode(text[..^1] + "B");
        act.Should().Throw<FormatException>();
    }
}
