using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Server.Auth.ApiTokens;
using BifrostQL.Server.Connectors;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.ApiTokens;

/// <summary>
/// <c>ApiTokens:Endpoint</c> and <c>Connectors:Endpoint</c> that name no registered endpoint are a
/// fault of the setup like any other: the sanitized error, never the path cache's own exception.
/// </summary>
public sealed class UnknownEndpointSettingTests
{
    private static readonly IConfiguration Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ApiTokens:Table"] = "api_tokens",
        ["ApiTokens:Prefix"] = "acme_pat_",
        ["ApiTokens:Endpoint"] = "/nowhere",
        ["Connectors:PublicBaseUrl"] = "https://app.test",
        ["Connectors:ConnectionsTable"] = "integration_connections",
        ["Connectors:Endpoint"] = "/nowhere",
    }).Build();

    private static IServiceProvider Services()
    {
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader("/graphql", () => throw new InvalidOperationException("not the endpoint that was named"));
        return new ServiceCollection().AddSingleton(endpoints).BuildServiceProvider();
    }

    [Fact]
    public async Task Api_tokens_on_an_endpoint_that_is_not_registered_are_a_setup_fault()
    {
        var resolve = () => ApiTokenStore.ResolveAsync(Services(), ApiTokenSettings.FromConfiguration(Configuration)!);

        (await resolve.Should().ThrowAsync<BifrostExecutionError>()).Which.Message.Should().NotContain("nowhere");
    }

    [Fact]
    public async Task Connections_on_an_endpoint_that_is_not_registered_are_a_setup_fault()
    {
        var resolve = () => ConnectionStore.ResolveAsync(Services(), ConnectorSettings.FromConfiguration(Configuration)!);

        (await resolve.Should().ThrowAsync<BifrostExecutionError>()).Which.Message.Should().NotContain("nowhere");
    }
}
