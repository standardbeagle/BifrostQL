using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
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
    private static ServiceProvider Provider(Dictionary<string, string?> config, HttpMessageHandler? postmarkHandler = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
        services.AddSingleton(new PathCache<Inputs>());
        BifrostServiceRegistrar.RegisterCdcDispatcherServices(services);
        if (postmarkHandler is not null)
            services.AddHttpClient(PostmarkEventSink.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => postmarkHandler);
        return services.BuildServiceProvider();
    }

    private static JsonObject EmailEnvelope() => new()
    {
        ["specversion"] = "1.0",
        ["id"] = "77",
        ["source"] = "email.welcome",
        ["type"] = "bifrostql.email.welcome.insert",
        ["subject"] = "77",
        ["data"] = new JsonObject { ["To"] = "ada@example.test" },
    };

    [Theory]
    [InlineData(null, "https://api.postmarkapp.com/email/withTemplate")]
    [InlineData("http://127.0.0.1:18025", "http://127.0.0.1:18025/email/withTemplate")]
    public async Task The_registered_sink_posts_to_the_configured_base_address(string? baseAddress, string expected)
    {
        var handler = new RecordingHandler();
        var config = new Dictionary<string, string?>
        {
            [PostmarkSinkSettings.ServerTokenKey] = "token",
            [PostmarkSinkSettings.FromKey] = "noreply@example.test",
        };
        if (baseAddress is not null) config[PostmarkSinkSettings.BaseAddressKey] = baseAddress;
        using var sp = Provider(config, handler);

        var result = await sp.GetRequiredService<IEventSink>()
            .DeliverAsync(EmailEnvelope(), "77", CancellationToken.None);

        result.Should().Be(EventDeliveryResult.Delivered);
        handler.RequestUris.Should().Equal(new Uri(expected));
    }

    [Fact]
    public void Plain_http_base_address_off_loopback_fails_when_the_hosted_services_are_built()
    {
        using var sp = Provider(new()
        {
            [PostmarkSinkSettings.ServerTokenKey] = "pm-secret-91c2",
            [PostmarkSinkSettings.FromKey] = "noreply@example.test",
            [PostmarkSinkSettings.BaseAddressKey] = "http://mail.example.test/",
        });

        var act = () => sp.GetServices<IHostedService>().ToList();

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(PostmarkSinkSettings.BaseAddressKey).And.NotContain("pm-secret-91c2");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> RequestUris { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ErrorCode":0}""", System.Text.Encoding.UTF8, "application/json"),
            });
        }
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

        sp.GetRequiredService<IEventSink>().Should().BeOfType<GuardedEventSink>()
            .Which.Inner.Should().BeOfType<WebhookEventSink>();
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
