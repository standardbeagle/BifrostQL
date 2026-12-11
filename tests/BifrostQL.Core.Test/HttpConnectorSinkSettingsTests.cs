using System.Net;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Connectors;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// X-90's configuration and its outbound fences, which need no database: the <c>Cdc:Http</c> and
/// <c>Connectors</c> parsers refuse what the sink could not run safely, a request path cannot leave
/// its provider's base address, an absolute URL cannot reach a private address, and a
/// <c>Retry-After</c> lengthens the dispatcher's back-off. The sink itself runs end to end in
/// <c>HttpConnectorSinkTests</c> (PostgreSQL).
/// </summary>
public sealed class HttpConnectorSinkSettingsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void HttpSection_Absent_IsOff()
        => HttpSinkSettings.FromConfiguration(Config()).Should().BeNull();

    [Fact]
    public void HttpSection_Defaults()
    {
        var settings = HttpSinkSettings.FromConfiguration(Config(("Cdc:Http:ResultFunction", "public.http_result")))!;
        settings.AggregatePrefix.Should().Be("http.");
        settings.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        settings.AllowPrivateNetworks.Should().BeFalse();
        settings.AllowLoopbackUrls.Should().BeFalse("only the host's Development environment turns it on");
        settings.WithLoopbackUrls().AllowLoopbackUrls.Should().BeTrue();
    }

    [Theory]
    [InlineData("Cdc:Http:ResultFunction", "http_result", "ResultFunction")]
    [InlineData("Cdc:Http:ResultFunction", "public.http_result(x)", "ResultFunction")]
    [InlineData("Cdc:Http:AggregatePrefix", " ", "AggregatePrefix")]
    [InlineData("Cdc:Http:TimeoutSeconds", "0", "TimeoutSeconds")]
    [InlineData("Cdc:Http:AllowedHosts", "https://x.example", "AllowedHosts")]
    public void HttpSection_Malformed_IsRefused(string key, string value, string named)
    {
        var values = new List<(string, string)> { ("Cdc:Http:ResultFunction", "public.http_result") };
        values.RemoveAll(v => v.Item1 == key);
        values.Add((key, value));
        var act = () => HttpSinkSettings.FromConfiguration(Config(values.ToArray()));
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{named}*");
    }

    [Theory]
    [InlineData("hooks.example.com", "hooks.example.com", true)]
    [InlineData("*.example.com", "a.b.example.com", true)]
    [InlineData("*.example.com", "example.com", false)]
    [InlineData("*.example.com", "evilexample.com", false)]
    [InlineData("hooks.example.com", "hooks.example.com.evil", false)]
    public void AllowedHosts_Match(string allowed, string host, bool expected)
        => HttpSinkSettings.FromConfiguration(Config(("Cdc:Http:ResultFunction", "public.r"), ("Cdc:Http:AllowedHosts", allowed)))!
            .IsHostAllowed(host).Should().Be(expected);

    [Theory]
    [InlineData("BaseUrl", "http://api.example", "https")]
    [InlineData("BaseUrl", "https://user:pw@api.example", "credentials")]
    [InlineData("Auth", "magic", "Auth")]
    public void Provider_Malformed_IsRefused(string key, string value, string named)
    {
        var values = new Dictionary<string, string> { ["BaseUrl"] = "https://api.example", ["Auth"] = "none" };
        values[key] = value;
        var act = () => ConnectorSettings.FromConfiguration(Config(values.Select(v => ("Connectors:Providers:p:" + v.Key, v.Value)).ToArray()));
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{named}*");
    }

    [Theory]
    [InlineData("oauth2", "TokenUrl, ClientId and ClientSecret")]
    [InlineData("platform-bearer", "ApiKey")]
    [InlineData("client-credentials", "TokenUrl or TokenPath")]
    public void Provider_AModeMissingWhatItNeeds_IsRefused_WithoutPrintingASecret(string auth, string needs)
    {
        var act = () => ConnectorSettings.FromConfiguration(Config(
            ("Connectors:Providers:p:BaseUrl", "https://api.example"), ("Connectors:Providers:p:Auth", auth),
            ("Connectors:Providers:p:ClientSecret", "s3cret-value")));
        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(needs).And.NotContain("s3cret-value");
    }

    [Fact]
    public void Provider_PlainHttpOnLoopback_IsAllowed_AndToStringNamesNoSecret()
    {
        var provider = ConnectorSettings.FromConfiguration(Config(
            ("Connectors:Providers:local:BaseUrl", "http://127.0.0.1:5005/api"), ("Connectors:Providers:local:Auth", "platform-bearer"),
            ("Connectors:Providers:local:ApiKey", "sk_live_secret")))!.Providers["local"];
        provider.ToString().Should().Be("local");
    }

    [Fact]
    public void Provider_SharesTheConnectFlowsShape_ClientUnderOAuth_AndNoBaseUrlForAConnectOnlyProvider()
    {
        var settings = ConnectorSettings.FromConfiguration(Config(
            ("Connectors:Providers:google_calendar:BaseUrl", "https://www.googleapis.com/calendar/v3"),
            ("Connectors:Providers:google_calendar:Auth", "oauth2"),
            ("Connectors:Providers:google_calendar:OAuth:AuthorizeUrl", "https://accounts.example/o/oauth2/auth"),
            ("Connectors:Providers:google_calendar:OAuth:TokenUrl", "https://oauth2.example/token"),
            ("Connectors:Providers:google_calendar:OAuth:ClientId", "cid"),
            ("Connectors:Providers:google_calendar:OAuth:ClientSecret", "csecret"),
            ("Connectors:Providers:google_calendar:OAuth:ClientAuth", "basic"),
            ("Connectors:Providers:paypal_connect:Credentials:0", "api_key"),
            ("Connectors:Providers:stripe:BaseUrl", "https://api.stripe.example"),
            ("Connectors:Providers:stripe:Auth", "platform-bearer"),
            ("Connectors:Providers:stripe:PlatformKey", "sk_x"),
            ("Cdc:Http:ConnectionsTable", "integration_connections")))!;

        var google = settings.Providers["google_calendar"];
        google.TokenUrl!.ToString().Should().Be("https://oauth2.example/token");
        google.ClientId.Should().Be("cid");
        google.ClientAuth.Should().Be("basic");
        settings.Providers["paypal_connect"].BaseUrl.Should().BeNull("a provider only connected, never called, needs no BaseUrl");
        settings.Providers["stripe"].ApiKey.Should().Be("sk_x");
        settings.ConnectionsTable.Should().Be("integration_connections");
    }

    [Theory]
    [InlineData("https://api.example/v3", "company/1", "https://api.example/v3/company/1")]
    [InlineData("https://api.example/v3/", "/company/1", "https://api.example/v3/company/1")]
    [InlineData("https://api.example", "v1/a?b=c", "https://api.example/v1/a?b=c")]
    public void Path_ResolvesUnderTheBase(string baseUrl, string path, string expected)
        => ConnectorUrls.Resolve(new Uri(baseUrl), path)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData("../admin")]
    [InlineData("a/../../admin")]
    [InlineData("a/%2e%2e/admin")]
    [InlineData("//attacker.example/x")]
    [InlineData("https://attacker.example/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("a\\b")]
    [InlineData("a b")]
    public void Path_ThatWouldLeaveTheBase_IsRefused(string path)
        => ConnectorUrls.Resolve(new Uri("https://api.example/v3"), path).Should().BeNull();

    [Theory]
    [InlineData("8.8.8.8", false, true)]
    [InlineData("2606:4700:4700::1111", false, true)]
    [InlineData("127.0.0.1", false, false)]
    [InlineData("127.0.0.1", true, true)]
    [InlineData("::1", false, false)]
    [InlineData("10.1.2.3", false, false)]
    [InlineData("172.16.0.1", false, false)]
    [InlineData("192.168.1.1", false, false)]
    [InlineData("169.254.169.254", true, false)]
    [InlineData("100.64.0.1", false, false)]
    [InlineData("0.0.0.0", true, false)]
    [InlineData("fd00::1", false, false)]
    [InlineData("fe80::1", false, false)]
    [InlineData("::ffff:10.0.0.1", false, false)]
    public void OutboundAddressGuard_AllowsOnlyPublicAddresses(string address, bool allowLoopback, bool allowed)
        => OutboundAddressGuard.IsAllowed(IPAddress.Parse(address), allowLoopback).Should().Be(allowed);

    [Fact]
    public void RetryAfter_LengthensTheBackoff_UpToItsCeiling()
    {
        var plain = OutboxDispatcher.NextDelay(new DrainOutcome(0, 1), 100, () => 0.0);
        plain.Should().BeLessThan(TimeSpan.FromSeconds(2));
        OutboxDispatcher.NextDelay(new DrainOutcome(0, 1, RetryAfter: TimeSpan.FromSeconds(42)), 100, () => 0.0)
            .Should().Be(TimeSpan.FromSeconds(42));
        OutboxDispatcher.NextDelay(new DrainOutcome(0, 1, RetryAfter: TimeSpan.FromHours(3)), 100, () => 0.0)
            .Should().Be(TimeSpan.FromMinutes(5), "a Retry-After never parks the dispatcher past its back-off ceiling");
    }

    [Fact]
    public void Signature_IsTheDocumentedForm()
    {
        var body = "{\"a\":1}"u8.ToArray();
        var expected = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            "k"u8.ToArray(), "1700000000.{\"a\":1}"u8.ToArray())).ToLowerInvariant();
        HttpRequestSigner.Sign(body, "k", 1700000000).Should().Be("t=1700000000,v1=" + expected);
        HttpRequestSigner.Sign(body, "k", null).Should().Be(
            Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData("k"u8.ToArray(), body)).ToLowerInvariant());
    }
}
