using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Tool.Commands;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Tool.Test;

/// <summary>
/// A global tool cannot take extra packages, so <c>bifrost serve</c> brings NATS itself: a
/// <c>Cdc:NatsUrl</c> in the config file it loads works.
/// </summary>
public sealed class ServeCommandNatsTests
{
    [Fact]
    public async Task NatsUrlInTheConfigFile_PutsTheEventsOnNats()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection([new("Cdc:NatsUrl", "nats://127.0.0.1:1")]);

        await using var app = ServeCommand.BuildApp(builder, "127.0.0.1", "Data Source=:memory:");
        await app.StartAsync();

        Assert.IsType<NatsEventSink>(app.Services.GetRequiredService<IEventSink>());
    }
}
