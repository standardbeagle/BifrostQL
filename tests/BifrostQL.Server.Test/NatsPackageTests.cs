using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Sqlite;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>Cdc:NatsUrl</c> with and without the package BifrostQL.Nats, on a whole host: without it the
/// host must not start, whatever other sink is configured, because every fallback loses events.
/// </summary>
public sealed class NatsPackageTests
{
    private const string Url = "nats://user:s3cret-9b1@127.0.0.1:1";

    private const string MissingPackageMessage =
        "'Cdc:NatsUrl' is set, but the package BifrostQL.Nats is not registered. "
        + "Add the package and call services.AddBifrostNats().";

    private static readonly Dictionary<string, string?> Webhook = new()
    {
        ["Cdc:WebhookUrl"] = "https://receiver.example/hook",
    };

    private static readonly Dictionary<string, string?> Postmark = new()
    {
        [PostmarkSinkSettings.ServerTokenKey] = "token",
        [PostmarkSinkSettings.FromKey] = "noreply@example.test",
    };

    private static async Task<IHost> StartAsync(
        IEnumerable<KeyValuePair<string, string?>> config, Action<IServiceCollection>? register = null)
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var host = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(config));
            web.ConfigureServices(services =>
            {
                register?.Invoke(services);
                services.AddBifrostEndpoints(options => options.AddEndpoint(endpoint =>
                {
                    endpoint.ConnectionString = "Data Source=nats_package;Mode=Memory;Cache=Shared";
                    endpoint.Provider = "sqlite";
                    endpoint.Path = "/graphql";
                    endpoint.DisableAuth = true;
                }));
            });
            web.Configure(_ => { });
        }).Build();
        try
        {
            await host.StartAsync();
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    public static TheoryData<string, Dictionary<string, string?>> OtherSinks => new()
    {
        { "nothing else", new Dictionary<string, string?>() },
        { "a webhook", Webhook },
        { "Postmark", Postmark },
    };

    [Theory]
    [MemberData(nameof(OtherSinks))]
    public async Task NatsUrl_WithoutThePackage_StopsTheStart(string beside, Dictionary<string, string?> other)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => StartAsync(other.Append(new("Cdc:NatsUrl", Url))));

        // The exact text, so the URL (it can carry a password) is not in it either.
        Assert.True(MissingPackageMessage == error.Message, $"beside {beside}: {error.Message}");
    }

    [Fact]
    public async Task WithoutNatsUrl_TheHostStartsWithoutThePackage()
    {
        using var host = await StartAsync(Webhook);

        Assert.IsType<WebhookEventSink>(host.Services.GetRequiredService<IEventSink>());
    }

    [Fact]
    public async Task WithThePackage_NatsIsTheSink_AlsoBeforeAWebhook()
    {
        var host = await StartAsync(Webhook.Append(new("Cdc:NatsUrl", Url)), services => services.AddBifrostNats());
        await using var _ = (IAsyncDisposable)host;

        Assert.IsType<NatsEventSink>(host.Services.GetRequiredService<IEventSink>());
    }

    [Fact]
    public async Task ThePackageWithoutAUrl_AddsNoSink()
    {
        using var host = await StartAsync([], services => services.AddBifrostNats());

        Assert.Null(host.Services.GetService<IEventSink>());
    }

    [Fact]
    public async Task Postmark_StaysInFrontOfNats()
    {
        var nats = new RecordingSink();
        using var host = await StartAsync(
            Postmark.Append(new("Cdc:NatsUrl", Url)),
            services => services.AddSingleton<INatsEventSinkFactory>(new RecordingFactory(nats)));
        var sink = host.Services.GetRequiredService<IEventSink>();

        Assert.IsType<AggregatePrefixRoutingSink>(sink);
        Assert.Equal(EventDeliveryResult.Delivered,
            await sink.DeliverAsync(new JsonObject { ["source"] = "dbo.orders" }, "1", CancellationToken.None));
        Assert.Equal(["1"], nats.Keys);
        Assert.Equal(Url, nats.Url);
    }

    private sealed class RecordingFactory(RecordingSink sink) : INatsEventSinkFactory
    {
        public IEventSink Create(string url)
        {
            sink.Url = url;
            return sink;
        }
    }

    private sealed class RecordingSink : IEventSink
    {
        public string? Url { get; set; }
        public List<string> Keys { get; } = [];

        public ValueTask<EventDeliveryResult> DeliverAsync(
            JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            Keys.Add(idempotencyKey);
            return ValueTask.FromResult(EventDeliveryResult.Delivered);
        }
    }
}
