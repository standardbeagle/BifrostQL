using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Pgwire;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test.Pgwire
{
    /// <summary>
    /// End-to-end handshake + authentication tests for the pgwire front door, driven
    /// over a real loopback socket with a hand-written frontend. Proves TLS negotiation,
    /// both auth methods, and — the load-bearing security facts — that a login only
    /// becomes a ready session when it projects to a real Bifrost identity, and is
    /// rejected (never anonymous) otherwise.
    /// </summary>
    public sealed class PgConnectionHandlerTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        [Fact]
        public async Task SslRequest_ThenCleartext_ValidIdentity_ReachesReadyForQuery()
        {
            // Arrange: a TLS-capable front door with a valid tenant login.
            var cert = CreateSelfSignedCert();
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, ServerCertificate = cert });

            // Act: negotiate TLS, authenticate, read to completion.
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.NegotiateTlsAsync();
            await client.SendStartupAsync("alice");
            await client.DoCleartextAsync("s3cret");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert: TLS negotiated + authenticated through to ReadyForQuery.
            result.ReadyForQuery.Should().BeTrue();
            result.WasRejected.Should().BeFalse();
        }

        [Fact]
        public async Task SslRequest_AfterTlsIsEstablished_IsRefused_NotNegotiatedAgain()
        {
            var cert = CreateSelfSignedCert();
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, ServerCertificate = cert });

            var client = new PgHandshakeClient(fixture.ClientStream);
            // Control: the first SSLRequest on the raw socket is accepted ('S').
            await client.NegotiateTlsAsync();

            // A second SSLRequest inside the TLS session must not start TLS-in-TLS.
            var first = await client.SendSslRequestAndReadFirstByteAsync().WaitAsync(Timeout);

            ((char)first).Should().Be('E', "a repeat SSLRequest is refused with an ErrorResponse, never answered 'S'");
            var body = await client.ReadBodyAfterTypeAsync().WaitAsync(Timeout);
            PgHandshakeClient.ErrorSqlStateOf(PgWireProtocol.ErrorResponse, body)
                .Should().Be(PgWireProtocol.SqlStateProtocolViolation);
        }

        [Fact]
        public async Task Scram_ValidIdentity_ReachesReadyForQuery()
        {
            // Arrange
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.ScramSha256 });

            // Act
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("alice");
            await client.DoScramAsync("s3cret");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert: SCRAM proved the secret without sending it, session is ready.
            result.ReadyForQuery.Should().BeTrue();
        }

        [Fact]
        public async Task Scram_MalformedClientFirst_IsRejected_WithProtocolViolation()
        {
            // Arrange: a valid user so the server runs the SCRAM exchange (not the decoy path).
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.ScramSha256 });

            // Act: send a malformed client-first (no r= nonce). Before the fix this threw an
            // unhandled PgScramProtocolException to Kestrel and dropped the connection; now it
            // must surface as a graceful protocol_violation ErrorResponse.
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("alice");
            await client.SendMalformedScramFirstAsync();
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert
            result.ReadyForQuery.Should().BeFalse();
            result.WasRejected.Should().BeTrue();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateProtocolViolation);
        }

        [Fact]
        public async Task Cleartext_WrongPassword_IsRejected()
        {
            // Arrange
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, AllowCleartextPasswordWithoutTls = true });

            // Act
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("alice");
            await client.DoCleartextAsync("wrong");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert
            result.WasRejected.Should().BeTrue();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
        }

        [Fact]
        public async Task Cleartext_WithoutTls_IsRefused_BeforePasswordCheck()
        {
            // With the dev override OFF (the default), a client that skips SSLRequest and
            // tries cleartext auth over the raw socket must be refused with a transport-only
            // protocol_violation — BEFORE any password is read — so a password never crosses
            // the wire in the clear. Non-vacuous: with AllowCleartextPasswordWithoutTls = true
            // this same handshake reaches the password check (see Cleartext_WrongPassword_IsRejected,
            // which returns SqlStateInvalidPassword instead).
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext /* AllowCleartextPasswordWithoutTls defaults to false */ });

            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("alice");
            // No password is sent: the server must reject at the transport gate first.
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            result.ReadyForQuery.Should().BeFalse();
            result.WasRejected.Should().BeTrue();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateProtocolViolation,
                "cleartext over a non-TLS connection is refused before the credential is read");
            result.ErrorMessage.Should().Contain("TLS",
                "the refusal names the transport requirement, not the account (no enumeration oracle)");
        }

        [Fact]
        public async Task SubjectLessIdentity_IsRejected_NeverAnonymous()
        {
            // Arrange: the password is correct, but the mapped principal has no subject —
            // authentication succeeds yet the identity must not.
            var store = new FakePgCredentialStore().Add("svc", "key", SubjectLessPrincipal());
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, AllowCleartextPasswordWithoutTls = true });

            // Act
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("svc");
            await client.DoCleartextAsync("key");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert: rejected with invalid_authorization, never a ReadyForQuery session.
            result.ReadyForQuery.Should().BeFalse();
            result.WasRejected.Should().BeTrue();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidAuthorization);
        }

        [Fact]
        public async Task UnmappedOidcIssuer_IsRejected_NeverAnonymous()
        {
            // Arrange: an OIDC claim-mapper registry is present but has no mapper for the
            // token's issuer — reading it locally would silently drop tenant/role claims.
            var services = new ServiceCollection()
                .AddSingleton(new OidcClaimMapperRegistry(
                    Enumerable.Empty<KeyValuePair<string, IOidcClaimMapper>>()))
                .BuildServiceProvider();
            var store = new FakePgCredentialStore().Add("svc", "key", UnmappedIssuerPrincipal());
            await using var fixture = await PgFixture.StartAsync(store, services,
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, AllowCleartextPasswordWithoutTls = true });

            // Act
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("svc");
            await client.DoCleartextAsync("key");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert
            result.ReadyForQuery.Should().BeFalse();
            result.WasRejected.Should().BeTrue();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidAuthorization);
        }

        [Fact]
        public async Task UnknownUser_IsRejected()
        {
            // Arrange: an empty store — no user resolves.
            await using var fixture = await PgFixture.StartAsync(new FakePgCredentialStore(), EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, AllowCleartextPasswordWithoutTls = true });

            // Act
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("ghost");
            await client.DoCleartextAsync("whatever");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert
            result.WasRejected.Should().BeTrue();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
        }

        [Fact]
        public async Task Scram_UnknownUser_RunsToProofStep_WithStableDecoySalt()
        {
            // A real user's verifier carries ONE stored salt, so the server-first message for
            // "alice" advertises the same s= on every connection. If the decoy verifier for an
            // unknown user drew a fresh random salt per connection, two connections as "ghost"
            // would advertise different salts — a user-existence oracle by salt change
            // (RFC 5802 §5.1 / RFC 7677: the mock salt for an unknown user must be a
            // deterministic function of the username). Invariant 2's cost symmetry is not
            // enough; the wire shape must be stable too. Two unknown users, two connections
            // each: same user => same salt, different users => different salts (a single
            // well-known decoy salt would itself be an oracle), and every attempt reaches
            // the proof step and fails as invalid_password, never earlier.
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            var options = new PgWireOptions { AuthMethod = PgAuthMethod.ScramSha256 };
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);

            async Task<string> SaltFor(string username, string source)
            {
                var (client, cleanup) = await StartConnectionAsync(handler, source);
                await client.SendStartupAsync(username);
                await client.DoScramExpectingFailureAsync("wrong");
                var rejected = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
                rejected.WasRejected.Should().BeTrue();
                rejected.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword,
                    "an unknown user fails at the proof step with the wrong-password wire shape");
                await cleanup();
                return client.LastServerFirst!.Split(',').Single(f => f.StartsWith("s=", StringComparison.Ordinal));
            }

            var ghost1 = await SaltFor("ghost", "203.0.113.20:5001");
            var ghost2 = await SaltFor("ghost", "203.0.113.21:5002");
            var phantom = await SaltFor("phantom", "203.0.113.22:5003");
            var alice1 = await SaltFor("alice", "203.0.113.23:5004");
            var alice2 = await SaltFor("alice", "203.0.113.24:5005");

            alice1.Should().Be(alice2, "a stored verifier has one salt");
            ghost1.Should().Be(ghost2, "the decoy salt must be a deterministic function of the username");
            ghost1.Should().NotBe(phantom, "a constant decoy salt would mark every unknown user");
        }

        [Theory]
        [InlineData(8192, 16)]
        [InlineData(4096, 24)]
        [InlineData(10_000, 48)]
        public async Task Scram_LoginOutsideTheDeclaredSettings_IsAnsweredLikeAnUnknownName(int iterations, int saltBytes)
        {
            var store = new FakePgCredentialStore()
                .Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"), iterations, saltBytes);
            var options = new PgWireOptions { AuthMethod = PgAuthMethod.ScramSha256 };
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);

            var known = await FailedScramAsync(handler, "alice", "s3cret");
            var unknown = await FailedScramAsync(handler, "ghost", "s3cret");

            known.Should().Be(unknown, "the server-first message has one form for every name");
        }

        [Theory]
        [InlineData(8192, 16)]
        [InlineData(4096, 24)]
        [InlineData(10_000, 48)]
        public async Task Scram_DeclaredSettings_AreAnsweredForEveryName(int iterations, int saltBytes)
        {
            var store = new FakePgCredentialStore()
                .Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"), iterations, saltBytes);
            var options = new PgWireOptions { ScramIterations = iterations, ScramSaltLength = saltBytes };
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);

            (await FailedScramAsync(handler, "alice", "wrong")).Should().Be(($"i={iterations}", saltBytes));
            (await FailedScramAsync(handler, "ghost", "wrong")).Should().Be(($"i={iterations}", saltBytes));

            var (client, cleanup) = await StartConnectionAsync(handler, "203.0.113.31");
            await client.SendStartupAsync("alice");
            await client.DoScramAsync("s3cret");
            (await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout)).ReadyForQuery.Should().BeTrue();
            await cleanup();
        }

        [Theory]
        [InlineData(1)]
        [InlineData(16)]
        [InlineData(PgScramVerifier.MaxSaltLength)]
        public void Decoy_SaltIsStablePerName_AtEveryDeclaredLength(int saltLength)
        {
            var key = PgScramVerifier.DecoySaltKey("made-up secret");
            var salt = PgScramVerifier.Decoy(key, "ghost", 4096, saltLength).Salt;

            salt.Should().HaveCount(saltLength);
            PgScramVerifier.Decoy(key, "ghost", 4096, saltLength).Salt.Should().Equal(salt);
            if (saltLength > 1)
                PgScramVerifier.Decoy(key, "phantom", 4096, saltLength).Salt.Should().NotEqual(salt);
        }

        [Fact]
        public async Task Scram_DecoySaltSecret_GivesAnUnknownNameOneSalt_OnEveryInstanceAndRun()
        {
            async Task<string> SaltFor(string username, string? secret)
            {
                // A handler per call: an instance of its own.
                var handler = new PgConnectionHandler(AliceStore(), BifrostAuthContextFactory.Instance, EmptyServices(),
                    new PgWireOptions { DecoySaltSecret = secret });
                var (client, cleanup) = await StartConnectionAsync(handler, "203.0.113.33");
                await client.SendStartupAsync(username);
                await client.DoScramExpectingFailureAsync("wrong");
                await cleanup();
                return client.LastServerFirst!.Split(',').Single(f => f.StartsWith("s=", StringComparison.Ordinal));
            }

            // Written down, so the salt is also the one of any other process with this secret.
            (await SaltFor("ghost", "made-up secret")).Should().Be("s=4LwamOoSvJOmH9ctWpPSkA==");
            (await SaltFor("phantom", "made-up secret")).Should().NotBe("s=4LwamOoSvJOmH9ctWpPSkA==");
            (await SaltFor("ghost", "another secret")).Should().NotBe("s=4LwamOoSvJOmH9ctWpPSkA==");
            (await SaltFor("ghost", null)).Should().NotBe(await SaltFor("ghost", null), "each instance without a secret has a key of its own");
        }

        [Theory]
        [InlineData(null, PgAuthMethod.ScramSha256, 1)]
        [InlineData("", PgAuthMethod.ScramSha256, 1)]
        [InlineData("made-up secret", PgAuthMethod.ScramSha256, 0)]
        [InlineData(null, PgAuthMethod.Cleartext, 0)]
        public async Task Adapter_SaysOnceAtStart_WhatAnUnsetDecoySaltSecretMeans(string? secret, PgAuthMethod method, int lines)
        {
            using var cert = CreateSelfSignedCert();
            using var logs = new CapturedLogs();
            using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
            var adapter = new PgWireAdapter(
                new PgWireOptions { ServerCertificate = cert, DecoySaltSecret = secret, AuthMethod = method },
                new FakePgCredentialStore(), loggers.CreateLogger<PgWireAdapter>());

            await adapter.StartAsync(CancellationToken.None);

            logs.Messages.Where(m => m.Contains("DecoySaltSecret")).Should().HaveCount(lines);
        }

        [Fact]
        public async Task Cleartext_UnknownName_CostsTheDeclaredIterations()
        {
            // 1,000,000 iterations take a hundred times the rest of the exchange, so the fastest of
            // three runs shows them whatever else the machine does.
            const int iterations = 1_000_000;
            var store = new FakePgCredentialStore()
                .Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"), iterations, saltBytes: 16);
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(),
                new PgWireOptions
                {
                    AuthMethod = PgAuthMethod.Cleartext,
                    AllowCleartextPasswordWithoutTls = true,
                    ScramIterations = iterations,
                });

            async Task<TimeSpan> FastestRefusalAsync(string username)
            {
                var fastest = TimeSpan.MaxValue;
                for (var run = 0; run < 3; run++)
                {
                    var (client, cleanup) = await StartConnectionAsync(handler, "203.0.113.32");
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    await client.SendStartupAsync(username);
                    await client.DoCleartextAsync("wrong");
                    (await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout)).WasRejected.Should().BeTrue();
                    if (clock.Elapsed < fastest) fastest = clock.Elapsed;
                    await cleanup();
                }
                return fastest;
            }

            var known = await FastestRefusalAsync("alice");
            (await FastestRefusalAsync("ghost")).Should().BeGreaterThan(known / 4);
        }

        [Fact]
        public async Task LoginOutsideTheDeclaredSettings_IsLoggedForTheOperator_OnOneLine()
        {
            var store = new FakePgCredentialStore()
                .Add("al\nice", "s3cret", TenantPrincipal("user-alice", "tenant-a"), iterations: 8192, saltBytes: 24);
            using var logs = new CapturedLogs();
            using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), new PgWireOptions(),
                logger: loggers.CreateLogger<PgConnectionHandler>());

            await FailedScramAsync(handler, "al\nice", "s3cret");
            await FailedScramAsync(handler, "ghost", "s3cret");

            var line = logs.Messages.Should().ContainSingle(m => m.Contains("ScramIterations")).Subject;
            line.Should().StartWith("Error").And.Contain("8192").And.Contain("24-byte").And.NotContain("\n");
        }

        [Theory]
        [InlineData(0, 16)]
        [InlineData(4096, 0)]
        [InlineData(4096, PgScramVerifier.MaxSaltLength + 1)]
        public async Task Adapter_RefusesToStart_OnImpossibleScramSettings(int iterations, int saltLength)
        {
            using var cert = CreateSelfSignedCert();
            var adapter = new PgWireAdapter(
                new PgWireOptions { ServerCertificate = cert, ScramIterations = iterations, ScramSaltLength = saltLength },
                new FakePgCredentialStore());

            await adapter.Awaiting(a => a.StartAsync(CancellationToken.None))
                .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*Scram*");
        }

        [Fact]
        public async Task Cleartext_LoginOutsideTheDeclaredSettings_IsRefused()
        {
            var store = new FakePgCredentialStore()
                .Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"), iterations: 8192, saltBytes: 16);
            await using var fixture = await PgFixture.StartAsync(store, EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, AllowCleartextPasswordWithoutTls = true });

            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendStartupAsync("alice");
            await client.DoCleartextAsync("s3cret");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            result.ReadyForQuery.Should().BeFalse();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
        }

        /// <summary>
        /// Runs one SCRAM exchange that must end in invalid_password and returns the form of its
        /// server-first message: the iteration count and the salt's length.
        /// </summary>
        private static async Task<(string Iterations, int SaltBytes)> FailedScramAsync(
            PgConnectionHandler handler, string username, string password)
        {
            var (client, cleanup) = await StartConnectionAsync(handler, "203.0.113.30");
            await client.SendStartupAsync(username);
            await client.DoScramExpectingFailureAsync(password);
            var fields = client.LastServerFirst!.Split(',');
            var form = (fields.Single(f => f.StartsWith("i=", StringComparison.Ordinal)),
                Convert.FromBase64String(fields.Single(f => f.StartsWith("s=", StringComparison.Ordinal))[2..]).Length);
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
            await cleanup();
            return form;
        }

        [Fact]
        public async Task MalformedStartup_IsRejected()
        {
            // Arrange
            await using var fixture = await PgFixture.StartAsync(new FakePgCredentialStore(), EmptyServices(),
                new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, AllowCleartextPasswordWithoutTls = true });

            // Act: send an unsupported startup protocol code.
            var client = new PgHandshakeClient(fixture.ClientStream);
            await client.SendBadStartupAsync();
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);

            // Assert
            result.WasRejected.Should().BeTrue();
            result.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateProtocolViolation);
        }

        [Fact]
        public async Task TlsSession_End_DisposesTheUpgradedStream()
        {
            // LOW: the SslStream from UpgradeToTlsAsync was never disposed (no close_notify,
            // inner socket leaked past the session). The upgraded stream must be disposed when
            // the connection ends. Asserted via a disposal-tracking wrapper around the real
            // SslStream, injected through the handler's TLS-upgrade seam.
            var cert = CreateSelfSignedCert();
            var tracker = new DisposalTrackingStream();
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            var options = new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, ServerCertificate = cert };

            async Task<Stream> TrackTlsUpgrade(Stream inner, CancellationToken ct)
            {
                var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, ct);
                tracker.Inner = ssl;
                return tracker;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var clientSocket = new TcpClient();
            var connectTask = clientSocket.ConnectAsync(IPAddress.Loopback, port);
            var serverSocket = await listener.AcceptTcpClientAsync();
            await connectTask;

            var handler = new PgConnectionHandler(
                store, BifrostAuthContextFactory.Instance, EmptyServices(), options, tlsUpgrade: TrackTlsUpgrade);
            var serverTask = handler.HandleConnectionAsync(serverSocket.GetStream(), CancellationToken.None);

            var client = new PgHandshakeClient(clientSocket.GetStream());
            await client.NegotiateTlsAsync();
            await client.SendStartupAsync("alice");
            await client.DoCleartextAsync("s3cret");
            var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
            result.ReadyForQuery.Should().BeTrue("the TLS session authenticates normally");

            // End the session; the server must dispose the upgraded stream as it tears down.
            clientSocket.Dispose();
            try { await serverTask.WaitAsync(Timeout); } catch { /* teardown races are fine */ }
            listener.Stop();

            tracker.Disposed.Should().BeTrue(
                "the TLS-upgraded stream must be disposed when the connection ends (close_notify, inner socket release)");
        }

        [Fact]
        public async Task TlsSession_AbortedBeforeStartup_DisposesTheUpgradedStream()
        {
            // The disposal in HandleConnectionAsync's finally only sees the stream that
            // NegotiateStartupAsync RETURNS. A peer that completes the TLS upgrade and then
            // drops (or stalls into the handshake deadline, or sends a malformed pre-startup
            // packet) makes the negotiation throw with the upgraded stream still local to it —
            // the exact unauthenticated-peer path where the leak is cheapest to force.
            var cert = CreateSelfSignedCert();
            var tracker = new DisposalTrackingStream();
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            var options = new PgWireOptions { AuthMethod = PgAuthMethod.Cleartext, ServerCertificate = cert };

            async Task<Stream> TrackTlsUpgrade(Stream inner, CancellationToken ct)
            {
                var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, ct);
                tracker.Inner = ssl;
                return tracker;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var clientSocket = new TcpClient();
            var connectTask = clientSocket.ConnectAsync(IPAddress.Loopback, port);
            var serverSocket = await listener.AcceptTcpClientAsync();
            await connectTask;

            var handler = new PgConnectionHandler(
                store, BifrostAuthContextFactory.Instance, EmptyServices(), options, tlsUpgrade: TrackTlsUpgrade);
            var serverTask = handler.HandleConnectionAsync(serverSocket.GetStream(), CancellationToken.None);

            var client = new PgHandshakeClient(clientSocket.GetStream());
            await client.NegotiateTlsAsync();

            // Drop the connection with no StartupMessage ever sent.
            clientSocket.Dispose();
            try { await serverTask.WaitAsync(Timeout); } catch { /* teardown races are fine */ }
            listener.Stop();

            tracker.Disposed.Should().BeTrue(
                "an upgraded stream abandoned before startup must still be disposed on the failure path");
        }

        /// <summary>A delegating stream that records its own disposal.</summary>
        private sealed class DisposalTrackingStream : Stream
        {
            public Stream Inner { get; set; } = Stream.Null;
            public bool Disposed { get; private set; }

            public override bool CanRead => Inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => Inner.CanWrite;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => Inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => Inner.FlushAsync(ct);
            public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Inner.ReadAsync(buffer, ct);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => Inner.Write(buffer, offset, count);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => Inner.WriteAsync(buffer, ct);

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                if (disposing) Inner.Dispose();
                base.Dispose(disposing);
            }
        }

        [Fact]
        public async Task Scram_PerSourceThrottle_RefusesBeforeChallenge()
        {
            // LOW: one SCRAM attempt per connection costs PBKDF2(4096) with no per-source
            // throttle. With MaxAuthAttemptsPerSource = 2, the third connection from the same
            // source must be refused BEFORE the SASL challenge is issued (no hash work), with
            // the SAME invalid_password wire shape as a wrong password (no throttle oracle).
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            var options = new PgWireOptions { AuthMethod = PgAuthMethod.ScramSha256, MaxAuthAttemptsPerSource = 2 };
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);
            const string source = "203.0.113.7:5000";

            // Attempts 1-2 (wrong password): admitted to the SCRAM exchange — the challenge
            // is issued and the outcome is the ordinary invalid_password rejection.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (client, cleanup) = await StartConnectionAsync(handler, source);
                await client.SendStartupAsync("alice");
                await client.DoScramExpectingFailureAsync("wrong");
                var rejected = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
                rejected.WasRejected.Should().BeTrue();
                rejected.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
                await cleanup();
            }

            // Attempt 3: over the per-source cap. The FIRST backend message after startup is
            // the ErrorResponse — no AuthenticationSASL challenge is issued, proving the
            // refusal precedes any credential lookup or PBKDF2 work.
            var (throttled, throttledCleanup) = await StartConnectionAsync(handler, source);
            await throttled.SendStartupAsync("alice");
            var first = await throttled.ReadNextMessageAsync().WaitAsync(Timeout);
            PgHandshakeClient.ErrorSqlStateOf(first.Type, first.Body).Should().Be(
                PgWireProtocol.SqlStateInvalidPassword,
                "a rate-limited source is refused with the same wire shape as a failed auth, before the challenge");
            await throttledCleanup();
        }

        [Fact]
        public async Task Cleartext_PerSourceThrottle_RefusesBeforePasswordRequest()
        {
            // Cleartext verification runs the same PBKDF2(4096) as SCRAM, so it needs the same
            // throttle. The third connection from one source must be refused BEFORE the server
            // asks for the password, with the wrong-password wire shape.
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            var options = new PgWireOptions
            {
                AuthMethod = PgAuthMethod.Cleartext,
                AllowCleartextPasswordWithoutTls = true, // the loopback test transport is not TLS
                MaxAuthAttemptsPerSource = 2,
            };
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);
            const string source = "203.0.113.8";

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (client, cleanup) = await StartConnectionAsync(handler, source);
                await client.SendStartupAsync("alice");
                await client.DoCleartextAsync("wrong");
                var rejected = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
                rejected.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
                await cleanup();
            }

            var (throttled, throttledCleanup) = await StartConnectionAsync(handler, source);
            await throttled.SendStartupAsync("alice");
            var first = await throttled.ReadNextMessageAsync().WaitAsync(Timeout);
            first.Type.Should().Be(PgWireProtocol.ErrorResponse,
                "a throttled cleartext attempt is refused before AuthenticationCleartextPassword is sent");
            PgHandshakeClient.ErrorSqlStateOf(first.Type, first.Body).Should().Be(PgWireProtocol.SqlStateInvalidPassword);
            await throttledCleanup();
        }

        [Fact]
        public async Task PerAccountThrottle_RefusesOneLoginGuessedFromManySources()
        {
            // Each connection carries one attempt, but reconnecting is free: many source
            // addresses could guess one login without bound. The per-account cap trips while no
            // single source is near its own cap, and a different login is still admitted.
            var store = new FakePgCredentialStore()
                .Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"))
                .Add("bob", "s3cret", TenantPrincipal("user-bob", "tenant-a"));
            var options = new PgWireOptions
            {
                AuthMethod = PgAuthMethod.ScramSha256,
                MaxAuthAttemptsPerSource = 100,
                MaxAuthAttemptsPerAccountAcrossSources = 2,
            };
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (client, cleanup) = await StartConnectionAsync(handler, $"198.51.100.{attempt + 1}");
                await client.SendStartupAsync("alice");
                await client.DoScramExpectingFailureAsync("wrong");
                var rejected = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
                rejected.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
                await cleanup();
            }

            var (throttled, throttledCleanup) = await StartConnectionAsync(handler, "198.51.100.3");
            await throttled.SendStartupAsync("alice");
            var first = await throttled.ReadNextMessageAsync().WaitAsync(Timeout);
            first.Type.Should().Be(PgWireProtocol.ErrorResponse,
                "the third guess at one login is refused before the SASL challenge, from a fresh source");
            PgHandshakeClient.ErrorSqlStateOf(first.Type, first.Body).Should().Be(PgWireProtocol.SqlStateInvalidPassword);
            await throttledCleanup();

            var (other, otherCleanup) = await StartConnectionAsync(handler, "198.51.100.3");
            await other.SendStartupAsync("bob");
            var challenge = await other.ReadNextMessageAsync().WaitAsync(Timeout);
            challenge.Type.Should().Be(PgWireProtocol.AuthenticationRequest,
                "the account cap is per login: another login from the same source still gets its challenge");
            await otherCleanup();
        }

        [Fact]
        public async Task Scram_PerSourceThrottle_KeysOnClientIp_NotTheEphemeralPort()
        {
            // The production entry point (OnConnectedAsync) derives the throttle key from the
            // Kestrel RemoteEndPoint. Every reconnect carries a FRESH ephemeral port, and the
            // attack this throttle exists for IS a reconnect loop (one SCRAM attempt per
            // connection) — so a key of "ip:port" makes the per-source cap per-connection and
            // the guard never trips in production. Three connections from ONE address on THREE
            // ports: the third must be refused before the challenge.
            var store = new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));
            var options = new PgWireOptions { AuthMethod = PgAuthMethod.ScramSha256, MaxAuthAttemptsPerSource = 2 };
            var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);
            var address = IPAddress.Parse("203.0.113.7");

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (client, cleanup) = await StartKestrelConnectionAsync(handler, new IPEndPoint(address, 40000 + attempt));
                await client.SendStartupAsync("alice");
                await client.DoScramExpectingFailureAsync("wrong");
                var rejected = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
                rejected.ErrorSqlState.Should().Be(PgWireProtocol.SqlStateInvalidPassword);
                await cleanup();
            }

            var (throttled, throttledCleanup) = await StartKestrelConnectionAsync(handler, new IPEndPoint(address, 40002));
            await throttled.SendStartupAsync("alice");
            var first = await throttled.ReadNextMessageAsync().WaitAsync(Timeout);
            PgHandshakeClient.ErrorSqlStateOf(first.Type, first.Body).Should().Be(
                PgWireProtocol.SqlStateInvalidPassword,
                "the per-source cap must be keyed on the client IP, not on the connection's ephemeral port");
            await throttledCleanup();
        }

        [Fact]
        public async Task SignIns_DoNotUseUpTheWindow()
        {
            var handler = ThrottledHandler(AliceStore(), new PgWireOptions { MaxAuthAttemptsPerAccount = 3, MaxAuthAttemptsPerSource = 3 });

            for (var signIn = 1; signIn <= 10; signIn++)
                (await SignsInAsync(handler, "203.0.113.40", "s3cret")).Should().BeTrue($"sign-in {signIn} has the right password");
        }

        [Fact]
        public async Task FailuresFromOtherAddresses_DoNotRefuse_AnAddressThatSignedIn()
        {
            var handler = ThrottledHandler(AliceStore(), new PgWireOptions());
            (await SignsInAsync(handler, "203.0.113.40", "s3cret")).Should().BeTrue();

            for (var i = 0; i < 120; i++)
                (await SignsInAsync(handler, $"198.51.100.{i}", "wrong")).Should().BeFalse();

            (await SignsInAsync(handler, "203.0.113.41", "s3cret")).Should().BeFalse(
                "the failures fill the login's window for an address that has not signed in");
            (await SignsInAsync(handler, "203.0.113.40", "s3cret")).Should().BeTrue();
        }

        [Theory]
        [InlineData(2, 100, "203.0.113.40", "203.0.113.40")]
        [InlineData(100, 2, "203.0.113.41", "203.0.113.42")]
        public async Task LoginNamesThatDifferOnlyInCase_ShareOneCount(
            int perAccount, int perAccountAcrossSources, string second, string third)
        {
            var store = new FaultingStore(AliceStore());
            var handler = ThrottledHandler(store, new PgWireOptions
            {
                MaxAuthAttemptsPerAccount = perAccount,
                MaxAuthAttemptsPerAccountAcrossSources = perAccountAcrossSources,
            });

            await SignsInAsync(handler, "203.0.113.40", "wrong");
            await SignsInAsync(handler, second, "wrong", user: "ALICE");
            store.Lookups.Should().Be(2);

            // A refused attempt never reaches the store; on the wire it looks like a wrong password.
            await SignsInAsync(handler, third, "wrong", user: "Alice");
            store.Lookups.Should().Be(2, "the third attempt is over the limit of the one login");
            await SignsInAsync(handler, third, "wrong", user: "bob");
            store.Lookups.Should().Be(3, "another login has its own count");
        }

        [Fact]
        public async Task ASignIn_IsRememberedForTheExactLoginName()
        {
            var store = AliceStore().Add("Alice", "other", TenantPrincipal("user-other-alice", "tenant-a"));
            var handler = ThrottledHandler(store, new PgWireOptions { MaxAuthAttemptsPerAccountAcrossSources = 2 });
            (await SignsInAsync(handler, "203.0.113.40", "other", user: "Alice")).Should().BeTrue();

            await SignsInAsync(handler, "198.51.100.1", "wrong");
            await SignsInAsync(handler, "198.51.100.2", "wrong");

            (await SignsInAsync(handler, "203.0.113.40", "s3cret")).Should().BeFalse(
                "the address has signed in to Alice, which is another login than alice");
            (await SignsInAsync(handler, "203.0.113.40", "other", user: "Alice")).Should().BeTrue();
        }

        [Theory]
        [InlineData(typeof(TimeoutException))]
        [InlineData(typeof(OperationCanceledException))]
        public async Task AnUnreachableCredentialStore_UsesUpNoWindow(Type fault)
        {
            var store = new FaultingStore(AliceStore()) { Fault = (Exception)Activator.CreateInstance(fault)! };
            var handler = ThrottledHandler(store, new PgWireOptions { MaxAuthAttemptsPerAccount = 2, MaxAuthAttemptsPerSource = 2 });
            for (var i = 0; i < 5; i++)
            {
                var (client, cleanup) = await StartConnectionAsync(handler, "203.0.113.40");
                await client.SendStartupAsync("alice");
                await cleanup();
            }
            store.Lookups.Should().Be(5);

            store.Fault = null;

            (await SignsInAsync(handler, "203.0.113.40", "s3cret")).Should().BeTrue();
        }

        private static FakePgCredentialStore AliceStore() =>
            new FakePgCredentialStore().Add("alice", "s3cret", TenantPrincipal("user-alice", "tenant-a"));

        private static PgConnectionHandler ThrottledHandler(IPgCredentialStore store, PgWireOptions options)
        {
            options.AuthMethod = PgAuthMethod.Cleartext;
            options.AllowCleartextPasswordWithoutTls = true; // the loopback test transport is not TLS
            return new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, EmptyServices(), options);
        }

        /// <summary>One connection from <paramref name="source"/>; returns whether it got a session.</summary>
        private static async Task<bool> SignsInAsync(
            PgConnectionHandler handler, string source, string password, string user = "alice")
        {
            var (client, cleanup) = await StartConnectionAsync(handler, source);
            await client.SendStartupAsync(user);
            var first = await client.ReadNextMessageAsync().WaitAsync(Timeout);
            var ready = false;
            if (first.Type == PgWireProtocol.AuthenticationRequest)
            {
                await client.SendPasswordAsync(password);
                ready = (await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout)).ReadyForQuery;
            }
            await cleanup();
            return ready;
        }

        private sealed class FaultingStore(IPgCredentialStore inner) : IPgCredentialStore
        {
            public Exception? Fault { get; set; }
            public int Lookups { get; private set; }

            public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
            {
                Lookups++;
                return Fault is { } fault ? throw fault : inner.FindAsync(username, cancellationToken);
            }
        }

        /// <summary>Like <see cref="StartConnectionAsync"/> but enters through the Kestrel
        /// <c>OnConnectedAsync</c> path with a synthetic <see cref="Microsoft.AspNetCore.Connections.ConnectionContext"/>
        /// carrying <paramref name="remote"/>, so the production source-key derivation is under test.</summary>
        private static async Task<(PgHandshakeClient Client, Func<Task> Cleanup)> StartKestrelConnectionAsync(
            PgConnectionHandler handler, IPEndPoint remote)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var clientSocket = new TcpClient();
            var connectTask = clientSocket.ConnectAsync(IPAddress.Loopback, port);
            var serverSocket = await listener.AcceptTcpClientAsync();
            await connectTask;

            var serverStream = serverSocket.GetStream();
            var context = new Microsoft.AspNetCore.Connections.DefaultConnectionContext
            {
                Transport = new StreamDuplexPipe(serverStream),
                RemoteEndPoint = remote,
            };
            var serverTask = handler.OnConnectedAsync(context);
            return (new PgHandshakeClient(clientSocket.GetStream()), async () =>
            {
                clientSocket.Dispose();
                try { await serverTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* connection teardown races are expected on dispose */ }
                serverSocket.Dispose();
                listener.Stop();
            });
        }

        private sealed class StreamDuplexPipe : System.IO.Pipelines.IDuplexPipe
        {
            public StreamDuplexPipe(Stream stream)
            {
                Input = System.IO.Pipelines.PipeReader.Create(stream);
                Output = System.IO.Pipelines.PipeWriter.Create(stream);
            }
            public System.IO.Pipelines.PipeReader Input { get; }
            public System.IO.Pipelines.PipeWriter Output { get; }
        }

        /// <summary>Opens a loopback connection, pumps the handler on the server end, and returns the
        /// client plus a cleanup that tears the connection down and drains the server task.</summary>
        private static async Task<(PgHandshakeClient Client, Func<Task> Cleanup)> StartConnectionAsync(
            PgConnectionHandler handler, string source)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var clientSocket = new TcpClient();
            var connectTask = clientSocket.ConnectAsync(IPAddress.Loopback, port);
            var serverSocket = await listener.AcceptTcpClientAsync();
            await connectTask;

            var serverTask = handler.HandleConnectionAsync(serverSocket.GetStream(), CancellationToken.None, source);
            return (new PgHandshakeClient(clientSocket.GetStream()), async () =>
            {
                clientSocket.Dispose();
                try { await serverTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* connection teardown races are expected on dispose */ }
                serverSocket.Dispose();
                listener.Stop();
            });
        }

        // ---- fixtures / principals -----------------------------------------
        private static IServiceProvider EmptyServices() => new ServiceCollection().BuildServiceProvider();

        private static ClaimsPrincipal TenantPrincipal(string userId, string tenantId) =>
            new(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(LocalAuthClaims.Tenant, tenantId),
            }, authenticationType: "pgwire"));

        private static ClaimsPrincipal SubjectLessPrincipal() =>
            new(new ClaimsIdentity(new[] { new Claim("scope", "read") }, authenticationType: "pgwire"));

        private static ClaimsPrincipal UnmappedIssuerPrincipal() =>
            new(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "svc-1"),
                new Claim("iss", "https://evil.example/"),
            }, authenticationType: "pgwire"));

        private static X509Certificate2 CreateSelfSignedCert()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            // Re-import from PFX so the private key is usable by SslStream on every OS.
            return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        }

        /// <summary>Loopback socket pair with the handler pumping the server end.</summary>
        private sealed class PgFixture : IAsyncDisposable
        {
            private readonly TcpListener _listener;
            private readonly TcpClient _clientSocket;
            private readonly TcpClient _serverSocket;
            private readonly Task _serverTask;

            public Stream ClientStream { get; }

            private PgFixture(TcpListener listener, TcpClient clientSocket, TcpClient serverSocket, Task serverTask)
            {
                _listener = listener;
                _clientSocket = clientSocket;
                _serverSocket = serverSocket;
                _serverTask = serverTask;
                ClientStream = clientSocket.GetStream();
            }

            public static async Task<PgFixture> StartAsync(
                IPgCredentialStore store, IServiceProvider services, PgWireOptions options)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;

                var clientSocket = new TcpClient();
                var connectTask = clientSocket.ConnectAsync(IPAddress.Loopback, port);
                var serverSocket = await listener.AcceptTcpClientAsync();
                await connectTask;

                var handler = new PgConnectionHandler(store, BifrostAuthContextFactory.Instance, services, options);
                var serverTask = handler.HandleConnectionAsync(serverSocket.GetStream(), CancellationToken.None);
                return new PgFixture(listener, clientSocket, serverSocket, serverTask);
            }

            public async ValueTask DisposeAsync()
            {
                _clientSocket.Dispose();
                try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* connection teardown races are expected on dispose */ }
                _serverSocket.Dispose();
                _listener.Stop();
            }
        }
    }
}
