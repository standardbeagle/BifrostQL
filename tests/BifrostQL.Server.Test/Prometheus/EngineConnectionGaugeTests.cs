using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using BifrostQL.Core.Observers;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Grpc;
using BifrostQL.Server.Ldap;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Prometheus;
using BifrostQL.Server.Resp;
using BifrostQL.Server.Test.Ldap;
using BifrostQL.Server.Test.Pgwire;
using BifrostQL.Server.Test.Resp;
using BifrostQL.Tests.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Prometheus
{
    /// <summary>
    /// <c>bifrostql_engine_active_connections</c> counts the connections each connection-based front
    /// door has admitted and not yet released. Asserted on the rendered exposition text, through the
    /// production registrations and real sockets.
    /// </summary>
    public sealed class EngineConnectionGaugeTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private static string Line(string adapter, int count)
            => $"bifrostql_engine_active_connections{{adapter=\"{adapter}\"}} {count}\n";

        private static async Task WaitForAsync(Func<bool> condition)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && watch.Elapsed < Timeout)
                await Task.Delay(20);
        }

        [Theory]
        [InlineData("pgwire")]
        [InlineData("resp")]
        [InlineData("ldap")]
        [InlineData("ldaps")]
        [InlineData("grpc")]
        public async Task An_open_listener_connection_is_counted_until_it_closes(string door)
        {
            var (app, port) = await LoopbackPort.StartWithRetryAsync(async () =>
            {
                var (first, second) = LoopbackPort.ProbePair();
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                var services = builder.Services;
                var reads = Substitute.For<IQueryIntentExecutor>();
                services.AddSingleton(reads);
                services.AddSingleton(Substitute.For<IMutationIntentExecutor>());
                services.AddSingleton<IBifrostAuthContextFactory>(BifrostAuthContextFactory.Instance);
                // Prometheus last or first must not matter; the door is registered first here.
                switch (door)
                {
                    case "pgwire":
                        services.AddSingleton<IPgCredentialStore>(new FakePgCredentialStore());
                        services.AddBifrostPgwire(o =>
                        {
                            o.Port = first;
                            o.ServerCertificate = LdapTestCertificate.Instance;
                        });
                        break;
                    case "resp":
                        services.AddSingleton<IRespCredentialStore>(new FakeRespCredentialStore());
                        services.AddBifrostResp(o =>
                        {
                            o.Port = first;
                            o.ServerCertificate = LdapTestCertificate.Instance;
                        });
                        break;
                    case "ldap":
                    case "ldaps":
                        services.AddBifrostLdap(o =>
                        {
                            o.Port = first;
                            o.LdapsPort = second;
                            o.ServerCertificate = LdapTestCertificate.Instance;
                        });
                        break;
                    default:
                        services.AddBifrostGrpc(o => o.Port = first);
                        break;
                }
                services.AddBifrostPrometheus(_ => { });

                var built = builder.Build();
                try
                {
                    await built.StartAsync();
                }
                catch
                {
                    await built.DisposeAsync();
                    throw;
                }
                return (built, door == "ldaps" ? second : first);
            });
            await using var _ = app;
            var metrics = app.Services.GetRequiredService<EngineMetrics>();
            string Render() => EngineMetricsExposition.Render(metrics.Snapshot());
            var label = door == "ldaps" ? "ldap" : door;
            Render().Should().Contain(Line(label, 0), "a door with nobody connected reads 0");

            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Timeout);
                await WaitForAsync(() => Render().Contains(Line(label, 1)));
                Render().Should().Contain(Line(label, 1));
            }

            await WaitForAsync(() => Render().Contains(Line(label, 0)));
            Render().Should().Contain(Line(label, 0), "a closed connection leaves the gauge");
        }

        [Fact]
        public async Task An_open_binary_websocket_is_counted_until_it_closes()
        {
            var metrics = new EngineMetrics(enabled: true);
            var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(Substitute.For<IBifrostEngine>())
                .AddSingleton(metrics)
                .BuildServiceProvider();
            var app = new ApplicationBuilder(services);
            app.UseBifrostBinary(requireAuthentication: false);
            var socket = new FakeWebSocket { HangWhenDrained = true };
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Path = "/bifrost-ws";
            context.Features.Set<IHttpWebSocketFeature>(new FakeWebSocketFeature(socket));
            string Render() => EngineMetricsExposition.Render(metrics.Snapshot());

            var run = app.Build()(context);
            await WaitForAsync(() => Render().Contains(Line("binary", 1)));
            Render().Should().Contain(Line("binary", 1));

            socket.DeliverClose();
            await run.WaitAsync(Timeout);
            Render().Should().Contain(Line("binary", 0));
        }

        private sealed class FakeWebSocketFeature(WebSocket socket) : IHttpWebSocketFeature
        {
            public bool IsWebSocketRequest => true;
            public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => Task.FromResult(socket);
        }
    }
}
