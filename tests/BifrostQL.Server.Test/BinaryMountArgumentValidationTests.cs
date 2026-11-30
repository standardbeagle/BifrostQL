using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>UseBifrostBinary</c> refuses a non-positive <c>chunkThreshold</c> or <c>ackWindow</c> when
/// the host starts. Before, the mount accepted them and every connection then failed building its
/// chunk sender.
/// </summary>
public sealed class BinaryMountArgumentValidationTests
{
    private static async Task<IHost> StartAsync(int chunkThreshold, int ackWindow)
    {
        var host = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = "Data Source=binary-mount-args;Mode=Memory;Cache=Shared";
                    e.Provider = "sqlite";
                    e.Path = "/graphql";
                    e.DisableAuth = true;
                }));
                services.AddBifrostEngine();
            });
            web.Configure(app =>
            {
                app.UseBifrostEndpoints();
                app.UseWebSockets();
                app.UseBifrostBinary(chunkThreshold: chunkThreshold, ackWindow: ackWindow);
            });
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

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonPositiveChunkThreshold_FailsAtStartup(int value)
    {
        var act = () => StartAsync(chunkThreshold: value, ackWindow: 8);

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>())
            .Which.ParamName.Should().Be("chunkThreshold");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonPositiveAckWindow_FailsAtStartup(int value)
    {
        var act = () => StartAsync(chunkThreshold: 64 * 1024, ackWindow: value);

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>())
            .Which.ParamName.Should().Be("ackWindow");
    }

    [Fact]
    public async Task PositiveValues_Start()
    {
        using var host = await StartAsync(chunkThreshold: 1024, ackWindow: 1);
        await host.StopAsync();
    }
}
