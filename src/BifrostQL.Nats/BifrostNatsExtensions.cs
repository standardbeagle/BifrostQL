using BifrostQL.Core.Modules.Cdc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;

// The namespace of AddBifrostQL, which an app that calls this imports already.
namespace BifrostQL.Server;

/// <summary>Registers NATS as a destination for change events.</summary>
public static class BifrostNatsExtensions
{
    /// <summary>
    /// Lets the outbox dispatcher put change events on the NATS server in <c>Cdc:NatsUrl</c>.
    /// Without that setting it does nothing. Works before or after <c>AddBifrostQL</c>, and keeps
    /// the Postmark and HTTP sinks in front of NATS.
    /// </summary>
    public static IServiceCollection AddBifrostNats(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<INatsEventSinkFactory, NatsEventSinkFactory>();
        return services;
    }

    private sealed class NatsEventSinkFactory(ILogger<NatsEventSink>? logger = null) : INatsEventSinkFactory
    {
        public IEventSink Create(string url) => new NatsEventSink(
            new NatsConnectionPublisher(new NatsConnection(new NatsOpts { Url = url })), logger);
    }
}
