using System.Security.Claims;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// AUTH was unlimited: Redis deliberately keeps a connection usable after a failed AUTH so a
    /// client can retry, which on this front door meant one socket could try passwords forever, and
    /// a peer could reconnect for free besides. The LDAP bind path is already bounded on two axes
    /// for exactly this reason — a per-source cap for one client spraying many accounts, and a
    /// per-account cap for many clients hammering one login.
    ///
    /// <para>The refusal must name only the rate limit. Varying it by whether the account exists
    /// would rebuild the enumeration oracle the uniform WRONGPASS reply exists to prevent.</para>
    /// </summary>
    public sealed class RespAuthRateLimitTests
    {
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

        [Fact]
        public async Task Repeated_failures_from_one_source_are_refused_once_the_cap_is_reached()
        {
            var clock = new FakeTimeProvider();
            await using var fixture = await StartAsync(clock, attemptsPerSource: 3);

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await fixture.Client.SendCommandAsync("AUTH", "alice", "wrong");
                Message(await ReplyAsync(fixture)).Should().Be(RespProtocol.WrongPassError);
            }

            // Past the cap the credential is not even resolved — the attempt is refused first, so a
            // sustained guessing loop costs the front door nothing.
            await fixture.Client.SendCommandAsync("AUTH", "alice", "wrong");
            Message(await ReplyAsync(fixture)).Should().Be(RespProtocol.AuthRateLimitedError);

            // The CORRECT password is refused too while the window holds: a limiter that admits a
            // hit is not a limiter.
            await fixture.Client.SendCommandAsync("AUTH", "alice", "s3cret");
            Message(await ReplyAsync(fixture)).Should().Be(RespProtocol.AuthRateLimitedError);

            // A rolled-over window admits attempts again.
            clock.Advance(Window + TimeSpan.FromSeconds(1));
            await fixture.Client.SendCommandAsync("AUTH", "alice", "s3cret");
            (await ReplyAsync(fixture)).Should().BeOfType<RespSimpleString>()
                .Which.Value.Should().Be(RespProtocol.Ok);
        }

        [Fact]
        public async Task The_refusal_is_identical_for_a_known_and_an_unknown_account()
        {
            var clock = new FakeTimeProvider();
            await using var fixture = await StartAsync(clock, attemptsPerSource: 1);

            await fixture.Client.SendCommandAsync("AUTH", "alice", "wrong");
            Message(await ReplyAsync(fixture)).Should().Be(RespProtocol.WrongPassError);

            await fixture.Client.SendCommandAsync("AUTH", "alice", "wrong");
            var known = Message(await ReplyAsync(fixture));

            await fixture.Client.SendCommandAsync("AUTH", "nobody-at-all", "wrong");
            var unknown = Message(await ReplyAsync(fixture));

            known.Should().Be(unknown,
                "a rate-limit refusal that varies by account existence is an enumeration oracle");
            known.Should().Be(RespProtocol.AuthRateLimitedError);
        }

        /// <summary>
        /// Pins the subtype's ACCOUNT axis in isolation. The wire facts above set both caps equal
        /// on a single source, so a <see cref="RespAuthRateLimiter"/> that quietly stopped passing
        /// the account through (admitting with a null account, as pgwire legitimately does) would
        /// stay green on them: the source axis alone still refuses. Many sources hammering ONE
        /// login must trip the account cap while the per-source budget is nowhere near spent.
        /// </summary>
        [Fact]
        public void Per_account_cap_is_enforced_across_sources()
        {
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var limiter = new RespAuthRateLimiter(
                maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 2, window: Window, clock: () => now);

            limiter.TryBegin("10.0.0.1", "victim", out _).Should().BeTrue();
            limiter.TryBegin("10.0.0.2", "victim", out _).Should().BeTrue();
            limiter.TryBegin("10.0.0.3", "victim", out _).Should().BeFalse(
                "the per-account window is at its cap although no source has spent its budget");
            limiter.TryBegin("10.0.0.3", "other", out _).Should().BeTrue(
                "the account cap is per login, not per source: a different login from the same source is admitted");
        }

        /// <summary>
        /// The account name is attacker-controlled and arrives before authentication; a frame may
        /// carry one close to 1 MiB. Tracked raw, every admitted attempt with a fresh long name
        /// pinned that many bytes in the counter map for a whole window. The tracked key must cost
        /// a fixed size whatever the name's length, while two spellings that differ only past the
        /// first megabyte still count separately.
        /// </summary>
        [Fact]
        public void A_huge_account_name_is_tracked_under_a_fixed_size_key()
        {
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var limiter = new RespAuthRateLimiter(
                maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 1, window: Window, clock: () => now);
            var huge = new string('u', 1 << 20);

            limiter.TryBegin("10.0.0.1", huge + "a", out _).Should().BeTrue();
            limiter.TryBegin("10.0.0.2", huge + "b", out _).Should().BeTrue(
                "a different account name has its own window, however long the shared prefix");
            limiter.TryBegin("10.0.0.3", huge + "a", out _).Should().BeFalse(
                "the same account name maps to the same window");

            limiter.TrackedKeys.Should().OnlyContain(k => k.Length <= 2 + "10.0.0.1|".Length + 64,
                "an account key is stored as a fixed-size digest, never the raw wire string");
        }

        [Fact]
        public async Task Connections_with_no_known_address_share_one_source_budget()
        {
            // With no peer address each connection was its own bucket ("conn:{id}"), so a peer
            // spent its per-source budget, reconnected, and had a fresh one. Two connections on one
            // handler, the per-source cap at 1 and the per-account cap far above it: the second
            // connection's first attempt is refused, which only a shared bucket can do.
            var clock = new FakeTimeProvider();
            var options = new RespWireOptions
            {
                AllowCleartextAuth = true,
                AuthenticationTimeout = TimeSpan.FromHours(1),
                MaxAuthAttemptsPerSource = 1,
                MaxAuthAttemptsPerAccount = 100,
                AuthRateLimitWindow = Window,
            };
            var store = new FakeRespCredentialStore().Add(
                "alice", "s3cret",
                new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, "user-alice") }, "resp")));
            var handler = new RespConnectionHandler(
                store, BifrostAuthContextFactory.Instance, RespFixture.EmptyServices(), options,
                dataHandlers: null, logger: null, timeProvider: clock);
            var first = new StalledReaderTransport();
            var second = new StalledReaderTransport();
            var auth = System.Text.Encoding.ASCII.GetBytes("*3\r\n$4\r\nAUTH\r\n$5\r\nalice\r\n$5\r\nwrong\r\n");

            using var stop = new CancellationTokenSource();
            var firstSession = handler.HandleConnectionAsync(first.ServerStream, stop.Token, source: null);
            await first.SendAsync(auth);
            var firstReply = System.Text.Encoding.ASCII.GetString(await first.ReadAvailableAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            var secondSession = handler.HandleConnectionAsync(second.ServerStream, stop.Token, source: null);
            await second.SendAsync(auth);
            var secondReply = System.Text.Encoding.ASCII.GetString(await second.ReadAvailableAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            stop.Cancel();
            await Task.WhenAll(firstSession, secondSession).WaitAsync(TimeSpan.FromSeconds(10));

            firstReply.Should().Be($"-{RespProtocol.WrongPassError}\r\n");
            secondReply.Should().Be($"-{RespProtocol.AuthRateLimitedError}\r\n",
                "a reconnect from an unknown address draws on the same per-source budget");
        }

        [Fact]
        public async Task Sign_ins_do_not_use_up_the_window()
        {
            await using var fixture = await StartAsync(new FakeTimeProvider(), attemptsPerSource: 3);

            for (var signIn = 1; signIn <= 10; signIn++)
            {
                await fixture.Client.SendCommandAsync("AUTH", "alice", "s3cret");
                (await ReplyAsync(fixture)).Should().BeOfType<RespSimpleString>($"sign-in {signIn} has the right password");
            }
        }

        [Fact]
        public async Task Failures_from_other_addresses_do_not_refuse_an_address_that_signed_in()
        {
            var handler = Handler(AliceStore(), new RespWireOptions { MaxAuthAttemptsPerAccount = 2 });
            (await AuthOnceAsync(handler, "10.0.0.1", "s3cret")).Should().Be("+OK\r\n");

            for (var i = 0; i < 120; i++)
                await AuthOnceAsync(handler, $"10.1.0.{i}", "wrong");

            (await AuthOnceAsync(handler, "10.2.0.1", "s3cret")).Should().Contain("too many authentication attempts",
                "the failures fill the account's window for an address that has not signed in");
            (await AuthOnceAsync(handler, "10.0.0.1", "s3cret")).Should().Be("+OK\r\n");
        }

        [Theory]
        [InlineData(2, 100, "10.0.0.1", "10.0.0.1")]
        [InlineData(100, 2, "10.0.0.2", "10.0.0.3")]
        public async Task Account_names_that_differ_only_in_case_share_one_count(
            int perAccount, int perAccountAcrossSources, string second, string third)
        {
            var handler = Handler(AliceStore(), new RespWireOptions
            {
                MaxAuthAttemptsPerAccount = perAccount,
                MaxAuthAttemptsPerAccountAcrossSources = perAccountAcrossSources,
            });

            (await AuthOnceAsync(handler, "10.0.0.1", "wrong")).Should().Contain(RespProtocol.WrongPassError);
            (await AuthOnceAsync(handler, second, "wrong", user: "ALICE")).Should().Contain(RespProtocol.WrongPassError);

            (await AuthOnceAsync(handler, third, "wrong", user: "Alice")).Should().Contain(RespProtocol.AuthRateLimitedError);
            (await AuthOnceAsync(handler, third, "wrong", user: "bob")).Should().Contain(RespProtocol.WrongPassError,
                "another account has its own count");
        }

        [Fact]
        public async Task A_sign_in_is_remembered_for_the_exact_account_name()
        {
            var store = AliceStore().Add("Alice", "other", new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, "user-other-alice") }, "resp")));
            var handler = Handler(store, new RespWireOptions { MaxAuthAttemptsPerAccountAcrossSources = 2 });
            (await AuthOnceAsync(handler, "10.0.0.1", "other", user: "Alice")).Should().Be("+OK\r\n");

            await AuthOnceAsync(handler, "10.1.0.1", "wrong");
            await AuthOnceAsync(handler, "10.1.0.2", "wrong");

            (await AuthOnceAsync(handler, "10.0.0.1", "s3cret")).Should().Contain(RespProtocol.AuthRateLimitedError,
                "the address has signed in to Alice, which is another account than alice");
            (await AuthOnceAsync(handler, "10.0.0.1", "other", user: "Alice")).Should().Be("+OK\r\n");
        }

        [Theory]
        [InlineData(typeof(TimeoutException))]
        [InlineData(typeof(OperationCanceledException))]
        public async Task An_unreachable_credential_store_uses_up_no_window(Type fault)
        {
            var store = new FaultingStore(AliceStore()) { Fault = (Exception)Activator.CreateInstance(fault)! };
            var handler = Handler(store, new RespWireOptions { MaxAuthAttemptsPerAccount = 2, MaxAuthAttemptsPerSource = 2 });
            for (var i = 0; i < 5; i++)
            {
                // No reply: the session ends, with the store's exception or, when cancelled, quietly.
                var transport = new StalledReaderTransport();
                var session = handler.HandleConnectionAsync(transport.ServerStream, CancellationToken.None, source: "10.0.0.1");
                await transport.SendAsync("*3\r\n$4\r\nAUTH\r\n$5\r\nalice\r\n$6\r\ns3cret\r\n"u8.ToArray());
                (await Task.WhenAny(session, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(session);
                _ = session.Exception;
            }
            store.Lookups.Should().Be(5);

            store.Fault = null;

            (await AuthOnceAsync(handler, "10.0.0.1", "s3cret")).Should().Be("+OK\r\n");
        }

        // ---- fixtures --------------------------------------------------------

        private static Task<RespFixture> StartAsync(TimeProvider clock, int attemptsPerSource)
        {
            var store = new FakeRespCredentialStore().Add(
                "alice", "s3cret",
                new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, "user-alice") }, "resp")));

            var options = new RespWireOptions
            {
                AllowCleartextAuth = true, // the loopback test transport is not TLS
                // The pre-auth and write deadlines share this test's clock, and the window rollover
                // below jumps 61 seconds; a real budget here would close the connection for reasons
                // that have nothing to do with the limiter under test. The write deadline (1 minute
                // by default) is armed per reply and disarmed after its flush, which can land after
                // the client has read the reply: under a loaded full run the jump fired it and the
                // next read found the connection closed.
                AuthenticationTimeout = TimeSpan.FromHours(1),
                WriteTimeout = TimeSpan.FromHours(1),
                MaxAuthAttemptsPerSource = attemptsPerSource,
                MaxAuthAttemptsPerAccount = attemptsPerSource,
                AuthRateLimitWindow = Window,
            };

            return RespFixture.StartAsync(store, RespFixture.EmptyServices(), options, clock);
        }

        private static FakeRespCredentialStore AliceStore() => new FakeRespCredentialStore().Add(
            "alice", "s3cret",
            new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, "user-alice") }, "resp")));

        private static RespConnectionHandler Handler(IRespCredentialStore store, RespWireOptions options)
        {
            options.AllowCleartextAuth = true; // the test transport is not TLS
            return new RespConnectionHandler(
                store, BifrostAuthContextFactory.Instance, RespFixture.EmptyServices(), options);
        }

        /// <summary>One connection from <paramref name="source"/> that sends one AUTH; returns the raw
        /// reply, or throws what ended the connection.</summary>
        private static async Task<string> AuthOnceAsync(
            RespConnectionHandler handler, string source, string password, string user = "alice")
        {
            var transport = new StalledReaderTransport();
            using var stop = new CancellationTokenSource();
            var session = handler.HandleConnectionAsync(transport.ServerStream, stop.Token, source: source);
            await transport.SendAsync(System.Text.Encoding.ASCII.GetBytes(
                $"*3\r\n$4\r\nAUTH\r\n${user.Length}\r\n{user}\r\n${password.Length}\r\n{password}\r\n"));
            var reply = transport.ReadAvailableAsync();
            await (await Task.WhenAny(reply, session)).WaitAsync(TimeSpan.FromSeconds(10));
            var answer = System.Text.Encoding.ASCII.GetString(await reply.WaitAsync(TimeSpan.FromSeconds(10)));
            stop.Cancel();
            await session.WaitAsync(TimeSpan.FromSeconds(10));
            return answer;
        }

        private sealed class FaultingStore(IRespCredentialStore inner) : IRespCredentialStore
        {
            public Exception? Fault { get; set; }
            public int Lookups { get; private set; }

            public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken)
            {
                Lookups++;
                return Fault is { } fault ? throw fault : inner.FindAsync(username, cancellationToken);
            }
        }

        private static string Message(RespValue? reply) =>
            reply.Should().BeOfType<RespError>().Subject.Message;

        private static Task<RespValue?> ReplyAsync(RespFixture fixture) =>
            fixture.Client.ReadReplyAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
