using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The CDC sink health check a host registers with <c>AddHealthChecks().AddBifrostCdcSinks()</c>:
/// a sink paused on its configuration (a bad Postmark token) is Unhealthy, one backing off from a
/// failing endpoint is Degraded, and the reason it names is log-safe.
/// </summary>
public sealed class CdcSinkHealthCheckTests
{
    private sealed class FixedSink : IOutcomeEventSink
    {
        private readonly EventDelivery _delivery;
        public FixedSink(EventDelivery delivery) => _delivery = delivery;
        public ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
            => ValueTask.FromResult(_delivery.Result);
        public ValueTask<EventDelivery> DeliverAsync(JsonObject envelope, string idempotencyKey, EventDeliveryContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(_delivery);
    }

    private static async Task<HealthCheckResult> CheckAfterAsync(EventDelivery delivery)
    {
        var health = new CdcSinkHealth();
        var guard = new GuardedEventSink("postmark", new FixedSink(delivery));
        health.Register(guard);
        await guard.DeliverAsync(new JsonObject { ["source"] = "email.x" }, "1", CancellationToken.None);

        var services = new ServiceCollection().AddSingleton(health);
        services.AddLogging();
        services.AddHealthChecks().AddBifrostCdcSinks();
        await using var sp = services.BuildServiceProvider();
        var report = await sp.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        return new HealthCheckResult(report.Entries["cdc-sinks"].Status, report.Entries["cdc-sinks"].Description,
            data: report.Entries["cdc-sinks"].Data);
    }

    [Fact]
    public async Task A_paused_sink_is_unhealthy_and_says_why()
    {
        var result = await CheckAfterAsync(new EventDelivery(EventDeliveryResult.TransientFailure)
        {
            Scope = EventFaultScope.Configuration,
            Reason = "Postmark returned 401 with error code 10",
        });

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("'postmark' is paused: Postmark returned 401 with error code 10");
        result.Data.Should().ContainKey("postmark");
    }

    [Fact]
    public async Task A_sink_backing_off_is_degraded()
    {
        var result = await CheckAfterAsync(new EventDelivery(EventDeliveryResult.TransientFailure)
        {
            Scope = EventFaultScope.Endpoint,
            Reason = "Postmark returned 503",
        });
        result.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    public async Task A_sink_whose_last_event_failed_is_degraded()
    {
        // The fault was this event's as far as the sink could tell, so nothing is held back; but
        // no delivery has succeeded since, and the host must not say that its sinks deliver.
        var result = await CheckAfterAsync(new EventDelivery(EventDeliveryResult.TransientFailure));
        result.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    public async Task A_delivering_sink_is_healthy()
        => (await CheckAfterAsync(new EventDelivery(EventDeliveryResult.Delivered))).Status.Should().Be(HealthStatus.Healthy);

    [Fact]
    public void AddBifrostQL_registers_the_postmark_sink_with_the_health_registry()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cdc:Postmark:ServerToken"] = "pm-token",
            ["Cdc:Postmark:From"] = "noreply@example.test",
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        BifrostServiceRegistrar.RegisterCdcDispatcherServices(services);
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<IEventSink>();
        sp.GetRequiredService<CdcSinkHealth>().Statuses.Should().ContainSingle()
            .Which.Should().Match<CdcSinkStatus>(s => s.Name == "postmark" && s.State == CdcSinkState.Healthy);
    }

    private sealed class TokenCheckingHandler : HttpMessageHandler
    {
        private const string GoodToken = "rotated-token";
        public List<string?> Tokens { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.TryGetValues(PostmarkEventSink.ServerTokenHeader, out var t) ? t.Single() : null;
            Tokens.Add(token);
            var ok = token == GoodToken;
            var response = new HttpResponseMessage(ok ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(ok ? """{"MessageID":"m"}""" : """{"ErrorCode":10}"""),
            };
            return Task.FromResult(response); // HttpClient owns and disposes the response.
        }
    }

    [Fact]
    public async Task A_configuration_reload_with_a_fixed_token_resumes_the_paused_sink()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cdc:Postmark:ServerToken"] = "stale-token",
            ["Cdc:Postmark:From"] = "noreply@example.test",
        }).Build();
        var handler = new TokenCheckingHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddSingleton(new BifrostQL.Core.Schema.PathCache<GraphQL.Inputs>());
        BifrostServiceRegistrar.RegisterCdcDispatcherServices(services);
        services.AddHttpClient(PostmarkEventSink.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var sp = services.BuildServiceProvider();
        var sink = sp.GetRequiredService<IEventSink>();
        var health = sp.GetRequiredService<CdcSinkHealth>();
        JsonObject Email() => new() { ["id"] = "7", ["source"] = "email.welcome", ["data"] = new JsonObject { ["To"] = "ada@example.test" } };

        (await sink.DeliverAsync(Email(), "7", CancellationToken.None)).Should().Be(EventDeliveryResult.TransientFailure);
        health.Statuses.Single().State.Should().Be(CdcSinkState.Paused);

        config["Cdc:Postmark:ServerToken"] = "rotated-token";
        config.Reload();

        health.Statuses.Single().State.Should().Be(CdcSinkState.Healthy, "a reload resumes the sink without waiting for its probe");
        (await sink.DeliverAsync(Email(), "7", CancellationToken.None)).Should().Be(EventDeliveryResult.Delivered);
        handler.Tokens.Should().Equal("stale-token", "rotated-token");
    }
}
