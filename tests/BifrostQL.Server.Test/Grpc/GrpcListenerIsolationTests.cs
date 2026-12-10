using System.Net;
using System.Net.Http.Headers;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Grpc;
using BifrostQL.Tests.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// Kestrel runs one request pipeline for every listener, so the gRPC routes used to answer on
    /// any host listener that spoke HTTP/2 (bypassing the gRPC port's loopback bind, TLS requirement
    /// and admission cap), and the gRPC port served the host's whole pipeline. These run REAL
    /// sockets: TestServer has no listener, so it cannot observe which port accepted a request.
    /// </summary>
    public sealed class GrpcListenerIsolationTests
    {
        private const string GetWidgets = "/bifrostql.BifrostQuery/GetWidgets";
        private const string Reflection = "/grpc.reflection.v1alpha.ServerReflection/ServerReflectionInfo";

        [Theory]
        [InlineData(GetWidgets)]
        [InlineData(Reflection)]
        public async Task Grpc_routes_do_not_answer_on_a_host_listener(string path)
        {
            var (host, grpcPort) = await StartAsync();
            using var _ = host;
            var hostPort = HostPort(host, grpcPort);

            var onHost = await PostGrpcAsync(hostPort, path);
            var onGrpc = await PostGrpcAsync(grpcPort, path);

            onHost.StatusCode.Should().Be(HttpStatusCode.NotFound,
                "a gRPC route reached through the host listener bypasses the gRPC port's bind, TLS and admission cap");
            onHost.Headers.Contains("grpc-status").Should().BeFalse("no gRPC handler may run on the host listener");
            // Control: the same call on the gRPC listener reaches the gRPC stack.
            onGrpc.StatusCode.Should().Be(HttpStatusCode.OK);
            onGrpc.Headers.Contains("grpc-status").Should().BeTrue();
        }

        /// <summary>
        /// Server reflection is a bidirectional stream that reads until the client completes it.
        /// Kestrel waits for open HTTP/2 streams when the host stops, so a client that opened one
        /// and went idle could hold the stop until the shutdown timeout, as the raw-wire front
        /// doors did before they honoured the close request.
        /// </summary>
        [Fact]
        public async Task Stopping_the_host_with_an_idle_reflection_stream_open_finishes_well_before_the_shutdown_timeout()
        {
            var (host, grpcPort) = await StartAsync();
            using var _ = host;
            using var channel = global::Grpc.Net.Client.GrpcChannel.ForAddress($"http://127.0.0.1:{grpcPort}");
            var client = new global::Grpc.Reflection.V1Alpha.ServerReflection.ServerReflectionClient(channel);
            using var call = client.ServerReflectionInfo(GrpcRealDbHarness.Identity("alice"));
            await call.RequestStream.WriteAsync(new global::Grpc.Reflection.V1Alpha.ServerReflectionRequest { ListServices = "" });
            using (var answered = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                (await call.ResponseStream.MoveNext(answered.Token)).Should().BeTrue("the stream is open and answering");
            call.ResponseStream.Current.ListServicesResponse.Should().NotBeNull();

            // An idle streaming client waits in a read for the next response. That pending read is
            // what sees the stream end; a client that never reads cannot see the server's
            // GOAWAY and reset, and keeps the connection open whatever the server does.
            var nextResponse = call.ResponseStream.MoveNext(CancellationToken.None);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                await host.StopAsync(shutdown.Token).WaitAsync(TimeSpan.FromSeconds(40));
            // Before the fix: 30.00-30.02 s, the connection reset at the shutdown timeout.
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10),
                "an idle reflection stream must not hold the stop until the 30 s shutdown timeout");
            // The client's pending read ends too: no further response, whichever way the closed
            // connection surfaces.
            var ended = await Task.WhenAny(nextResponse, Task.Delay(TimeSpan.FromSeconds(10)));
            ended.Should().BeSameAs(nextResponse, "the stopped host ended the stream the client was reading");
            try
            {
                (await nextResponse).Should().BeFalse("no response follows the stop");
            }
            catch (global::Grpc.Core.RpcException)
            {
                // The closed connection surfaced as a call error: also an ended stream.
            }
        }

        [Fact]
        public async Task Host_pipeline_does_not_answer_on_the_grpc_listener()
        {
            var (host, grpcPort) = await StartAsync();
            using var _ = host;
            var hostPort = HostPort(host, grpcPort);

            var onGrpc = await GetAsync(grpcPort, "/graphql");
            var onHost = await GetAsync(hostPort, "/graphql");

            onGrpc.StatusCode.Should().Be(HttpStatusCode.NotFound,
                "the gRPC port's posture was declared for gRPC alone, not for /graphql, OData or S3");
            (await onGrpc.Content.ReadAsStringAsync()).Should().NotContain("graphql-served");
            // Control: the host listener still serves the host pipeline.
            onHost.StatusCode.Should().Be(HttpStatusCode.OK);
            (await onHost.Content.ReadAsStringAsync()).Should().Be("graphql-served");
        }

        [Fact]
        public async Task Host_urls_still_bind_when_the_grpc_listener_is_added()
        {
            // The gRPC listener is declared in code (KestrelServerOptions.Listen). Kestrel treats
            // code-declared endpoints as replacing the hosting URLs (UseUrls, ASPNETCORE_URLS,
            // --urls), so registering the adapter silently unbound the host's own HTTP port.
            var (host, grpcPort) = await StartAsync(hostListenerViaUrls: true);
            using var _ = host;

            // Kestrel publishes every endpoint it actually bound. Without the carry-over only the
            // gRPC listener is there: the hosting URL was dropped.
            var hostPort = HostPort(host, grpcPort);

            using var http1 = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var response = await http1.GetAsync($"http://127.0.0.1:{hostPort}/graphql");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().Be("graphql-served");
            // ...and the gRPC listener is still there beside it.
            (await PostGrpcAsync(grpcPort, GetWidgets)).Headers.Contains("grpc-status").Should().BeTrue();
        }

        // ---- fixtures --------------------------------------------------------

        /// <summary>
        /// The host listener asks for port 0, so Kestrel picks it at bind time and nothing can take
        /// it first; <see cref="HostPort"/> reads it back. The gRPC port must be known up front
        /// (the isolation keys on it), so only that one is probed, and a lost race is retried.
        /// </summary>
        private static Task<(IHost Host, int GrpcPort)> StartAsync(bool hostListenerViaUrls = false)
            => LoopbackPort.StartWithRetryAsync(async () =>
            {
                var grpcPort = LoopbackPort.Probe();
                return (await StartAsync(hostPort: 0, grpcPort, hostListenerViaUrls), grpcPort);
            });

        /// <summary>The one bound port that is not the gRPC listener's.</summary>
        private static int HostPort(IHost host, int grpcPort)
        {
            var bound = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                .Select(a => BindingAddress.Parse(a).Port)
                .ToList();
            bound.Should().Contain(grpcPort);
            return bound.Where(p => p != grpcPort).Should().ContainSingle(
                "the host listener must bind beside the code-declared gRPC listener").Which;
        }

        private static async Task<IHost> StartAsync(int hostPort, int grpcPort, bool hostListenerViaUrls)
        {
            var model = Task.FromResult(Model());
            var executor = Substitute.For<IQueryIntentExecutor>();
            executor.GetModelAsync(Arg.Any<string?>()).Returns(model);
            executor.GetModelAsync(Arg.Any<string?>(), Arg.Any<IDictionary<string, object?>?>()).Returns(model);

            var builder = WebApplication.CreateBuilder();
            if (hostListenerViaUrls)
            {
                builder.WebHost.UseKestrel();
                builder.WebHost.UseUrls($"http://127.0.0.1:{hostPort}");
            }
            else
            {
                builder.WebHost.UseKestrel(k =>
                    // A code-declared host listener speaking h2c, standing in for a public
                    // HTTPS port that negotiates h2 through ALPN.
                    k.Listen(IPAddress.Loopback, hostPort, l => l.Protocols = HttpProtocols.Http2));
                builder.WebHost.UseUrls();
            }
            builder.Services.AddSingleton(executor);
            builder.Services.AddSingleton(Substitute.For<IMutationIntentExecutor>());
            // Identity from a test header, so a reflection stream can open (the shutdown fact).
            builder.Services.AddSingleton<IBifrostAuthContextFactory, HeaderTestAuthContextFactory>();
            builder.Services.AddBifrostGrpc(o => o.Port = grpcPort);

            var app = builder.Build();
            app.UseRouting();
            // Stands in for UseBifrostQL(): a host middleware serving /graphql.
            app.Use(async (http, next) =>
            {
                if (http.Request.Path == "/graphql")
                {
                    await http.Response.WriteAsync("graphql-served");
                    return;
                }
                await next(http);
            });
            try
            {
                await app.MapBifrostGrpcAsync();
                await app.StartAsync();
                return app;
            }
            catch
            {
                // A lost probe-then-bind race is retried on a fresh port; this host is not.
                await app.DisposeAsync();
                throw;
            }
        }

        private static HttpClient H2Client() => new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) })
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };

        private static async Task<HttpResponseMessage> PostGrpcAsync(int port, string path)
        {
            using var client = H2Client();
            // An empty, uncompressed gRPC frame: [compressed=0][length=0].
            var content = new ByteArrayContent(new byte[5]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{path}")
            {
                Content = content,
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.TryAddWithoutValidation("te", "trailers");
            var response = await client.SendAsync(request);
            await response.Content.ReadAsByteArrayAsync();
            return response;
        }

        private static async Task<HttpResponseMessage> GetAsync(int port, string path)
        {
            using var client = H2Client();
            var response = await client.GetAsync($"http://127.0.0.1:{port}{path}");
            await response.Content.LoadIntoBufferAsync();
            return response;
        }

        private static IDbModel Model()
        {
            var table = Substitute.For<IDbTable>();
            table.GraphQlName.Returns("Widgets");
            table.DbName.Returns("Widgets");
            table.TableSchema.Returns("dbo");
            table.Columns.Returns(new[]
            {
                new ColumnDto { ColumnName = "id", GraphQlName = "id", DataType = "int", IsPrimaryKey = true },
            });
            table.GetMetadataValue(MetadataKeys.Policy.Actions).Returns((string?)null);
            table.GetMetadataValue(MetadataKeys.Policy.ReadDeny).Returns((string?)null);

            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(new[] { table });
            return model;
        }
    }
}
