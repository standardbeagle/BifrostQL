using System.Text;
using BifrostQL.Core.Resolvers;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.ApiTokens;

/// <summary>
/// The token table and the connections table hold secrets under the operator's own metadata rules.
/// With one of those rules missing, the feature refuses to work and stores nothing.
/// </summary>
public sealed class SecretTableRulesTests
{
    private static readonly (string Subject, string Email) Ann = ("google|ann", "ann@example.com");

    [Theory]
    [InlineData(null, null)]
    [InlineData("token_hash { visibility: hidden }", "token_hash { label: Digest }")]
    [InlineData("policy-actions: read, update, delete;", "policy-actions: read, create, update, delete;")]
    [InlineData("policy-write-deny: person_id,", "policy-write-deny: ")]
    public async Task A_token_is_minted_only_with_every_rule(string? rule, string? replacement)
    {
        await using var host = await StartAsync(rule, replacement);

        var mint = () => host.MintAsync(Ann.Subject, Ann.Email, """{"name":"t","read_only":false}""");

        // The test server rethrows what a real server answers with a 500.
        if (rule is null)
            await mint.Should().NotThrowAsync();
        else
            (await mint.Should().ThrowAsync<BifrostExecutionError>()).WithMessage("The API token could not be checked.");
        (await host.ScalarAsync("SELECT count(*) FROM api_tokens")).Should().Be(rule is null ? 1L : 0L);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("visibility: hidden; encrypt:", "encrypt:")]
    [InlineData("encrypt: aes-256-gcm; key-ref: config:connectors", "label: Secret")]
    public async Task Credentials_are_stored_only_with_every_rule(string? rule, string? replacement)
    {
        await using var host = await StartAsync(rule, replacement);

        var save = async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/connect/paypal/credentials")
            {
                Content = new StringContent("""{"fields":{"api_key":"made-up-1","api_secret":"made-up-2"}}""", Encoding.UTF8, "application/json"),
            };
            ApiTokenHost.AsSession(request, Ann.Subject, Ann.Email);
            using var response = await host.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
        };

        if (rule is null)
            await save.Should().NotThrowAsync();
        else
            await save.Should().ThrowAsync<BifrostExecutionError>();
        (await host.ScalarAsync("SELECT count(*) FROM integration_connections WHERE api_key IS NOT NULL")).Should().Be(rule is null ? 1L : 0L);
    }

    private static async Task<ApiTokenHost> StartAsync(string? rule, string? replacement)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        return await ApiTokenHost.StartAsync(replaceInMetadata: rule is null
            ? null
            : new Dictionary<string, string> { [rule] = replacement! });
    }
}
