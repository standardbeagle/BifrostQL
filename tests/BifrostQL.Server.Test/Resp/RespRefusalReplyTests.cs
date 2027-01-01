using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using BifrostQL.Server.Resp;
using BifrostQL.Tests.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// An over-cap cleartext peer reads <c>-ERR max number of clients reached</c>, on a REAL Kestrel
    /// listener. A real client sends its first command at once; closing a socket with that command
    /// unread resets the connection and takes the reply with it.
    /// </summary>
    public sealed class RespRefusalReplyTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
        private const string Refusal = "-ERR max number of clients reached\r\n";

        [Fact]
        public async Task A_refused_client_that_sends_a_command_at_once_reads_the_refusal()
        {
            var (host, port) = await StartOnAFreePortAsync();
            using var _ = host;
            using var holder = await ConnectAndHoldTheOnlySlotAsync(host, port);

            // More than one attempt: whether the reply outruns the reset is a race.
            for (var i = 0; i < 20; i++)
            {
                using var refused = new TcpClient();
                await refused.ConnectAsync(IPAddress.Loopback, port);
                var stream = refused.GetStream();
                await stream.WriteAsync("*1\r\n$4\r\nPING\r\n"u8.ToArray());
                await Task.Delay(20);

                (await ReadToEndAsync(stream)).Should().Be(Refusal, $"attempt {i + 1}");
            }
        }

        [Fact]
        public async Task Refused_clients_that_never_close_are_closed_by_the_server()
        {
            var (host, port) = await StartOnAFreePortAsync();
            using var _ = host;
            using var holder = await ConnectAndHoldTheOnlySlotAsync(host, port);

            var refused = new List<TcpClient>();
            try
            {
                for (var i = 0; i < 64; i++)
                {
                    var client = new TcpClient();
                    try
                    {
                        await client.ConnectAsync(IPAddress.Loopback, port);
                    }
                    catch (SocketException)
                    {
                        // Past MaxPendingRefusals the server aborts the socket at once, unread and
                        // unanswered, and on loopback that reset can arrive before this connect
                        // completes. That is the bare close this test allows, not a failure.
                        client.Dispose();
                        continue;
                    }
                    refused.Add(client);
                }

                // Every one ends without the client doing anything, with the reply or a bare close.
                var replies = await Task.WhenAll(refused.Select(c => ReadToEndAsync(c.GetStream())));

                replies.Should().OnlyContain(r => r == Refusal || r == string.Empty);
                host.Services.GetRequiredService<RespConnectionLimiter>().Count.Should().Be(1);
            }
            finally
            {
                refused.ForEach(c => c.Dispose());
            }
        }

        /// <summary>Everything the server sends until it closes; a reset ends the text where it stood.</summary>
        private static async Task<string> ReadToEndAsync(NetworkStream stream)
        {
            using var deadline = new CancellationTokenSource(Wait);
            var text = new StringBuilder();
            var buffer = new byte[256];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, deadline.Token)) > 0)
                    text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            catch (IOException)
            {
            }
            return text.ToString();
        }

        private static async Task<TcpClient> ConnectAndHoldTheOnlySlotAsync(IHost host, int port)
        {
            var holder = new TcpClient();
            await holder.ConnectAsync(IPAddress.Loopback, port);
            var limiter = host.Services.GetRequiredService<RespConnectionLimiter>();
            var until = DateTime.UtcNow + Wait;
            while (limiter.Count != 1 && DateTime.UtcNow < until)
                await Task.Delay(10);
            limiter.Count.Should().Be(1);
            return holder;
        }

        private static Task<(IHost Host, int Port)> StartOnAFreePortAsync()
            => LoopbackPort.StartWithRetryAsync(async () =>
            {
                var port = LoopbackPort.Probe();
                return (await StartAsync(port), port);
            });

        private static async Task<IHost> StartAsync(int port)
        {
            var store = new FakeRespCredentialStore().Add("alice", "s3cret", new ClaimsPrincipal(
                new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user-alice") }, "resp")));
            var host = new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseKestrel();
                web.UseUrls();
                web.ConfigureServices(services =>
                {
                    services.AddSingleton<IRespCredentialStore>(store);
                    services.AddSingleton<IBifrostAuthContextFactory>(BifrostAuthContextFactory.Instance);
                    services.AddBifrostResp(o =>
                    {
                        o.Port = port;
                        o.MaxConnections = 1;
                        o.AllowCleartextAuth = true;
                    });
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
    }
}
