using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Text;
using BifrostQL.Server.Logging;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// Kestrel connection handler for the PostgreSQL wire-protocol front door. Slice 1
    /// owns the connection up to an authenticated, ready session: SSLRequest → TLS
    /// upgrade, StartupMessage, cleartext or SCRAM-SHA-256 authentication, and the
    /// fail-closed projection of the login into a Bifrost identity through
    /// <see cref="IBifrostAuthContextFactory"/>. The simple/extended query protocol
    /// attaches at the clearly marked seam after ReadyForQuery.
    ///
    /// <para><b>Fail-closed identity is the load-bearing invariant.</b> A verified
    /// password only unlocks the <i>candidate</i> principal the credential store
    /// returned; the connection becomes ready only if that principal projects to a
    /// non-empty Bifrost user context. A subject-less principal, a principal from an
    /// OIDC issuer with no registered claim mapper, or any error during projection all
    /// send an ErrorResponse and close — the handshake never reaches AuthenticationOk
    /// with an anonymous or degraded identity.</para>
    /// </summary>
    internal sealed class PgConnectionHandler : ConnectionHandler
    {
        private readonly IPgCredentialStore _credentials;
        private readonly IBifrostAuthContextFactory _authFactory;
        private readonly IServiceProvider _services;
        private readonly PgWireOptions _options;
        private readonly PgCancellationRegistry _cancelRegistry;
        private readonly PgwireSessionHost _sessions;
        private readonly PgAuthRateLimiter _authRateLimiter;
        private readonly byte[] _decoySaltKey;
        private readonly ILogger<PgConnectionHandler> _logger;
        private readonly Func<Stream, CancellationToken, Task<Stream>> _tlsUpgrade;
        private readonly TimeProvider _timeProvider;

        public PgConnectionHandler(
            IPgCredentialStore credentials,
            IBifrostAuthContextFactory authFactory,
            IServiceProvider services,
            PgWireOptions options,
            PgCancellationRegistry? cancelRegistry = null,
            PgwireConnectionLimiter? connectionLimiter = null,
            ILogger<PgConnectionHandler>? logger = null,
            Func<Stream, CancellationToken, Task<Stream>>? tlsUpgrade = null,
            PgAuthRateLimiter? authRateLimiter = null,
            TimeProvider? timeProvider = null,
            PgwireSessionHost? sessionHost = null)
        {
            _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
            _authFactory = authFactory ?? throw new ArgumentNullException(nameof(authFactory));
            _services = services ?? throw new ArgumentNullException(nameof(services));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            // A single handler instance is shared across all connections (Kestrel resolves it
            // once), so these shared coordination objects live for the front door's lifetime.
            _cancelRegistry = cancelRegistry ?? new PgCancellationRegistry();
            _logger = logger ?? NullLogger<PgConnectionHandler>.Instance;
            // Test seam: wraps the real TLS upgrade so a test can observe the upgraded stream's
            // disposal. Production always uses the default SslStream upgrade.
            _tlsUpgrade = tlsUpgrade ?? UpgradeToTlsAsync;
            // Drives the pre-auth deadline timer. Production uses the system clock; a test
            // injects a fake provider and advances it, so the deadline fact never waits on
            // (or races) the host's wall clock.
            _timeProvider = timeProvider ?? TimeProvider.System;
            // Admission + pre-auth deadline, shared with every other raw-wire front door.
            _sessions = sessionHost ?? new PgwireSessionHost(options, connectionLimiter, _timeProvider);
            _authRateLimiter = authRateLimiter
                ?? new PgAuthRateLimiter(
                    options.MaxAuthAttemptsPerSource, options.MaxAuthAttemptsPerAccount,
                    options.MaxAuthAttemptsPerAccountAcrossSources, options.AuthRateLimitWindow,
                    () => _timeProvider.GetUtcNow());
            _decoySaltKey = PgScramVerifier.DecoySaltKey(options.DecoySaltSecret);
        }

        /// <summary>The limits this door holds sign-ins to, for the state model's driver.</summary>
        internal PgAuthRateLimiter RateLimiter => _authRateLimiter;

        public override async Task OnConnectedAsync(ConnectionContext connection)
        {
            await using var stream = new DuplexPipeStream(connection.Transport);
            await HandleConnectionAsync(stream, connection.ConnectionClosed,
                ProtocolSourceKey.Of(connection.RemoteEndPoint), ProtocolConnectionClose.Requested(connection));
        }

        /// <summary>
        /// Drives one connection's startup + authentication over <paramref name="rawStream"/>.
        /// Written against a plain <see cref="Stream"/> so it runs identically over a
        /// real socket (tests, production) and the TLS-wrapped stream after upgrade.
        /// <paramref name="source"/> is the per-source SCRAM rate-limit key — the client IP
        /// via <see cref="ProtocolSourceKey"/>, never "ip:port" (an ephemeral port would make
        /// the cap per-connection); a null/empty source shares one bucket ("unknown").
        /// </summary>
        internal Task HandleConnectionAsync(
            Stream rawStream, CancellationToken ct, string? source = null, CancellationToken closeRequested = default)
            // ---- Admission + pre-auth deadline, BEFORE any work ----
            // The slot is reserved at accept — ahead of the pre-startup negotiation, the TLS
            // handshake, the credential lookup and the SCRAM exchange. Admission used to happen
            // only after NegotiateStartupAsync returned, which meant MaxConnections bounded
            // ADMITTED sessions but not the work an UNADMITTED peer could force: an unlimited
            // number of concurrent TLS handshakes (an asymmetric private-key operation each) and
            // an unbounded SSLRequest/GSSENCRequest ping-pong, all outside the cap. A cap that
            // only counts the connections that got through is not a cap on the resource.
            // Over the limit: a clean 53300 too_many_connections on the raw socket, then close.
            // The shared host owns both halves, so this front door cannot drift from the other two.
            => _sessions.RunAsync(
                ct,
                deadline => RunSessionAsync(rawStream, deadline, ct, source, closeRequested),
                () => RejectAsync(rawStream, PgWireProtocol.SqlStateTooManyConnections,
                    PgWireProtocol.TooManyConnectionsMessage, ct));

        /// <summary>
        /// Drives ONE admitted connection to completion. The caller owns the admission slot and
        /// the pre-auth deadline: everything up to ReadyForQuery runs under
        /// <see cref="ProtocolPreAuthDeadline.Token"/>, so a peer that opens a socket and then
        /// says nothing cannot hold the slot it was already given. Expiry cancels the in-flight
        /// read, which surfaces as OperationCanceledException and is absorbed by the lifecycle
        /// catch below.
        /// </summary>
        private async Task RunSessionAsync(
            Stream rawStream, ProtocolPreAuthDeadline deadline, CancellationToken ct, string? source,
            CancellationToken closeRequested)
        {
            PgCancellationRegistration? cancellation = null;
            Stream? sessionStream = null;
            PgWriteDeadlineStream? writeDeadline = null;
            // A host stop also ends a handshake still in progress (ProtocolConnectionClose): an
            // unauthenticated peer would otherwise hold the stop until its pre-auth deadline.
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, closeRequested);
            try
            {
                var handshakeToken = handshake.Token;

                var (stream, startup, negotiatedTls) = await NegotiateStartupAsync(rawStream, handshakeToken);
                sessionStream = stream;
                if (startup is null)
                    return; // client closed or a handled non-startup packet (Cancel/GSS)

                var parameters = PgProtocolIO.ParseStartupParameters(startup.Value.Span);
                if (!parameters.TryGetValue("user", out var username) || string.IsNullOrEmpty(username))
                {
                    await RejectAsync(stream, PgWireProtocol.SqlStateProtocolViolation,
                        "StartupMessage missing required 'user' parameter.", ct);
                    return;
                }

                // Cleartext auth must never invite a password onto a non-confidential
                // stream. TLS is client-initiated, so a client that skips SSLRequest is
                // still on the raw socket here; refuse BEFORE looking up the login or
                // sending the challenge, so no credential is read and the refusal cannot
                // vary by account existence (no enumeration oracle). The dev override is
                // OFF by default and warned about at startup. SCRAM never wires the
                // password, so it is exempt. Confidentiality is tracked by the negotiation
                // itself, never by a type check on the stream (a decorated SslStream would
                // defeat `is SslStream`).
                if (_options.AuthMethod == PgAuthMethod.Cleartext
                    && !negotiatedTls
                    && !_options.AllowCleartextPasswordWithoutTls)
                {
                    await RejectAsync(stream, PgWireProtocol.SqlStateProtocolViolation,
                        "cleartext password authentication requires a TLS connection; send SSLRequest first.", ct);
                    return;
                }

                var (userContext, refusal) = await SignInAsync(
                    stream, string.IsNullOrEmpty(source) ? "unknown" : source, username, handshakeToken);
                if (userContext is null)
                {
                    await RejectAsync(stream, refusal.SqlState, refusal.Message, ct);
                    return;
                }

                // Publish this session's cancellation key and hand it to the handshake so the
                // BackendKeyData the client receives can be matched by a later CancelRequest.
                cancellation = _cancelRegistry.Register();
                await CompleteHandshakeAsync(stream, cancellation, handshakeToken);

                // Past ReadyForQuery the session is authenticated, so the pre-auth deadline no
                // longer applies: an idle AUTHENTICATED session is a normal pooled connection,
                // not an unauthenticated squatter. Completing the password/SCRAM exchange is the
                // credentialed action that retires it — nothing a peer can reach for free does.
                // The loop below runs on the connection token.
                deadline.RetireOnCredentialedAction();

                // Reads may now wait forever, but a WRITE must not: a peer that sends a query and
                // never drains its receive window would otherwise hold its slot and the result
                // buffers for good. Every post-auth write is bounded by WriteTimeout; expiry ends
                // the session as an IOException, releasing the slot.
                writeDeadline = new PgWriteDeadlineStream(stream, _options.WriteTimeout, _timeProvider, ct);
                stream = writeDeadline;

                // ---- QUERY LOOP ----
                // The session is authenticated and ReadyForQuery has been sent. The loop drives
                // both the simple query ('Q') path and the extended query protocol
                // (Parse/Bind/Describe/Execute/Sync/Close). Reads run through
                // IQueryIntentExecutor under userContext (the transformer pipeline is
                // unskippable); query errors surface as non-fatal ErrorResponses that leave the
                // autocommit session usable. An in-flight query is cancelable via CancelRequest.
                await RunQueryLoopAsync(stream, userContext, cancellation, ct, closeRequested);
            }
            catch (PgProtocolException ex) when (sessionStream is not null)
            {
                // A framing violation once negotiation has settled the stream (malformed SASL or
                // extended-protocol body, bad length): answer FATAL protocol_violation, as a real
                // server does, then close. PgProtocolException text is built only from the
                // adapter's own wording and the caller's own bytes (invariant 3). During
                // negotiation the stream may be a half-built SslStream, so that phase stays silent.
                _logger.LogDebug(ex, "pgwire connection ended on a protocol violation: {Reason}", BifrostQL.Server.Logging.LogText.Escape(ex.Message));
                await TrySendFatalAsync(sessionStream, PgWireProtocol.SqlStateProtocolViolation, ex.Message, ct);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or PgProtocolException or AuthenticationException)
            {
                // Expected connection-lifecycle faults: peer disconnect, cancellation,
                // wire-framing violations, TLS handshake failure. Nothing to send.
                _logger.LogDebug(ex, "pgwire connection ended: {Reason}", BifrostQL.Server.Logging.LogText.Escape(ex.Message));
            }
            finally
            {
                if (cancellation is not null) _cancelRegistry.Unregister(cancellation);
                // Owns only its timers; the session stream underneath is disposed below.
                writeDeadline?.Dispose();
                // Dispose the TLS-upgraded stream when negotiation wrapped the raw socket: an
                // undisposed SslStream never sends close_notify and leaks the inner socket past
                // the session. The raw stream itself is owned by the caller and left alone.
                if (sessionStream is not null && !ReferenceEquals(sessionStream, rawStream))
                    sessionStream.Dispose();
            }
        }

        /// <summary>
        /// Handles the pre-startup negotiation packets (SSLRequest, GSSENCRequest,
        /// CancelRequest) and returns the TLS-appropriate stream plus the StartupMessage
        /// parameter body, or a null body when the connection was closed/handled without
        /// a startup.
        /// </summary>
        /// <summary>
        /// Upper bound on pre-startup packets one connection may send before a StartupMessage.
        /// A real client sends at most one SSLRequest and one GSSENCRequest; the loop below answers
        /// each and continues, so without a bound a peer can ping-pong 8-byte packets indefinitely
        /// and keep the connection in an unauthenticated state doing server work. The handshake
        /// deadline already time-bounds this, but a bound on the COUNT stops the CPU burn inside
        /// that window instead of merely ending it.
        /// </summary>
        private const int MaxPreStartupPackets = 4;

        private async Task<(Stream Stream, ReadOnlyMemory<byte>? StartupBody, bool NegotiatedTls)> NegotiateStartupAsync(
            Stream stream, CancellationToken ct)
        {
            var negotiatedTls = false;
            var raw = stream;
            try
            {
                for (var packet = 0; ; packet++)
                {
                    if (packet >= MaxPreStartupPackets)
                        throw new PgProtocolException(
                            $"too many pre-startup packets ({MaxPreStartupPackets}) without a StartupMessage.");

                    var (code, rest) = await PgProtocolIO.ReadStartupPacketAsync(stream, ct);
                    switch (code)
                    {
                        case PgWireProtocol.SslRequestCode:
                            if (negotiatedTls)
                            {
                                // TLS is already up. A second SSLRequest would run a TLS handshake
                                // INSIDE the first (TLS-in-TLS, each upgrade costing a fresh
                                // handshake on the pre-auth budget), which no real client sends.
                                // Refuse it on the established TLS stream, as PostgreSQL does.
                                await RejectAsync(stream, PgWireProtocol.SqlStateProtocolViolation,
                                    "SSLRequest received on a connection that already negotiated TLS.", ct);
                                return (stream, null, negotiatedTls);
                            }
                            if (_options.ServerCertificate is null)
                            {
                                // No certificate: decline TLS. The client decides whether to
                                // proceed in the clear or disconnect.
                                await PgProtocolIO.WriteRawByteAsync(stream, (byte)'N', ct);
                                continue;
                            }
                            await PgProtocolIO.WriteRawByteAsync(stream, (byte)'S', ct);
                            stream = await _tlsUpgrade(stream, ct);
                            negotiatedTls = true;
                            continue;

                        case PgWireProtocol.GssEncRequestCode:
                            await PgProtocolIO.WriteRawByteAsync(stream, (byte)'N', ct);
                            continue;

                        case PgWireProtocol.CancelRequestCode:
                            // An out-of-band CancelRequest on its own connection: [Int32 PID][Int32 secret].
                            // Match it against the registry (best-effort, fail-closed on a wrong/unknown
                            // secret) and then close — a CancelRequest connection never runs queries.
                            HandleCancelRequest(rest);
                            return (stream, null, negotiatedTls);

                        case PgWireProtocol.ProtocolVersion3:
                            return (stream, rest, negotiatedTls);

                        default:
                            await RejectAsync(stream, PgWireProtocol.SqlStateProtocolViolation,
                                $"unsupported startup protocol code {code}.", ct);
                            return (stream, null, negotiatedTls);
                    }
                }
            }
            catch
            {
                // The caller only ever sees the stream this method RETURNS. If the upgrade
                // succeeded and the negotiation then failed (peer dropped, handshake deadline,
                // malformed pre-startup packet), the SslStream is still local here — dispose it
                // so the failure path never leaks it past the connection.
                if (!ReferenceEquals(stream, raw)) stream.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Decodes a CancelRequest payload (<c>[Int32 PID][Int32 secret]</c>) and asks the
        /// registry to signal the target session. Fail-closed: a malformed payload, an unknown
        /// PID, or a mismatched secret is silently ignored — a canceller can never abort a
        /// session it does not hold the exact secret for, and never errors anyone else's session.
        /// </summary>
        private void HandleCancelRequest(byte[] payload)
        {
            if (payload.Length < 8)
            {
                _logger.LogDebug("pgwire CancelRequest payload too short ({Length} bytes); ignoring.", payload.Length);
                return;
            }
            var pid = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0, 4));
            var secret = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(4, 4));
            _cancelRegistry.TryCancel(pid, secret);
        }

        private async Task<Stream> UpgradeToTlsAsync(Stream inner, CancellationToken ct)
        {
            var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _options.ServerCertificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, ct);
                return ssl;
            }
            catch
            {
                // A failed handshake never hands the stream to anyone; release it here.
                ssl.Dispose();
                throw;
            }
        }

        private static readonly (string SqlState, string Message) PasswordRefusal =
            (PgWireProtocol.SqlStateInvalidPassword, "password authentication failed.");

        /// <summary>
        /// One sign-in, held to the limits. Returns the identity of the session, or null and the
        /// refusal to answer.
        ///
        /// <para>The limits are checked BEFORE any credential lookup or hash work. SCRAM and cleartext
        /// both verify through PBKDF2, so an unbounded attempt rate is an unauthenticated CPU-exhaustion
        /// vector, and a free reconnect per guess makes the account axes necessary too. That refusal has
        /// the SAME invalid_password wire shape as a wrong password (no throttle-state oracle).</para>
        /// </summary>
        private async Task<(IDictionary<string, object?>? UserContext, (string SqlState, string Message) Refusal)> SignInAsync(
            Stream stream, string source, string username, CancellationToken ct)
        {
            if (!_authRateLimiter.TryBegin(source, username, out var attempt))
                return (null, PasswordRefusal);

            // Without an answer from the store no password is checked, so the attempt does not count.
            var outcome = PgAuthRateLimiter.Outcome.NotChecked;
            try
            {
                var found = await _credentials.FindAsync(username, ct);
                outcome = PgAuthRateLimiter.Outcome.Failed;
                var login = WithDeclaredScramSettings(username, found);
                var verified = _options.AuthMethod == PgAuthMethod.Cleartext
                    ? await AuthenticateCleartextAsync(stream, username, login, ct)
                    : await AuthenticateScramAsync(stream, username, login, ct);
                if (!verified || login is null)
                    return (null, PasswordRefusal);

                // ---- Fail-closed identity gate ----
                // The password proved the caller holds the secret; it does NOT by itself
                // grant a Bifrost identity. Project the candidate principal through the
                // shared auth seam — the same one every HTTP/binary gate uses — and refuse
                // the connection unless it yields a real (non-empty) user context. Any
                // projection failure (subject-less principal, unmapped OIDC issuer) is a
                // rejection, never a fall-through to an anonymous session.
                var userContext = await AdapterIdentityProjection.TryProjectAsync(
                    _authFactory, _services, login.Principal, _logger, "pgwire", ct);
                if (userContext is null)
                    return (null, (PgWireProtocol.SqlStateInvalidAuthorization,
                        "authenticated login does not map to an authorized identity."));

                outcome = PgAuthRateLimiter.Outcome.SignedIn;
                return (userContext, default);
            }
            catch (PgScramProtocolException ex)
            {
                // Malformed SCRAM from an unauthenticated peer is a protocol violation,
                // not a wrong password: answer with a protocol_violation ErrorResponse
                // and close cleanly on the (possibly TLS-wrapped) stream. The exception
                // also derives from PgProtocolException, so even outside this guard it
                // can never escape to Kestrel as unhandled.
                return (null, (PgWireProtocol.SqlStateProtocolViolation, ex.Message));
            }
            finally
            {
                _authRateLimiter.Complete(attempt, outcome);
            }
        }

        /// <summary>
        /// The login, or null when its verifier does not have the declared iteration count and salt
        /// length. An unknown name is answered with the declared settings, so every login that is
        /// served must have them too; one that differs is answered like an unknown name, and the
        /// operator is told in the log.
        /// </summary>
        private PgLogin? WithDeclaredScramSettings(string username, PgLogin? login)
        {
            if (login is null
                || (login.Verifier.Iterations == _options.ScramIterations
                    && login.Verifier.Salt.Length == _options.ScramSaltLength))
                return login;
            _logger.LogError(
                "pgwire: login {Username} is refused: its verifier has {Iterations} iterations and a {SaltLength}-byte salt, " +
                "but PgWireOptions declares {DeclaredIterations} and {DeclaredSaltLength}. Set ScramIterations and " +
                "ScramSaltLength to what the credential store uses, or derive this login's verifier again.",
                LogText.Escape(username), login.Verifier.Iterations, login.Verifier.Salt.Length,
                _options.ScramIterations, _options.ScramSaltLength);
            return null;
        }

        /// <summary>The verifier an unknown name is checked against: the declared settings, and keys nothing matches.</summary>
        private PgScramVerifier Decoy(string username) =>
            PgScramVerifier.Decoy(_decoySaltKey, username, _options.ScramIterations, _options.ScramSaltLength);

        /// <summary>AuthenticationCleartextPassword challenge; constant-time secret compare.</summary>
        private async Task<bool> AuthenticateCleartextAsync(Stream stream, string username, PgLogin? login, CancellationToken ct)
        {
            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.AuthenticationRequest,
                PgBackend.AuthenticationCleartextPassword(), ct);

            var message = await PgProtocolIO.ReadMessageAsync(stream, ct);
            if (message.Type != PgWireProtocol.PasswordMessage)
                throw new PgProtocolException($"Expected PasswordMessage, got '{(char)message.Type}'.");

            var supplied = TrimTrailingNul(message.Body);
            // Verify against the real verifier, or a structurally identical decoy verifier for
            // an unknown user, so the reject path costs the same either way (no trivial user
            // enumeration): both sides run one PBKDF2 with the same iteration count. Run the
            // verify unconditionally BEFORE the null check — short-circuiting on
            // `login is null` would skip the PBKDF2 and leak existence by timing.
            var verifier = login?.Verifier ?? Decoy(username);
            var matches = verifier.VerifyPassword(Encoding.UTF8.GetString(supplied));
            return login is not null && matches;
        }

        /// <summary>AuthenticationSASL(SCRAM-SHA-256) exchange; the secret never crosses the wire.</summary>
        private async Task<bool> AuthenticateScramAsync(Stream stream, string username, PgLogin? login, CancellationToken ct)
        {
            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.AuthenticationRequest,
                PgBackend.AuthenticationSasl(PgWireProtocol.ScramSha256), ct);

            var initial = await PgProtocolIO.ReadMessageAsync(stream, ct);
            if (initial.Type != PgWireProtocol.PasswordMessage)
                throw new PgProtocolException($"Expected SASLInitialResponse, got '{(char)initial.Type}'.");

            var (mechanism, clientFirst) = ParseSaslInitialResponse(initial.Body);
            if (!string.Equals(mechanism, PgWireProtocol.ScramSha256, StringComparison.Ordinal))
                throw new PgProtocolException($"Unsupported SASL mechanism '{mechanism}'.");

            // Run the exchange even for an unknown user (decoy verifier, structurally
            // identical, with a salt derived from the username so it is stable across
            // connections) so it fails at the proof step like a wrong password, not with an
            // earlier, distinguishable error or a salt that changes per connection.
            var scram = ScramSha256Server.Create(login?.Verifier ?? Decoy(username));
            try
            {
                var serverFirst = scram.HandleClientFirst(clientFirst);
                await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.AuthenticationRequest,
                    PgBackend.AuthenticationSaslContinue(serverFirst), ct);

                var final = await PgProtocolIO.ReadMessageAsync(stream, ct);
                if (final.Type != PgWireProtocol.PasswordMessage)
                    throw new PgProtocolException($"Expected SASLResponse, got '{(char)final.Type}'.");

                var serverFinal = scram.HandleClientFinal(Encoding.UTF8.GetString(final.Body));
                await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.AuthenticationRequest,
                    PgBackend.AuthenticationSaslFinal(serverFinal), ct);
                return login is not null;
            }
            catch (PgScramAuthenticationException)
            {
                return false; // wrong secret — reject as invalid_password
            }
        }

        private static async Task CompleteHandshakeAsync(Stream stream, PgCancellationRegistration cancellation, CancellationToken ct)
        {
            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.AuthenticationRequest,
                PgBackend.AuthenticationOk(), ct);

            // Minimal ParameterStatus set so standard clients (psql, drivers) finish
            // connecting; the full runtime-parameter surface arrives with the query slice.
            await WriteParameterStatusAsync(stream, "server_version", "16.0 (BifrostQL)", ct);
            await WriteParameterStatusAsync(stream, "client_encoding", "UTF8", ct);
            await WriteParameterStatusAsync(stream, "DateStyle", "ISO, MDY", ct);

            await WriteBackendKeyDataAsync(stream, cancellation, ct);
            await WriteReadyForQueryAsync(stream, ct);
        }

        /// <summary>
        /// Simple query protocol loop (autocommit only). Dispatches each frontend message:
        /// Terminate ends the session; a Query is executed and its result streamed back;
        /// any other message type is answered with a non-fatal feature_not_supported so the
        /// session stays usable. Wire-framing violations (<see cref="PgProtocolException"/>)
        /// are left to propagate to the outer handler, which tears the connection down.
        /// </summary>
        private async Task RunQueryLoopAsync(
            Stream stream, IDictionary<string, object?> userContext,
            PgCancellationRegistration cancellation, CancellationToken ct, CancellationToken closeRequested)
        {
            // The query seams are resolved once per connection and shared by the simple and the
            // extended paths, so both run one security pipeline and one set of encoders.
            var seams = ResolveQuerySeams();
            var extended = new PgExtendedQueryProcessor(
                stream, userContext, seams.Executor, seams.Translator, seams.Catalog,
                _options.Endpoint, cancellation, ct, _logger,
                _options.MaxPreparedStatements, _options.MaxPortals,
                _options.MaxSessionStatementBytes, _options.MaxSessionPortalBytes);

            while (true)
            {
                PgFrontendMessage message;
                // The host stopping ends the session between messages (ProtocolConnectionClose):
                // the read for the next message is cancelled, the one being answered is not. The
                // client is told why, with the FATAL a PostgreSQL server sends on shutdown.
                using var nextMessage = CancellationTokenSource.CreateLinkedTokenSource(ct, closeRequested);
                try
                {
                    if (closeRequested.IsCancellationRequested)
                        throw new OperationCanceledException(closeRequested);
                    message = await PgProtocolIO.ReadMessageAsync(stream, nextMessage.Token);
                }
                catch (EndOfStreamException)
                {
                    return; // client disconnected
                }
                catch (OperationCanceledException) when (closeRequested.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    await TrySendFatalAsync(stream, PgWireProtocol.SqlStateAdminShutdown,
                        PgWireProtocol.AdminShutdownMessage, ct);
                    return;
                }

                switch (message.Type)
                {
                    case PgWireProtocol.Terminate:
                        return;

                    case PgWireProtocol.Query:
                        // A simple query is an implicit sync point: it is refused while the
                        // extended protocol is skipping to a Sync, matching pg semantics.
                        if (!extended.IsSkipping)
                        {
                            // A simple query runs in its own implicit transaction, which ends any
                            // open portals just as Sync does.
                            extended.EndImplicitTransaction();
                            await HandleSimpleQueryAsync(stream, message.Body, seams, userContext, cancellation, ct);
                        }
                        break;

                    case PgWireProtocol.ParseMessage:
                    case PgWireProtocol.BindMessage:
                    case PgWireProtocol.DescribeMessage:
                    case PgWireProtocol.ExecuteMessage:
                    case PgWireProtocol.SyncMessage:
                    case PgWireProtocol.CloseMessage:
                    case PgWireProtocol.FlushMessage:
                        await extended.HandleAsync(message, ct);
                        break;

                    default:
                        await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.ErrorResponse,
                            PgBackend.ErrorResponse(PgWireProtocol.SqlStateFeatureNotSupported,
                                $"unsupported message '{(char)message.Type}'.",
                                PgWireProtocol.SeverityError), ct);
                        await WriteReadyForQueryAsync(stream, ct);
                        break;
                }
            }
        }

        /// <summary>The executor/translator/catalog seams one connection's queries run through.</summary>
        private sealed record PgQuerySeams(
            IQueryIntentExecutor Executor, IPgQueryTranslator Translator, IPgCatalogResponder? Catalog);

        private PgQuerySeams ResolveQuerySeams()
        {
            var executor = _services.GetService<IQueryIntentExecutor>()
                ?? throw new BifrostExecutionError("pgwire endpoint has no registered query executor.");
            var translator = _services.GetService<IPgQueryTranslator>()
                ?? throw new BifrostExecutionError("pgwire endpoint has no registered query translator.");
            return new PgQuerySeams(executor, translator, _services.GetService<IPgCatalogResponder>());
        }

        /// <summary>
        /// Executes one simple query and streams its result: RowDescription → DataRow* →
        /// CommandComplete. Reads route through <see cref="IQueryIntentExecutor"/> under
        /// <paramref name="userContext"/>, so the security transformer pipeline (tenant
        /// isolation, soft-delete, policy row/column scope) is applied unconditionally. A
        /// translation or execution error is caught and answered as a non-fatal
        /// ERROR-severity ErrorResponse; either way a ReadyForQuery closes the exchange and
        /// the autocommit session remains usable for the next query. Connection-lifecycle
        /// faults (IO, cancellation) and wire-framing violations are re-thrown to the outer
        /// handler untouched.
        /// </summary>
        private async Task HandleSimpleQueryAsync(
            Stream stream, byte[] body, PgQuerySeams seams, IDictionary<string, object?> userContext,
            PgCancellationRegistration cancellation, CancellationToken ct)
        {
            // Open a per-query cancel scope so a matching CancelRequest aborts THIS query while
            // leaving the autocommit session alive. The token is linked to the connection token.
            var queryToken = cancellation.BeginQuery(ct);
            try
            {
                // One PgSql per query: the catalog responder and the translator share its parse.
                var sql = new PgSql(Encoding.UTF8.GetString(TrimTrailingNul(body)));
                if (sql.IsEmpty)
                {
                    await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.EmptyQueryResponse, Array.Empty<byte>(), ct);
                    await WriteReadyForQueryAsync(stream, ct);
                    return;
                }

                var executor = seams.Executor;

                // Catalog / introspection queries (psql \d, BI-tool schema discovery) are
                // answered from a DbModel-derived, identity-filtered projection — NOT from a
                // physical database. The responder returns null for everything else, so the
                // normal SQL read path below is unchanged. The projection runs under the
                // authenticated userContext and reuses the query path's authoritative table/
                // column visibility check, so it is not a security bypass.
                var catalog = seams.Catalog;
                if (catalog is not null)
                {
                    var response = await catalog.TryRespondAsync(executor, sql, userContext, _options.Endpoint, queryToken);
                    if (response is not null)
                    {
                        await WriteResultAsync(stream, response.Columns, response.Rows, ct);
                        await WriteReadyForQueryAsync(stream, ct);
                        return;
                    }
                }

                var plan = await seams.Translator.TranslateAsync(executor, sql, userContext, _options.Endpoint, queryToken);
                var result = await executor.ExecuteAsync(plan.Intent, queryToken);
                var rows = plan.BoundRows(result.Rows);

                await WriteResultAsync(stream, plan.Columns, rows, ct);
            }
            catch (OperationCanceledException) when (cancellation.WasCancelRequested && !ct.IsCancellationRequested)
            {
                // A matching CancelRequest aborted this query. The session survives: emit the
                // standard query_canceled error, then the ReadyForQuery below.
                _logger.LogDebug("pgwire simple query canceled by CancelRequest.");
                await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.ErrorResponse,
                    PgBackend.ErrorResponse(PgWireProtocol.SqlStateQueryCanceled,
                        PgWireProtocol.QueryCanceledMessage, PgWireProtocol.SeverityError), ct);
            }
            catch (Exception ex) when (ex is not (IOException or OperationCanceledException or EndOfStreamException or PgProtocolException))
            {
                var (sqlState, clientMessage) = PgQueryError.Map(ex);
                _logger.LogWarning(ex, "pgwire query failed ({SqlState}): {Message}", sqlState, BifrostQL.Server.Logging.LogText.Escape(ex.Message));
                await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.ErrorResponse,
                    PgBackend.ErrorResponse(sqlState, clientMessage, PgWireProtocol.SeverityError), ct);
            }
            finally
            {
                cancellation.EndQuery();
            }

            await WriteReadyForQueryAsync(stream, ct);
        }

        /// <summary>
        /// Streams a result set as RowDescription → DataRow* → CommandComplete. Each row
        /// is projected positionally by the ordered <paramref name="columns"/> (a missing
        /// key encodes as SQL NULL), so the real read path and the catalog responder share
        /// one encoder.
        /// </summary>
        private static async Task WriteResultAsync(
            Stream stream,
            IReadOnlyList<PgResultColumn> columns,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            CancellationToken ct)
        {
            // RowDescription and DataRows are buffered; CommandComplete flushes them in one go.
            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.RowDescription,
                PgBackend.RowDescription(columns), ct, flush: false);

            var values = new string?[columns.Count];
            foreach (var row in rows)
            {
                for (var i = 0; i < columns.Count; i++)
                    values[i] = PgValueEncoder.ToText(row.TryGetValue(columns[i].Name, out var v) ? v : null, columns[i].DataType);
                await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.DataRow,
                    PgBackend.DataRow(values), ct, flush: false);
            }

            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.CommandComplete,
                PgBackend.CommandComplete($"SELECT {rows.Count}"), ct);
        }

        /// <summary>
        /// Best-effort FATAL ErrorResponse on a connection that is already being torn down. The
        /// peer may be gone or not reading, so a transport fault here ends the attempt quietly —
        /// the session is closing either way.
        /// </summary>
        private async Task TrySendFatalAsync(Stream stream, string sqlState, string message, CancellationToken ct)
        {
            try
            {
                await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.ErrorResponse,
                    PgBackend.ErrorResponse(sqlState, message), ct);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                _logger.LogDebug(ex, "pgwire could not deliver the closing ErrorResponse.");
            }
        }

        private async Task RejectAsync(Stream stream, string sqlState, string message, CancellationToken ct)
        {
            // The message can quote the caller's bytes (a SASL mechanism name, a message type byte).
            _logger.LogWarning("pgwire handshake rejected ({SqlState}): {Message}", sqlState, BifrostQL.Server.Logging.LogText.Escape(message));
            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.ErrorResponse,
                PgBackend.ErrorResponse(sqlState, message), ct);
        }

        private static async Task WriteParameterStatusAsync(Stream stream, string name, string value, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var valueBytes = Encoding.UTF8.GetBytes(value);
            ms.Write(nameBytes); ms.WriteByte(0);
            ms.Write(valueBytes); ms.WriteByte(0);
            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.ParameterStatus, ms.ToArray(), ct);
        }

        private static async Task WriteBackendKeyDataAsync(Stream stream, PgCancellationRegistration cancellation, CancellationToken ct)
        {
            // The (PID, secret) the client must echo in a CancelRequest to abort this session.
            // Both come from the registry so the later out-of-band lookup can match them.
            var body = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(0, 4), cancellation.Pid);
            BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(4, 4), cancellation.Secret);
            await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.BackendKeyData, body, ct);
        }

        private static async Task WriteReadyForQueryAsync(Stream stream, CancellationToken ct)
            => await PgProtocolIO.WriteMessageAsync(stream, PgWireProtocol.ReadyForQuery,
                new[] { PgWireProtocol.TransactionStatusIdle }, ct);

        /// <summary>Parses a SASLInitialResponse body: mechanism C-string + Int32 length + client-first bytes.</summary>
        private static (string Mechanism, string ClientFirst) ParseSaslInitialResponse(byte[] body)
        {
            var nul = Array.IndexOf(body, (byte)0);
            if (nul < 0)
                throw new PgScramProtocolException("SASLInitialResponse missing mechanism terminator.");
            var mechanism = Encoding.UTF8.GetString(body, 0, nul);

            // Bounds compare against the REMAINING bytes, never offset + length: a declared length
            // near int.MaxValue wraps that sum negative, passes the check, and the decode below then
            // throws ArgumentOutOfRangeException — a type the connection handler does not catch, so
            // a pre-auth peer could fault the session task (invariant 1). Malformed SASL framing is a
            // SCRAM protocol fault, answered with protocol_violation by the caller.
            var offset = nul + 1;
            if (body.Length - offset < 4)
                throw new PgScramProtocolException("SASLInitialResponse missing client-first length.");
            var length = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(offset, 4));
            offset += 4;
            // -1 means "no data"; a real SCRAM client-first is always present.
            if (length < 0 || length > body.Length - offset)
                throw new PgScramProtocolException("SASLInitialResponse client-first length out of range.");
            var clientFirst = Encoding.UTF8.GetString(body, offset, length);
            return (mechanism, clientFirst);
        }

        private static byte[] TrimTrailingNul(byte[] body)
            => body.Length > 0 && body[^1] == 0 ? body[..^1] : body;
    }
}
