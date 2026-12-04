using System;
using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Schema;
using BifrostQL.Server;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The production CDC registration (<see cref="BifrostServiceRegistrar.RegisterCdcDispatcherServices"/>)
/// with a <c>Cdc:Postmark</c> section: the section puts the prefix router in front of the default
/// sink, and an incomplete section fails when the host builds its hosted services (startup).
/// </summary>
public class CdcPostmarkRegistrationTests
{
    private static ServiceProvider Provider(Dictionary<string, string?> config)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
        services.AddSingleton(new PathCache<Inputs>());
        BifrostServiceRegistrar.RegisterCdcDispatcherServices(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Postmark_section_routes_in_front_of_the_webhook_sink()
    {
        using var sp = Provider(new()
        {
            [PostmarkSinkSettings.ServerTokenKey] = "token",
            [PostmarkSinkSettings.FromKey] = "noreply@example.test",
            [WebhookEventSink.EndpointConfigKey] = "https://receiver.example/hook",
        });

        sp.GetRequiredService<IEventSink>().Should().BeOfType<AggregatePrefixRoutingSink>();
    }

    [Fact]
    public void Without_a_postmark_section_the_default_sink_is_unchanged()
    {
        using var sp = Provider(new() { [WebhookEventSink.EndpointConfigKey] = "https://receiver.example/hook" });

        sp.GetRequiredService<IEventSink>().Should().BeOfType<WebhookEventSink>();
    }

    [Fact]
    public void Postmark_section_alone_is_enough_to_drain()
    {
        using var sp = Provider(new()
        {
            [PostmarkSinkSettings.ServerTokenKey] = "token",
            [PostmarkSinkSettings.FromKey] = "noreply@example.test",
        });

        sp.GetRequiredService<IEventSink>().Should().BeOfType<AggregatePrefixRoutingSink>(
            "a Postmark-only host must not leave the dispatcher with no sink");
    }

    [Fact]
    public void Incomplete_postmark_section_fails_when_the_hosted_services_are_built()
    {
        using var sp = Provider(new() { [PostmarkSinkSettings.ServerTokenKey] = "pm-secret-91c2" });

        var act = () => sp.GetServices<IHostedService>().ToList();

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(PostmarkSinkSettings.FromKey).And.NotContain("pm-secret-91c2");
    }
}
