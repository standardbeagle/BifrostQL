using System.Text;
using BifrostQL.Server.Hooks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BifrostQL.Server.Test.Hooks
{
    /// <summary>
    /// The three signature schemes of inbound hooks, verified over raw body bytes: a correct
    /// signature passes; a tampered body, a wrong secret, a stale (or future) timestamp, a missing
    /// header and a malformed one fail; a rotated secret list accepts either secret.
    /// </summary>
    public sealed class HookSignatureTests
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_765_000_000);
        private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"id\":\"evt_1\",\"amount\":400}");

        private static HookSignatureSettings Settings(HookSignatureScheme scheme, params string[] secrets)
            => new(scheme, scheme == HookSignatureScheme.SlackV0 ? HookSignature.SlackSignatureHeader : "X-Signature",
                secrets, 300);

        private static HeaderDictionary Headers(params (string, string)[] pairs)
        {
            var headers = new HeaderDictionary();
            foreach (var (k, v) in pairs)
                headers[k] = v;
            return headers;
        }

        private static HeaderDictionary SignedHeaders(HookSignatureScheme scheme, string secret, byte[] body, long t)
            => scheme switch
            {
                HookSignatureScheme.HmacSha256 => Headers(("X-Signature", "sha256=" + HookSignature.Hex(secret, null, body))),
                HookSignatureScheme.TimestampedHmacSha256 => Headers(("X-Signature", HookSignature.SignTimestamped(secret, t, body))),
                _ => Headers(
                    (HookSignature.SlackSignatureHeader, "v0=" + HookSignature.Hex(secret, $"v0:{t}:", body)),
                    (HookSignature.SlackTimestampHeader, t.ToString())),
            };

        // Scheme names, not the internal enum: a public theory cannot take an internal parameter type.
        public static TheoryData<string> Schemes => new()
        {
            nameof(HookSignatureScheme.HmacSha256),
            nameof(HookSignatureScheme.TimestampedHmacSha256),
            nameof(HookSignatureScheme.SlackV0),
        };

        private static HookSignatureScheme Parse(string name) => Enum.Parse<HookSignatureScheme>(name);

        [Theory]
        [MemberData(nameof(Schemes))]
        public void A_correct_signature_passes(string schemeName)
        {
            var scheme = Parse(schemeName);
            var headers = SignedHeaders(scheme, "s3cret", Body, Now.ToUnixTimeSeconds());
            HookSignature.Verify(Settings(scheme, "s3cret"), headers, Body, Now).Should().Be(HookSignatureFailure.None);
        }

        [Theory]
        [MemberData(nameof(Schemes))]
        public void A_tampered_body_fails(string schemeName)
        {
            var scheme = Parse(schemeName);
            var headers = SignedHeaders(scheme, "s3cret", Body, Now.ToUnixTimeSeconds());
            var tampered = Encoding.UTF8.GetBytes("{\"id\":\"evt_1\",\"amount\":900}");
            HookSignature.Verify(Settings(scheme, "s3cret"), headers, tampered, Now).Should().Be(HookSignatureFailure.Mismatch);
        }

        [Theory]
        [MemberData(nameof(Schemes))]
        public void A_wrong_secret_fails(string schemeName)
        {
            var scheme = Parse(schemeName);
            var headers = SignedHeaders(scheme, "not-the-secret", Body, Now.ToUnixTimeSeconds());
            HookSignature.Verify(Settings(scheme, "s3cret"), headers, Body, Now).Should().Be(HookSignatureFailure.Mismatch);
        }

        [Theory]
        [MemberData(nameof(Schemes))]
        public void A_missing_header_fails(string schemeName)
        {
            var scheme = Parse(schemeName);
            HookSignature.Verify(Settings(scheme, "s3cret"), Headers(), Body, Now).Should().Be(HookSignatureFailure.MissingHeader);
        }

        [Theory]
        [MemberData(nameof(Schemes))]
        public void A_rotated_secret_list_accepts_either_secret(string schemeName)
        {
            var scheme = Parse(schemeName);
            var settings = Settings(scheme, "old-secret", "new-secret");
            foreach (var secret in new[] { "old-secret", "new-secret" })
                HookSignature.Verify(settings, SignedHeaders(scheme, secret, Body, Now.ToUnixTimeSeconds()), Body, Now)
                    .Should().Be(HookSignatureFailure.None, $"{secret} is in the list");
            HookSignature.Verify(settings, SignedHeaders(scheme, "third", Body, Now.ToUnixTimeSeconds()), Body, Now)
                .Should().Be(HookSignatureFailure.Mismatch, "a secret not in the list is refused");
        }

        [Theory]
        [InlineData(nameof(HookSignatureScheme.TimestampedHmacSha256))]
        [InlineData(nameof(HookSignatureScheme.SlackV0))]
        public void A_timestamp_outside_the_tolerance_fails_either_way(string schemeName)
        {
            var scheme = Parse(schemeName);
            var settings = Settings(scheme, "s3cret");
            var now = Now.ToUnixTimeSeconds();
            HookSignature.Verify(settings, SignedHeaders(scheme, "s3cret", Body, now - 300), Body, Now)
                .Should().Be(HookSignatureFailure.None, "300 s old is at the edge of the tolerance");
            HookSignature.Verify(settings, SignedHeaders(scheme, "s3cret", Body, now - 301), Body, Now)
                .Should().Be(HookSignatureFailure.Stale, "a replay of an old delivery is refused");
            HookSignature.Verify(settings, SignedHeaders(scheme, "s3cret", Body, now + 301), Body, Now)
                .Should().Be(HookSignatureFailure.Stale, "a timestamp from the future is refused too");
        }

        [Fact]
        public void A_timestamped_header_tries_every_v1_and_refuses_two_timestamps()
        {
            var settings = Settings(HookSignatureScheme.TimestampedHmacSha256, "s3cret");
            var t = Now.ToUnixTimeSeconds();
            var good = HookSignature.Hex("s3cret", $"{t}.", Body);
            var bad = new string('0', 64);
            HookSignature.Verify(settings, Headers(("X-Signature", $"t={t},v1={bad},v1={good}")), Body, Now)
                .Should().Be(HookSignatureFailure.None, "any v1 matching is enough (a provider rolling its secret sends two)");
            HookSignature.Verify(settings, Headers(("X-Signature", $"t={t},t={t - 1000},v1={good}")), Body, Now)
                .Should().Be(HookSignatureFailure.Malformed);
            HookSignature.Verify(settings, Headers(("X-Signature", $"v1={good}")), Body, Now)
                .Should().Be(HookSignatureFailure.Malformed, "no timestamp, nothing to check freshness against");
        }

        [Fact]
        public void Plain_hmac_accepts_hex_and_base64_and_refuses_garbage()
        {
            var settings = Settings(HookSignatureScheme.HmacSha256, "s3cret");
            var hex = HookSignature.Hex("s3cret", null, Body);
            var base64 = Convert.ToBase64String(Convert.FromHexString(hex));
            HookSignature.Verify(settings, Headers(("X-Signature", hex)), Body, Now).Should().Be(HookSignatureFailure.None);
            HookSignature.Verify(settings, Headers(("X-Signature", hex.ToUpperInvariant())), Body, Now).Should().Be(HookSignatureFailure.None);
            HookSignature.Verify(settings, Headers(("X-Signature", base64)), Body, Now).Should().Be(HookSignatureFailure.None);
            HookSignature.Verify(settings, Headers(("X-Signature", "sha256=zz")), Body, Now).Should().Be(HookSignatureFailure.Malformed);
            HookSignature.Verify(settings, Headers(("X-Signature", hex[..62])), Body, Now).Should().NotBe(HookSignatureFailure.None);
        }

        [Fact]
        public void Slack_needs_its_timestamp_header()
        {
            var settings = Settings(HookSignatureScheme.SlackV0, "s3cret");
            var t = Now.ToUnixTimeSeconds();
            var headers = Headers((HookSignature.SlackSignatureHeader, "v0=" + HookSignature.Hex("s3cret", $"v0:{t}:", Body)));
            HookSignature.Verify(settings, headers, Body, Now).Should().Be(HookSignatureFailure.MissingHeader);
        }
    }
}
