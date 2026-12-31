using System.IO.Pipelines;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace BifrostQL.Mcp.Test;

/// <summary>
/// A stdio MCP server lives as long as its client: when the client closes stdin the host stops, so
/// no process is left behind. The host runs for real; only the process's stdin/stdout are pipes.
/// </summary>
public sealed class McpStdioHostLifetimeTests : IAsyncLifetime
{
    private const string StoppingHost = "stopping the host";
    private static readonly TimeSpan HangCeiling = TimeSpan.FromSeconds(30);

    private readonly string _connString = $"Data Source=mcp_lifetime_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly Pipe _stdin = new();
    private readonly Pipe _stdout = new();
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var create = new SqliteCommand("CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT)", _keepAlive);
        await create.ExecuteNonQueryAsync();
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private IHost BuildHost(Action<IServiceCollection>? configure = null)
        => new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.Configure(_ => { });
            web.ConfigureServices(services =>
            {
                services.AddLogging(logging => logging.AddFakeLogging());
                services.AddBifrostEndpoints(o =>
                {
                    o.AddEndpoint(e =>
                    {
                        e.ConnectionString = _connString;
                        e.Provider = "sqlite";
                        e.Path = "/graphql";
                        e.DisableAuth = true;
                    });
                    o.AddProtocolAdapter<BifrostMcpAdapter>();
                });
                services.AddSingleton(sp => new BifrostMcpAdapter(
                    sp.GetRequiredService<IQueryIntentExecutor>(),
                    sp.GetRequiredService<IBifrostAuthContextFactory>(),
                    sp,
                    sp.GetRequiredService<ILoggerFactory>(),
                    new McpAuthOptions { Mode = McpAuthMode.AnonymousDev })
                {
                    OpenTransport = () => new StreamServerTransport(_stdin.Reader.AsStream(), _stdout.Writer.AsStream()),
                });
                configure?.Invoke(services);
            });
        }).Build();

    private static IEnumerable<FakeLogRecord> AdapterLog(IHost host)
        => host.Services.GetFakeLogCollector().GetSnapshot().Where(r => r.Category == typeof(BifrostMcpAdapter).FullName);

    [Fact]
    public async Task Host_stops_cleanly_when_the_client_closes_stdin()
    {
        using var host = BuildHost();
        await host.StartAsync();
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(
            serverInput: _stdin.Writer.AsStream(), serverOutput: _stdout.Reader.AsStream())))
        {
            (await client.ListToolsAsync()).Should().NotBeEmpty();
        }
        await _stdin.Writer.CompleteAsync();

        await host.WaitForShutdownAsync().WaitAsync(HangCeiling);

        AdapterLog(host).Should().ContainSingle(r => r.Level == LogLevel.Information && r.Message.Contains(StoppingHost));
        AdapterLog(host).Should().NotContain(r => r.Level >= LogLevel.Error);
    }

    /// <summary>
    /// The failure leaves <c>host.Run()</c> as an exception, which ends the process with a non-zero exit code.
    /// </summary>
    [Fact]
    public async Task Host_stops_with_the_error_when_the_session_fails()
    {
        using var host = BuildHost();
        await host.StartAsync();
        await _stdin.Writer.CompleteAsync(new IOException("stdin broke"));

        var run = () => host.WaitForShutdownAsync().WaitAsync(HangCeiling);

        await run.Should().ThrowAsync<IOException>().WithMessage("stdin broke");
        AdapterLog(host).Should().ContainSingle(r => r.Level == LogLevel.Error)
            .Which.Exception.Should().BeOfType<IOException>();
    }

    [Fact]
    public async Task Host_that_is_already_stopping_is_not_stopped_again()
    {
        using var host = BuildHost();
        await host.StartAsync();

        await host.StopAsync().WaitAsync(HangCeiling);

        AdapterLog(host).Should().NotContain(r => r.Message.Contains(StoppingHost) || r.Level >= LogLevel.Error);
    }

    /// <summary>
    /// Stopping a host that is still starting makes its start throw, so a client that is gone at once
    /// (<c>server &lt; /dev/null</c>) must wait for the start to finish.
    /// </summary>
    [Fact]
    public async Task Client_that_closes_stdin_during_startup_still_gets_a_clean_stop()
    {
        await _stdin.Writer.CompleteAsync();
        using var host = BuildHost(services => services.AddHostedService<SlowStart>());

        await host.StartAsync();

        await host.WaitForShutdownAsync().WaitAsync(HangCeiling);
    }

    private sealed class SlowStart : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.Delay(500, cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
