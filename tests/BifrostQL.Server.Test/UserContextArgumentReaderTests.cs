using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Server.Grpc;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>user-context-function-args</c> values as the step reads them: a cookie, a header and a claim
/// arrive as text, a repeated or JSON-array claim joined with spaces, a JSON-object claim as its
/// keys, a missing or over-long value as NULL, and gRPC (and every carrier without a request)
/// passes NULL for cookies and headers. The call itself runs in
/// <c>UserContextFunctionArgsIntegrationTests</c> (PostgreSQL).
/// </summary>
public sealed class UserContextArgumentReaderTests
{
    private static IReadOnlyList<UserContextArgument> Args(string raw) => UserContextFunctionConfig.ParseArguments(raw);

    private static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    private static DefaultHttpContext Request(string? cookie = null, string? header = null)
    {
        var context = new DefaultHttpContext();
        if (cookie is not null)
            context.Request.Headers.Cookie = "five_account=" + cookie + "; other=x";
        if (header is not null)
            context.Request.Headers["X-Five-Account"] = header;
        return context;
    }

    [Fact]
    public void Cookie_Header_AndAMultiValuedClaim_ArriveAsText()
    {
        var principal = Principal(new Claim("amr", "pwd"), new Claim("amr", "otp"));

        var values = UserContextArgumentReader.Read(
            Args("cookie:five_account, header:X-Five-Account, claim:amr"), Request("acct-b", "acct-api"), principal,
            NullLogger.Instance);

        values.Should().Equal("acct-b", "acct-api", "pwd otp");
    }

    [Fact]
    public void AJsonArrayClaim_IsJoinedWithSpaces_AndAJsonObjectClaim_IsItsKeys()
    {
        var principal = Principal(
            new Claim("scope", "[\"five:read\",\"five:write\"]", "JSON_ARRAY"),
            new Claim("organization", "{\"acme\":{\"id\":\"1\"},\"beta\":{}}", "JSON"));

        UserContextArgumentReader.Read(Args("claim:scope, claim:organization"), Request(), principal, null)
            .Should().Equal("five:read five:write", "acme beta");
    }

    [Fact]
    public void AClaimMappedInbound_IsReadUnderItsRawName()
    {
        // The JWT bearer handler maps `amr` to a URI unless inbound mapping is off.
        var mapped = Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler.DefaultInboundClaimTypeMap["amr"];
        UserContextArgumentReader.Read(Args("claim:amr"), Request(), Principal(new Claim(mapped, "hwk")), null)
            .Should().Equal("hwk");
    }

    [Fact]
    public void AMissingCookie_AndAMissingClaim_AreNull()
        => UserContextArgumentReader.Read(Args("cookie:five_account, claim:identity_provider"), Request(), Principal(), null)
            .Should().Equal(new string?[] { null, null });

    [Fact]
    public void AValueOver256Characters_IsNull()
    {
        var values = UserContextArgumentReader.Read(
            Args("header:X-Five-Account, cookie:five_account"), Request(new string('c', 256), new string('h', 300)),
            Principal(), NullLogger.Instance);

        values[0].Should().BeNull("a 300-character header is not passed");
        values[1].Should().HaveLength(256, "256 characters is the limit, not over it");
    }

    [Fact]
    public void AFrontDoorWithoutRequestSelectors_PassesNullForCookiesAndHeaders_ButStillTheClaims()
    {
        var context = Request("acct-b", "acct-api");
        UserContextArgumentReader.SuppressRequestSelectors(context);

        UserContextArgumentReader.Read(
                Args("cookie:five_account, header:X-Five-Account, claim:amr"), context, Principal(new Claim("amr", "pwd")), null)
            .Should().Equal(null, null, "pwd");
    }

    [Fact]
    public async Task AGrpcCall_PassesNullForCookiesAndHeaders()
    {
        var context = Request("acct-b", "acct-api");
        context.User = Principal(new Claim(ClaimTypes.NameIdentifier, "google|42"));
        var factory = new CapturingFactory();

        await GrpcIdentityGate.ResolveIdentityAsync(context, factory, NullLogger.Instance);

        factory.Seen.Should().BeSameAs(context);
        UserContextArgumentReader.Read(Args("cookie:five_account, header:X-Five-Account"), factory.Seen!, context.User, null)
            .Should().Equal(new string?[] { null, null }, "gRPC metadata is not a request selector");
    }

    [Fact]
    public void ClaimTypes_CarryEachClaimArgument_WithItsInboundAlias()
    {
        var types = UserContextArgumentReader.ClaimTypes(Args("cookie:five_account, claim:amr, claim:organization"));
        types.Should().Contain(new[] { "amr", "organization",
            Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler.DefaultInboundClaimTypeMap["amr"] });
        types.Should().NotContain("five_account");
    }

    private sealed class CapturingFactory : IBifrostAuthContextFactory
    {
        public HttpContext? Seen { get; private set; }

        public IDictionary<string, object?> CreateUserContext(HttpContext context)
        {
            Seen = context;
            return new Dictionary<string, object?> { ["user_id"] = "google|42" };
        }
    }
}
