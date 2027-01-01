using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Schema;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The webhook sink as <see cref="BifrostServiceRegistrar.RegisterCdcDispatcherServices"/> builds it from
/// <c>Cdc:WebhookUrl</c>, against a real receiver on loopback.
/// </summary>
public sealed class CdcWebhookRegistrationTests : IAsyncLifetime
{
    private WebApplication _receiver = null!;
    private RequestDelegate _answer = _ => Task.CompletedTask;
    private ServiceProvider _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _receiver = builder.Build();
        _receiver.MapPost("/hook", context => _answer(context));
        _receiver.MapGet("/login", () => "please sign in");
        await _receiver.StartAsync();
        _host = Host(new() { [WebhookEventSink.EndpointConfigKey] = _receiver.Urls.Single() + "/hook" });
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _receiver.DisposeAsync();
    }

    private static ServiceProvider Host(Dictionary<string, string?> settings)
    {
        var model = Substitute.For<IDbModel>();
        model.GetMetadataValue(MetadataKeys.Cdc.WebhookSecret).Returns("made-up");
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?> { ["model"] = model })));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddSingleton(endpoints);
        BifrostServiceRegistrar.RegisterCdcDispatcherServices(services);
        services.AddHealthChecks().AddBifrostCdcSinks();
        return services.BuildServiceProvider();
    }

    private ValueTask<EventDeliveryResult> DeliverAsync(string id = "4") => _host.GetRequiredService<IEventSink>()
        .DeliverAsync(new JsonObject { ["id"] = id, ["source"] = "dbo.orders", ["subject"] = "2" }, id, CancellationToken.None);

    private async Task<HealthReportEntry> HealthAsync()
        => (await _host.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Entries["cdc-sinks"];

    private static RequestDelegate Status(int status, string? retryAfter = null) => context =>
    {
        context.Response.StatusCode = status;
        if (retryAfter is not null)
            context.Response.Headers.RetryAfter = retryAfter;
        return Task.CompletedTask;
    };

    [Fact]
    public async Task A_redirect_is_not_counted_as_delivered()
    {
        _answer = context =>
        {
            context.Response.Redirect("/login");
            return Task.CompletedTask;
        };

        (await DeliverAsync()).Should().Be(EventDeliveryResult.TransientFailure, "the event was not taken, so its row must stay");
    }

    [Fact]
    public async Task While_no_delivery_gets_through_the_host_is_degraded_and_says_why()
    {
        (await HealthAsync()).Status.Should().Be(HealthStatus.Healthy, "nothing has failed yet");

        _answer = Status(500);
        await DeliverAsync();

        var failing = await HealthAsync();
        failing.Status.Should().Be(HealthStatus.Degraded);
        failing.Description.Should().Contain("'webhook'").And.Contain("500");

        _answer = Status(200);
        (await DeliverAsync("5")).Should().Be(EventDeliveryResult.Delivered, "one event's 500 holds no other event back");
        (await HealthAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task Retry_After_is_honoured(int status)
    {
        var requests = 0;
        _answer = context =>
        {
            requests++;
            return Status(status, retryAfter: "20")(context);
        };
        var sink = _host.GetRequiredService<IEventSink>().Should().BeAssignableTo<IOutcomeEventSink>().Subject;
        ValueTask<EventDelivery> Send(string id) => sink.DeliverAsync(
            new JsonObject { ["id"] = id, ["source"] = "dbo.orders", ["subject"] = id }, id, null!, CancellationToken.None);

        (await Send("4")).RetryAfter.Should().Be(TimeSpan.FromSeconds(20));
        var next = await Send("5");

        next.Should().Match<EventDelivery>(d => d.Result == EventDeliveryResult.TransientFailure && d.NotAttempted);
        next.RetryAfter.Should().BeCloseTo(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(10));
        requests.Should().Be(1, "the receiver asked for quiet, so the next event is held without spending an attempt");
    }

    [Fact]
    public async Task The_nats_sink_reports_its_health_too()
    {
        await using var host = Host(new() { [NatsEventSink.UrlConfigKey] = "nats://127.0.0.1:1" });

        host.GetRequiredService<IEventSink>();

        host.GetRequiredService<CdcSinkHealth>().Statuses.Should().ContainSingle().Which.Name.Should().Be("nats");
    }
}
