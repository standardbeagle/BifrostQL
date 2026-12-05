using System.Security.Claims;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// The shared fingerprint every continuation token and per-caller cache key uses. The per-door
    /// copies it replaced joined sequence elements with "," and values with "=", so distinct
    /// identities could render to the same canonical text.
    /// </summary>
    public sealed class ProtocolIdentityFingerprintTests
    {
        public static TheoryData<IDictionary<string, object?>, IDictionary<string, object?>> DistinctIdentities() => new()
        {
            // A role list ["a","b"] vs ["a,b"]: the old "," join rendered both "[a,b]".
            { Ctx("roles", new[] { "a", "b" }), Ctx("roles", new[] { "a,b" }) },
            // A list vs a string that looks like its rendering.
            { Ctx("roles", new[] { "a", "b" }), Ctx("roles", "[a,b]") },
            // A key containing "=" vs a value containing it.
            { Ctx("a=b", "c"), Ctx("a", "b=c") },
            // A number vs its string form.
            { Ctx("tenant", 1), Ctx("tenant", "1") },
            // Non-string sequences render their elements, never the type name.
            { Ctx("ids", new[] { 1, 2 }), Ctx("ids", new[] { 3 }) },
        };

        [Theory]
        [MemberData(nameof(DistinctIdentities))]
        public void Distinct_identities_get_distinct_fingerprints(
            IDictionary<string, object?> left, IDictionary<string, object?> right)
            => ProtocolIdentityFingerprint.Of(left).Should().NotBe(ProtocolIdentityFingerprint.Of(right));

        [Fact]
        public void Same_identity_in_any_entry_order_gets_the_same_fingerprint_and_opaque_entries_are_ignored()
        {
            var first = new Dictionary<string, object?> { ["sub"] = "u1", ["roles"] = new[] { "x" }, ["user"] = new object() };
            var second = new Dictionary<string, object?> { ["user"] = new object(), ["roles"] = new List<string> { "x" }, ["sub"] = "u1" };

            ProtocolIdentityFingerprint.Of(first).Should().Be(ProtocolIdentityFingerprint.Of(second));
        }

        /// <summary>
        /// One principal presenting two access tokens (a refresh, or a client that mints one per
        /// call) is one identity. The bearer path projects every raw claim into the user context,
        /// the per-issuance ones (exp, iat, nbf, jti) included, so they must not reach the
        /// fingerprint: if they did, a gRPC page token, OData $skiptoken or S3 continuation token
        /// minted under the first token was refused under the second.
        /// </summary>
        [Fact]
        public void One_principal_across_two_token_issuances_keeps_its_fingerprint()
        {
            var first = Projected(Bearer(issuedAt: 1_800_000_000, jti: "a1", role: "doctor"));
            var refreshed = Projected(Bearer(issuedAt: 1_800_000_061, jti: "b2", role: "doctor"));
            first.Should().ContainKey("exp", "the bearer path projects raw claims; the per-issuance ones are what must be ignored");
            first["exp"].Should().NotBeEquivalentTo(refreshed["exp"]);

            ProtocolIdentityFingerprint.Of(first).Should().Be(ProtocolIdentityFingerprint.Of(refreshed));
        }

        [Fact]
        public void A_second_token_with_another_role_or_tenant_is_another_identity()
        {
            var doctor = ProtocolIdentityFingerprint.Of(Projected(Bearer(1_800_000_000, "a1", "doctor")));

            ProtocolIdentityFingerprint.Of(Projected(Bearer(1_800_000_000, "a1", "nurse"))).Should().NotBe(doctor);
            ProtocolIdentityFingerprint.Of(Projected(Bearer(1_800_000_000, "a1", "doctor", tenant: "2"))).Should().NotBe(doctor);
            ProtocolIdentityFingerprint.Of(Projected(Bearer(1_800_000_000, "a1", "doctor", ward: "20"))).Should().NotBe(doctor,
                "a raw claim a row scope can read ({ward_id}) stays part of the identity");
        }

        /// <summary>The principal JwtBearer builds from a token: registered claims keep their JWT names.</summary>
        private static ClaimsPrincipal Bearer(long issuedAt, string jti, string role, string tenant = "1", string ward = "10")
            => new(new ClaimsIdentity(new[]
            {
                new Claim("sub", "dr-house"),
                new Claim(ClaimTypes.NameIdentifier, "dr-house"),
                new Claim(ClaimTypes.Role, role),
                new Claim("bifrost:tenant", tenant),
                new Claim("ward_id", ward),
                new Claim("iat", issuedAt.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim("nbf", issuedAt.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim("exp", (issuedAt + 3600).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim("jti", jti),
                new Claim("iss", "https://idp.example.test"),
                new Claim("aud", "api"),
            }, "Bearer"));

        /// <summary>The production projection every HTTP mount and gRPC call hands the pipeline.</summary>
        private static IDictionary<string, object?> Projected(ClaimsPrincipal principal)
            => new BifrostContext(new DefaultHttpContext { User = principal });

        [Fact]
        public void Anonymous_differs_from_an_empty_context()
            => ProtocolIdentityFingerprint.Of(null).Should().NotBe(ProtocolIdentityFingerprint.Of(new Dictionary<string, object?>()));

        private static IDictionary<string, object?> Ctx(string key, object value)
            => new Dictionary<string, object?> { [key] = value };
    }
}
