using System.Security.Claims;
using System.Text;
using System.Net.Sockets;
using BifrostQL.Server;
using BifrostQL.Server.Ldap;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BifrostQL.Server.Test.Ldap
{
    /// <summary>
    /// End-to-end bind tests over a real loopback socket, proving the authenticator is wired into the
    /// connection loop: a valid simple bind answers Success, every failure answers the SAME uniform
    /// invalidCredentials on the wire, and the connection stays usable for retry. The codec-only
    /// listener (no authenticator) still refuses binds with unwillingToPerform — covered by
    /// <see cref="LdapConnectionHandlerTests"/>.
    /// </summary>
    public sealed class LdapBindWireTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        private sealed class Hasher : ILdapPasswordHasher
        {
            public string DecoyHash => "hash:$decoy$";
            public bool Verify(ReadOnlySpan<byte> password, string passwordHash) =>
                passwordHash != DecoyHash && passwordHash == "hash:" + Encoding.UTF8.GetString(password);
        }

        private sealed class Store : ILdapCredentialStore
        {
            public Task<LdapCredentialRecord?> FindAsync(string bindDn, CancellationToken ct)
            {
                if (!string.Equals(bindDn, "uid=alice", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<LdapCredentialRecord?>(null);
                var principal = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.Name, "alice") }, "ldap"));
                return Task.FromResult<LdapCredentialRecord?>(
                    new LdapCredentialRecord("hash:s3cret", principal, Enabled: true));
            }
        }

        private sealed class Factory : IBifrostAuthContextFactory
        {
            public IDictionary<string, object?> CreateUserContext(HttpContext context)
            {
                var sub = context.User.FindFirst(ClaimTypes.Name)?.Value;
                return string.IsNullOrEmpty(sub)
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?> { ["sub"] = sub };
            }

            public IDictionary<string, object?> CreateUserContext(HttpContext context, IDictionary<string, object?> existing)
                => CreateUserContext(context);
        }

        private static LdapBindAuthenticator Authenticator(LdapWireOptions? options = null) =>
            new(new Store(), new Hasher(), new Factory(), options ?? new LdapWireOptions());

        /// <summary>
        /// Waits for the server to close a connection whose deadline the TEST drives, advancing
        /// <paramref name="clock"/> PER POLL. One advance is not enough: the read timer is armed
        /// after the slot is taken, so an advance that lands ahead of it never fires it.
        /// </summary>
        private static async Task<LdapResponse?> CloseAfterDeadlineAsync(
            LdapFixture fixture, FakeTimeProvider clock)
        {
            var closed = fixture.Client.ReadResponseAsync();
            for (var tick = 0; tick < 40 && !closed.IsCompleted; tick++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                await Task.Delay(50);
            }
            return await closed.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private static async Task<LdapResponse> ReadAsync(LdapFixture fixture)
        {
            var response = await fixture.Client.ReadResponseAsync().WaitAsync(Timeout);
            response.Should().NotBeNull();
            return response!;
        }

        [Fact]
        public async Task ValidSimpleBind_AnswersSuccess_ConnectionStaysOpen()
        {
            await using var fixture = await LdapFixture.StartAsync(authenticator: Authenticator(), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "uid=alice", password: "s3cret")));
            var response = await ReadAsync(fixture);

            response.MessageId.Should().Be(1);
            response.OpTag.Should().Be(LdapProtocol.BindResponse);
            response.ResultCode.Should().Be(LdapResultCode.Success);

            // Still usable after a successful bind.
            await fixture.Client.SendAsync(LdapWire.Message(2, LdapWire.SearchRequest()));
            (await ReadAsync(fixture)).MessageId.Should().Be(2);
        }

        [Theory]
        [InlineData("uid=ghost", "whatever")] // unknown DN
        [InlineData("uid=alice", "wrong")]    // wrong password
        public async Task FailedSimpleBind_AnswersUniform_InvalidCredentials_ConnectionStaysOpen(string dn, string password)
        {
            await using var fixture = await LdapFixture.StartAsync(authenticator: Authenticator(), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(9, LdapWire.BindRequest(name: dn, password: password)));
            var response = await ReadAsync(fixture);

            response.OpTag.Should().Be(LdapProtocol.BindResponse);
            response.ResultCode.Should().Be(LdapResultCode.InvalidCredentials,
                "every failure class is byte-identical on the wire");

            // A failed bind leaves the connection open for a retry.
            await fixture.Client.SendAsync(LdapWire.Message(10, LdapWire.BindRequest(name: "uid=alice", password: "s3cret")));
            var retry = await ReadAsync(fixture);
            retry.MessageId.Should().Be(10);
            retry.ResultCode.Should().Be(LdapResultCode.Success);
        }

        [Fact]
        public async Task FailedRebind_ResetsTheSessionToAnonymous()
        {
            // RFC 4511 §4.2.1: a failed Bind leaves the session ANONYMOUS — it must not keep the
            // identity an earlier successful bind established, or a client that fat-fingers a
            // rebind keeps operating (and being authorized) as the previous identity.
            var options = new LdapWireOptions { AnonymousBindEnabled = true };
            await using var fixture = await LdapFixture.StartAsync(options, authenticator: Authenticator(options), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "uid=alice", password: "s3cret")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.Success);

            await fixture.Client.SendAsync(LdapWire.Message(2, LdapWire.BindRequest(name: "uid=alice", password: "wrong")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.InvalidCredentials);

            // After the failed rebind the session is anonymous: a directory-data search takes the
            // anonymous rights-refusal, NOT the credentialed path (which, with no search executor
            // on this fixture, would answer unwillingToPerform).
            await fixture.Client.SendAsync(LdapWire.Message(3, LdapWire.SearchRequest(baseObject: "dc=example,dc=com")));
            var response = await ReadAsync(fixture);
            response.ResultCode.Should().Be(LdapResultCode.InsufficientAccessRights,
                "a failed rebind resets the session to anonymous (RFC 4511 §4.2.1)");
        }

        [Fact]
        public async Task RateLimitedBind_IsByteIdenticalToABadCredential_OnTheWire()
        {
            // The per-account cap is a hardening measure, not a signal. If a rate-limited attempt
            // answered differently from a wrong password, an attacker would learn exactly when it
            // tripped — and, worse, could distinguish a REAL account (which has a per-account
            // counter to trip) from an unknown one. The cap must be invisible on the wire.
            var options = new LdapWireOptions
            {
                MaxBindAttemptsPerAccount = 2,
                MaxBindAttemptsPerSource = 1000,
                BindRateLimitWindow = TimeSpan.FromMinutes(5),
                AuthenticationTimeout = TimeSpan.FromSeconds(30),
            };
            await using var fixture = await LdapFixture.StartAsync(options, authenticator: Authenticator(options), tls: true);

            var codes = new List<LdapResultCode?>();
            for (var attempt = 1; attempt <= 4; attempt++)
            {
                await fixture.Client.SendAsync(LdapWire.Message(
                    attempt, LdapWire.BindRequest(name: "uid=alice", password: "wrong")));
                var response = await ReadAsync(fixture);
                response.OpTag.Should().Be(LdapProtocol.BindResponse);
                codes.Add(response.ResultCode);
            }

            // Attempts 1-2 are verified and fail; 3-4 are refused by the cap before any hash work.
            codes.Should().AllBeEquivalentTo(LdapResultCode.InvalidCredentials,
                "a tripped rate limit is indistinguishable from a wrong password");

            // And the cap really did trip: the CORRECT password is now refused too, which it
            // would not be if the counter had never reached its bound.
            await fixture.Client.SendAsync(LdapWire.Message(
                5, LdapWire.BindRequest(name: "uid=alice", password: "s3cret")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.InvalidCredentials,
                "the account is rate limited, so even a valid credential is refused");
        }

        [Fact]
        public async Task UnauthenticatedConnection_IsClosed_AtThePreAuthDeadline()
        {
            // A peer holds an admission slot from ACCEPT. Failing binds is traffic, so the idle
            // timeout never fires — without a pre-auth deadline such a peer keeps its slot for the
            // whole idle window while never authenticating.
            //
            // Driven by an injected clock, not a real sleep: the timeouts here are minutes, far
            // outside this test's own wait budget, so only the fake provider can fire them
            // (invariant 15 — a deadline fact under the parallel gate has no excuse to sleep).
            var clock = new FakeTimeProvider();
            var options = new LdapWireOptions
            {
                AuthenticationTimeout = TimeSpan.FromMinutes(10),
                // Far above the pre-auth timeout AND above everything the poll loop advances, so
                // the PRE-AUTH deadline is the only thing that can close this connection.
                IdleTimeout = TimeSpan.FromHours(4),
            };
            await using var fixture = await LdapFixture.StartAsync(
                options, authenticator: Authenticator(options), tls: true, timeProvider: clock);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "uid=alice", password: "wrong")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.InvalidCredentials);

            (await CloseAfterDeadlineAsync(fixture, clock))
                .Should().BeNull("a connection that has not authenticated is closed at the pre-auth deadline");
        }

        [Fact]
        public async Task SilentPeer_IsClosed_ByTheInjectedClock_NotTheWallClock()
        {
            // A peer that connects and sends NOTHING holds an admission slot taken at accept, so
            // the per-read pre-auth timer is the only thing that reclaims it. That timer must be
            // driven by the injected TimeProvider: armed with a wall-clock CancelAfter instead,
            // the seam this front door advertises is decorative, and every silent-peer fact has
            // to sleep real time (the flake invariant 15 records biting LDAP M17 twice).
            //
            // The REAL timeout is ten minutes — far beyond this test's own few-second wait budget —
            // so nothing but the fake provider can fire it. A wall-clock timer therefore HANGS here
            // rather than closing late, which is the RED signature.
            var clock = new FakeTimeProvider();
            var options = new LdapWireOptions
            {
                AuthenticationTimeout = TimeSpan.FromMinutes(10),
                // Far above the pre-auth timeout AND above everything the poll loop advances, so
                // the PRE-AUTH deadline is the only thing that can close this connection.
                IdleTimeout = TimeSpan.FromHours(4),
            };
            await using var fixture = await LdapFixture.StartAsync(
                options, authenticator: Authenticator(options), tls: true, timeProvider: clock);

            (await CloseAfterDeadlineAsync(fixture, clock))
                .Should().BeNull("a silent peer's read deadline must be driven by the injected clock");
        }

        [Fact]
        public async Task AnonymousSession_IsClosed_AtItsSessionDeadline()
        {
            // An admitted anonymous bind sets Authenticated = true, which used to retire the
            // pre-auth deadline entirely: a credential-less peer could then hold an admission slot
            // forever by sending an occasional RootDSE probe (traffic defeats the idle timeout).
            // An anonymous session gets a short lifetime instead — the same AuthenticationTimeout,
            // measured from the bind — after which the server closes the connection.
            var clock = new FakeTimeProvider();
            var options = new LdapWireOptions
            {
                AnonymousBindEnabled = true,
                AuthenticationTimeout = TimeSpan.FromMinutes(10),
                // Far above the pre-auth timeout AND above everything the poll loop advances, so
                // the PRE-AUTH deadline is the only thing that can close this connection.
                IdleTimeout = TimeSpan.FromHours(4),
            };
            await using var fixture = await LdapFixture.StartAsync(
                options, authenticator: Authenticator(options), tls: true, timeProvider: clock);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "", password: "")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.Success);

            // Within the lifetime the session answers normally (the RootDSE is the anonymous
            // surface). Asserted BEFORE the clock moves, so "in window" is a fact about the
            // deadline rather than about how fast this box runs.
            await fixture.Client.SendAsync(LdapWire.Message(2, LdapWire.SearchRequest(baseObject: "")));
            (await ReadAsync(fixture)).MessageId.Should().Be(2);

            // Past it, the server closes: the client observes EOF, not a hang.
            (await CloseAfterDeadlineAsync(fixture, clock))
                .Should().BeNull("an anonymous session expires at its deadline; it must not hold a slot forever");
        }

        [Fact]
        public async Task AnonymousRebinds_DoNotExtendTheSessionDeadline()
        {
            // Anonymous binds are not rate limited (they carry no secret), so if each successful
            // anonymous bind re-armed the deadline, a credential-less peer would hold an admission
            // slot forever by re-binding anonymously every few seconds — the M17 vector, one
            // message type over. The deadline is fixed at ACCEPT: re-binding anonymously past it
            // observes the close, not a fresh window.
            //
            // The deadline is driven by an injected clock the TEST advances, so the fact does not
            // depend on wall-clock scheduling under the parallel epic gate (the 600 ms timeout vs
            // 3×400 ms delays of the wall-clock version left a ~200 ms margin that a loaded box
            // could shift — the flake this rewrite removes). Each re-bind lands at +400 ms of the
            // PREVIOUS bind, inside any per-bind sliding window, while the cumulative 1600 ms is
            // past the accept-time 600 ms deadline: a sliding deadline answers all four binds and
            // stays open (RED), the fixed deadline closes the connection.
            // A manually advanced TimeProvider, so a deadline fact is driven by the TEST, not by
            // the wall clock of a box running the parallel epic gate. TimeProvider is the seam the
            // shared session host takes (invariant 15), so the fake drives the real timer here.
            var clock = new FakeTimeProvider();
            var options = new LdapWireOptions
            {
                AnonymousBindEnabled = true,
                AuthenticationTimeout = TimeSpan.FromMilliseconds(600),
                IdleTimeout = TimeSpan.FromSeconds(30),
            };
            await using var fixture = await LdapFixture.StartAsync(
                options, authenticator: Authenticator(options), tls: true, timeProvider: clock);

            LdapResponse? response = null;
            for (var messageId = 1; messageId <= 4; messageId++)
            {
                if (messageId > 1)
                    clock.Advance(TimeSpan.FromMilliseconds(400));
                try
                {
                    await fixture.Client.SendAsync(LdapWire.Message(messageId, LdapWire.BindRequest(name: "", password: "")));
                }
                catch (IOException)
                {
                    response = null; // the server already closed the connection
                    break;
                }
                try
                {
                    response = await fixture.Client.ReadResponseAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
                {
                    // The deadline timer fires on another thread after Advance. When it closes the
                    // socket after this bind reached the server's receive buffer but before it was
                    // read, TCP answers with RST instead of FIN, so the close shows up here as a
                    // reset rather than EOF. Either way the server closed without answering.
                    response = null;
                    break;
                }
                if (response is null)
                    break;
            }

            response.Should().BeNull(
                "the session deadline is fixed at accept; an anonymous re-bind must not re-arm it");
        }

        [Fact]
        public async Task AuthenticatedConnection_SurvivesPastThePreAuthDeadline()
        {
            // The deadline reclaims slots from UNAUTHENTICATED peers only; an authenticated session is
            // a legitimate client session, bounded thereafter by the idle timeout.
            // The clock is injected here too, so "past the deadline" is an advance rather than a
            // sleep. The idle timeout is left well beyond the advance: after a credentialed bind
            // the read is bounded by the IDLE window, and moving the clock past that instead
            // would close the connection for the wrong reason and make the fact meaningless.
            // The advance happens the moment Success is read, so the server must have retired the
            // deadline before it wrote Success: retired after the write, the advance could fire the
            // still-armed timer first, and the search reply's write (bounded by that deadline) then
            // failed and closed the session — the second response read null.
            var clock = new FakeTimeProvider();
            var options = new LdapWireOptions
            {
                AuthenticationTimeout = TimeSpan.FromMinutes(10),
                IdleTimeout = TimeSpan.FromHours(4),
                // Beyond the advance too. Each write arms the write timer and stands it down once
                // the flush returns; the client can read Success before the server stands it down,
                // and on an injected clock a 30-minute jump then fires a 1-minute timer that real
                // time never could, closing the session for a reason this fact is not about.
                WriteTimeout = TimeSpan.FromDays(1),
            };
            await using var fixture = await LdapFixture.StartAsync(
                options, authenticator: Authenticator(options), tls: true, timeProvider: clock);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "uid=alice", password: "s3cret")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.Success);

            clock.Advance(TimeSpan.FromMinutes(30));

            await fixture.Client.SendAsync(LdapWire.Message(2, LdapWire.SearchRequest(baseObject: "dc=example,dc=com")));
            (await ReadAsync(fixture)).MessageId.Should().Be(2, "an authenticated session outlives the pre-auth deadline");
        }

        [Fact]
        public async Task AnonymousBind_DefaultOff_AnswersInvalidCredentials()
        {
            await using var fixture = await LdapFixture.StartAsync(authenticator: Authenticator(), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(3, LdapWire.BindRequest(name: "", password: "")));
            var response = await ReadAsync(fixture);

            response.OpTag.Should().Be(LdapProtocol.BindResponse);
            response.ResultCode.Should().Be(LdapResultCode.InvalidCredentials);
        }

        [Fact]
        public async Task AnonymousBind_WhenEnabled_AnswersSuccess()
        {
            await using var fixture = await LdapFixture.StartAsync(
                authenticator: Authenticator(new LdapWireOptions { AnonymousBindEnabled = true }), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(4, LdapWire.BindRequest(name: "", password: "")));
            var response = await ReadAsync(fixture);

            response.OpTag.Should().Be(LdapProtocol.BindResponse);
            response.ResultCode.Should().Be(LdapResultCode.Success);
        }

        [Fact]
        public async Task AnonymousSession_SearchingDirectoryData_IsRefused_InsufficientAccessRights()
        {
            // Criterion 4's second half: an ADMITTED anonymous session reads only the RootDSE and the
            // subschema. A data-scoped base is refused for lack of rights — a session-state decision,
            // distinct from the listener-wide "search is not enabled" refusal.
            var options = new LdapWireOptions { AnonymousBindEnabled = true };
            await using var fixture = await LdapFixture.StartAsync(options, authenticator: Authenticator(options), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "", password: "")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.Success);

            await fixture.Client.SendAsync(LdapWire.Message(2, LdapWire.SearchRequest(baseObject: "dc=example,dc=com")));
            var response = await ReadAsync(fixture);

            response.OpTag.Should().Be(LdapProtocol.SearchResultDone);
            response.ResultCode.Should().Be(LdapResultCode.InsufficientAccessRights,
                "an anonymous session may not reach directory data");
        }

        [Theory]
        [InlineData("")]              // RootDSE
        [InlineData("cn=subschema")]  // subschema subentry
        [InlineData("CN=SubSchema")]  // DNs are case-insensitive
        public async Task AnonymousSession_ReadingDiscoverySurface_IsNotRefusedForRights(string baseObject)
        {
            var options = new LdapWireOptions { AnonymousBindEnabled = true };
            await using var fixture = await LdapFixture.StartAsync(options, authenticator: Authenticator(options), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "", password: "")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.Success);

            await fixture.Client.SendAsync(LdapWire.Message(2, LdapWire.SearchRequest(baseObject: baseObject)));
            var response = await ReadAsync(fixture);

            // Search execution itself arrives with the search slice; what is pinned here is that the
            // discovery surface is NOT the rights-refused path an anonymous data search takes.
            response.ResultCode.Should().Be(LdapResultCode.UnwillingToPerform);
        }

        [Fact]
        public async Task CredentialedSession_SearchingDirectoryData_IsNotRefusedForRights()
        {
            // The restriction is anonymous-specific: an authenticated identity is not rights-refused
            // here (its data access is the search slice's policy decision, not this gate's).
            await using var fixture = await LdapFixture.StartAsync(authenticator: Authenticator(), tls: true);

            await fixture.Client.SendAsync(LdapWire.Message(1, LdapWire.BindRequest(name: "uid=alice", password: "s3cret")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.Success);

            await fixture.Client.SendAsync(LdapWire.Message(2, LdapWire.SearchRequest(baseObject: "dc=example,dc=com")));
            (await ReadAsync(fixture)).ResultCode.Should().Be(LdapResultCode.UnwillingToPerform);
        }
    }
}
