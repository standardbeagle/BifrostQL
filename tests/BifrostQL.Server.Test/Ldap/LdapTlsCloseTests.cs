using System.IO.Pipelines;
using BifrostQL.Server.Ldap;
using BifrostQL.Server.Pgwire;
using FluentAssertions;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BifrostQL.Server.Test.Ldap
{
    /// <summary>
    /// How a TLS session ends. Disposing an <see cref="System.Net.Security.SslStream"/> that leaves
    /// its transport open flushes the transport. The flush runs under the token that just ended the
    /// session, so it threw <see cref="TaskCanceledException"/> out of the connection handler and
    /// Kestrel logged it as unhandled. These facts run over the production Kestrel glue
    /// (<see cref="DuplexPipeStream"/>): a NetworkStream's flush does nothing and never showed it.
    /// </summary>
    public sealed class LdapTlsCloseTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        private static LdapWireOptions Options() => new()
        {
            ServerCertificate = LdapTestCertificate.Instance,
            // Far beyond every clock advance below, so each fact ends for the reason it names.
            AuthenticationTimeout = TimeSpan.FromDays(1),
            IdleTimeout = TimeSpan.FromDays(1),
        };

        [Fact]
        public async Task A_StartTls_session_whose_connection_closes_ends_without_a_fault()
        {
            var limiter = new LdapConnectionLimiter(1);
            var wire = new PipePair();
            using var connectionClosed = new CancellationTokenSource();
            var options = Options();
            var handler = new LdapConnectionHandler(options, limiter, tls: LdapTlsProvider.Create(options));
            var session = handler.HandleConnectionAsync(wire.Server, connectionClosed.Token);
            await StartTlsAsync(new LdapTestClient(wire.Client));

            connectionClosed.Cancel();

            var act = () => session.WaitAsync(Timeout);
            await act.Should().NotThrowAsync("the peer is gone; that is how a session ends");
            limiter.Count.Should().Be(0);
        }

        [Fact]
        public async Task A_StartTls_session_cut_at_the_pre_auth_deadline_ends_without_a_fault()
        {
            var clock = new FakeTimeProvider();
            var limiter = new LdapConnectionLimiter(1);
            var wire = new PipePair();
            var options = Options();
            options.AuthenticationTimeout = TimeSpan.FromSeconds(30);
            var handler = new LdapConnectionHandler(
                options, limiter, tls: LdapTlsProvider.Create(options), timeProvider: clock);
            var session = handler.HandleConnectionAsync(wire.Server, CancellationToken.None);
            await StartTlsAsync(new LdapTestClient(wire.Client));

            await AdvanceUntilDoneAsync(clock, session, TimeSpan.FromSeconds(31));

            session.IsCompleted.Should().BeTrue();
            session.Exception.Should().BeNull("a peer that never binds is dropped, not a server fault");
            limiter.Count.Should().Be(0);
        }

        [Fact]
        public async Task An_ldaps_session_cut_on_a_stalled_reader_releases_its_slot()
        {
            // The flush at dispose went to the raw transport with no limit of its own, so it waited on
            // the same full window the session had just been cut for.
            var clock = new FakeTimeProvider();
            var limiter = new LdapConnectionLimiter(1);
            var wire = new PipePair(pauseServerAfter: 4096);
            var options = Options();
            options.WriteTimeout = TimeSpan.FromMinutes(1);
            var session = Ldaps(options, limiter, clock).OnConnectedAsync(wire.Connection());
            var client = new LdapTestClient(wire.Client);
            await client.UpgradeToTlsAsync().WaitAsync(Timeout);

            // Far more answers than the window holds, and the client reads none of them.
            await client.SendAsync(Enumerable.Range(1, 1000)
                .SelectMany(id => LdapWire.Message(id, LdapWire.ExtendedRequest("1.2.3.4"))).ToArray()).WaitAsync(Timeout);
            await AdvanceUntilDoneAsync(clock, session, TimeSpan.FromSeconds(61));

            session.IsCompletedSuccessfully.Should().BeTrue("WriteTimeout ends the session and its close");
            limiter.Count.Should().Be(0, "the admission slot is released with the session");
        }

        [Fact]
        public async Task An_ldaps_session_that_ends_sends_close_notify()
        {
            // The pipe stays open, so an end-of-stream at the client can only be close_notify.
            var wire = new PipePair();
            var session = Ldaps(Options(), new LdapConnectionLimiter(1), TimeProvider.System).OnConnectedAsync(wire.Connection());
            var client = new LdapTestClient(wire.Client);
            await client.UpgradeToTlsAsync().WaitAsync(Timeout);

            await client.SendAsync(LdapWire.Message(1, LdapWire.UnbindRequest()));
            await session.WaitAsync(Timeout);

            (await client.ReadResponseAsync().WaitAsync(Timeout)).Should().BeNull();
        }

        // ---- fixture ---------------------------------------------------------

        private static LdapsConnectionHandler Ldaps(LdapWireOptions options, LdapConnectionLimiter limiter, TimeProvider clock)
        {
            var tls = LdapTlsProvider.Create(options)!;
            var session = new LdapConnectionHandler(options, limiter, tls: tls, timeProvider: clock);
            return new LdapsConnectionHandler(options, limiter, tls, session);
        }

        private static async Task StartTlsAsync(LdapTestClient client)
        {
            await client.SendAsync(LdapWire.Message(1, LdapWire.ExtendedRequest(LdapProtocol.StartTlsOid)));
            (await client.ReadResponseAsync().WaitAsync(Timeout))!.ResultCode.Should().Be(LdapResultCode.Success);
            await client.UpgradeToTlsAsync().WaitAsync(Timeout);
            // One answered request over TLS: the server is back in its read loop.
            await client.SendAsync(LdapWire.Message(2, LdapWire.ExtendedRequest("1.2.3.4")));
            (await client.ReadResponseAsync().WaitAsync(Timeout))!.ResultCode.Should().Be(LdapResultCode.UnwillingToPerform);
        }

        // The injected clock decides expiry; the real wait only lets continuations run.
        private static async Task AdvanceUntilDoneAsync(FakeTimeProvider clock, Task session, TimeSpan step)
        {
            for (var poll = 0; poll < 50 && !session.IsCompleted; poll++)
            {
                clock.Advance(step);
                await Task.WhenAny(session, Task.Delay(TimeSpan.FromMilliseconds(100)));
            }
        }

        /// <summary>A connection as Kestrel hands it over: one pipe each way.</summary>
        private sealed class PipePair
        {
            private readonly IDuplexPipe _server;

            public PipePair(int pauseServerAfter = 1 << 20)
            {
                var toServer = new Pipe(new PipeOptions(
                    pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19, useSynchronizationContext: false));
                var toClient = new Pipe(new PipeOptions(
                    pauseWriterThreshold: pauseServerAfter, resumeWriterThreshold: pauseServerAfter / 2, useSynchronizationContext: false));
                _server = new Duplex(toServer.Reader, toClient.Writer);
                Server = new DuplexPipeStream(_server);
                Client = new DuplexPipeStream(new Duplex(toClient.Reader, toServer.Writer));
            }

            public Stream Server { get; }
            public Stream Client { get; }

            public ConnectionContext Connection() => new DefaultConnectionContext { Transport = _server };

            private sealed record Duplex(PipeReader Input, PipeWriter Output) : IDuplexPipe;
        }
    }
}
