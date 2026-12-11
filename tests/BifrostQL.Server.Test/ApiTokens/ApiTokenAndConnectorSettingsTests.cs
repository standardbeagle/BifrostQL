using System.Security.Cryptography;
using System.Text;
using BifrostQL.Server.Auth.ApiTokens;
using BifrostQL.Server.Connectors;
using BifrostQL.Server.OData;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BifrostQL.Server.Test.ApiTokens;

/// <summary>
/// The parsers of the root <c>ApiTokens</c>, <c>OData</c> and <c>Connectors</c> sections (each the
/// one validator of its section), the token secret, and the connect flow's return-path guard.
/// </summary>
public sealed class ApiTokenAndConnectorSettingsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void ApiTokens_section_is_parsed_with_its_defaults()
    {
        var settings = ApiTokenSettings.FromConfiguration(Config(("ApiTokens:Table", "public.api_tokens"), ("ApiTokens:Prefix", "five_pat_")))!;

        settings.Table.Should().Be("public.api_tokens");
        settings.Prefix.Should().Be("five_pat_");
        settings.SubjectColumn.Should().Be("auth_subject");
        settings.EmailColumn.Should().Be("email");
        settings.PersonContextKey.Should().Be("person_id");
        settings.Path.Should().Be("/auth/api-tokens");
        ApiTokenSettings.FromConfiguration(Config()).Should().BeNull();
    }

    [Theory]
    [InlineData("ApiTokens:Prefix", "x", "Prefix")]
    [InlineData("ApiTokens:Prefix", "eyJ.", "Prefix")]
    [InlineData("ApiTokens:Prefix", "eyJhbG", "eyJ")]
    [InlineData("ApiTokens:Table", "api_tokens; drop", "Table")]
    [InlineData("ApiTokens:People:SubjectColumn", "a b", "SubjectColumn")]
    [InlineData("ApiTokens:Path", "auth", "Path")]
    public void ApiTokens_section_refuses_what_it_cannot_serve(string key, string value, string named)
    {
        var values = new Dictionary<string, string>
        {
            ["ApiTokens:Table"] = "public.api_tokens",
            ["ApiTokens:Prefix"] = "five_pat_",
            [key] = value,
        };
        var act = () => ApiTokenSettings.FromConfiguration(Config(values.Select(kv => (kv.Key, kv.Value)).ToArray()));
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{named}*");
    }

    [Fact]
    public void A_minted_token_has_the_shape_and_its_digest_is_sha256()
    {
        var token = ApiTokenSecret.Mint("five_pat_");

        token.Should().MatchRegex("^five_pat_[0-9A-Za-z]{43}$");
        ApiTokenSecret.IsWellFormed(token, "five_pat_").Should().BeTrue();
        ApiTokenSecret.Mint("five_pat_").Should().NotBe(token);
        ApiTokenSecret.Hash(token).Should().Equal(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        ApiTokenSecret.Display(token, "five_pat_").Should().Be(token[..13]);
        ApiTokenSecret.Matches(ApiTokenSecret.Hash(token), ApiTokenSecret.Hash(token)).Should().BeTrue();
        ApiTokenSecret.Matches(ApiTokenSecret.Hash(token), ApiTokenSecret.Hash(token + "x")).Should().BeFalse();
        ApiTokenSecret.Matches(Array.Empty<byte>(), ApiTokenSecret.Hash(token)).Should().BeFalse();
    }

    [Theory]
    [InlineData("five_pat_short")]
    [InlineData("other_pat_0123456789012345678901234567890123456789012")]
    [InlineData("five_pat_012345678901234567890123456789012345678901-")]
    [InlineData("five_pat_0123456789012345678901234567890123456789012x")]
    public void A_token_of_another_shape_is_refused_before_any_lookup(string token)
        => ApiTokenSecret.IsWellFormed(token, "five_pat_").Should().BeFalse();

    [Fact]
    public void An_unreadable_expiry_never_reads_as_never()
    {
        ApiTokenStore.Timestamp(null).Should().BeNull();
        ApiTokenStore.Timestamp("not a date").Should().Be(DateTimeOffset.MinValue);
        ApiTokenStore.Timestamp(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Unspecified))
            .Should().Be(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void OData_section_mounts_only_when_enabled_and_refuses_an_unknown_key()
    {
        ODataOptions.FromConfiguration(Config(("OData:RoutePrefix", "/odata"))).Should().BeNull();
        var options = ODataOptions.FromConfiguration(Config(("OData:Enabled", "true"), ("OData:BasicFromApiTokens", "true"),
            ("OData:MaxPageSize", "500")))!;
        options.BasicFromApiTokens.Should().BeTrue();
        options.MaxPageSize.Should().Be(500);
        options.FromConfigurationSection.Should().BeTrue();
        var act = () => ODataOptions.FromConfiguration(Config(("OData:Enabled", "true"), ("OData:Typo", "1")));
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Connectors_section_is_parsed_and_an_oauth_provider_needs_a_public_base_url()
    {
        var settings = ConnectorSettings.FromConfiguration(Config(
            ("Connectors:PublicBaseUrl", "https://five.example.com"),
            ("Connectors:ConnectionsTable", "public.integration_connections"),
            ("Connectors:Providers:quickbooks:OAuth:AuthorizeUrl", "https://appcenter.intuit.com/connect/oauth2"),
            ("Connectors:Providers:quickbooks:OAuth:TokenUrl", "https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer"),
            ("Connectors:Providers:quickbooks:OAuth:ClientId", "id"),
            ("Connectors:Providers:quickbooks:OAuth:ClientSecret", "secret"),
            ("Connectors:Providers:quickbooks:BaseUrl", "https://quickbooks.api.intuit.com"),
            ("Connectors:Providers:paypal:Credentials:0", "api_key"),
            ("Connectors:Providers:storecove:Auth", "platform-bearer")))!;

        settings.RedirectUri("quickbooks").Should().Be("https://five.example.com/connect/quickbooks/callback");
        settings.Providers["quickbooks"].IsSetUp.Should().BeTrue();
        settings.Providers["paypal"].Credentials.Should().Equal("api_key");
        settings.Providers["storecove"].IsSetUp.Should().BeFalse("a provider with no connect flow is not set up");

        var noBase = () => ConnectorSettings.FromConfiguration(Config(
            ("Connectors:ConnectionsTable", "public.integration_connections"),
            ("Connectors:Providers:x:OAuth:TokenUrl", "https://idp.example.com/token")));
        noBase.Should().Throw<InvalidOperationException>().WithMessage("*PublicBaseUrl*");
    }

    [Theory]
    [InlineData("Connectors:Providers:x:OAuth:TokenUrl", "http://idp.example.com/token")]
    [InlineData("Connectors:Providers:x:Credentials:0", "access_token")]
    [InlineData("Connectors:Providers:x:Scope", "everyone")]
    [InlineData("Connectors:PublicBaseUrl", "https://five.example.com/?x=1")]
    public void Connectors_section_refuses_what_it_cannot_serve(string key, string value)
    {
        var values = new Dictionary<string, string>
        {
            ["Connectors:PublicBaseUrl"] = "https://five.example.com",
            ["Connectors:ConnectionsTable"] = "public.integration_connections",
            [key] = value,
        };
        var act = () => ConnectorSettings.FromConfiguration(Config(values.Select(kv => (kv.Key, kv.Value)).ToArray()));
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Connectors_takes_the_table_from_the_http_sink_and_without_one_turns_nothing_on()
    {
        ConnectorSettings.FromConfiguration(Config(("Connectors:Providers:keycloak:Auth", "client-credentials"))).Should().BeNull();
        ConnectorSettings.FromConfiguration(Config(("Connectors:PublicBaseUrl", "https://a.test"),
            ("Cdc:Http:ConnectionsTable", "public.integration_connections")))!.ConnectionsTable
            .Should().Be("public.integration_connections");
    }

    [Theory]
    [InlineData("/settings/integrations", true)]
    [InlineData("/settings?tab=apps", true)]
    [InlineData("/", true)]
    [InlineData("", false)]
    [InlineData("settings", false)]
    [InlineData("https://evil.test/", false)]
    [InlineData("//evil.test/", false)]
    [InlineData("/\\evil.test", false)]
    [InlineData("/ok\r\nSet-Cookie: x", false)]
    public void The_return_path_is_a_path_in_this_app(string value, bool accepted)
        => (ConnectorEndpoints.SafeReturn(value) is not null).Should().Be(accepted);
}
