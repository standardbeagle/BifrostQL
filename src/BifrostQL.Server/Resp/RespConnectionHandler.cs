using BifrostQL.Server.Logging;
using System.Security.Cryptography;
using System.Net.Security;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using BifrostQL.Server.Pgwire; // DuplexPipeStream: shared Kestrel IDuplexPipe→Stream glue, not pgwire-specific.

namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// Kestrel connection handler for the Redis RESP-protocol front door. Slice 1 owns the
    /// connection loop and the plumbing command surface: the RESP2/RESP3 codec, command
    /// dispatch, and PING/HELLO/AUTH/SELECT/INFO — with <c>AUTH</c> establishing a Bifrost
    /// identity, fail-closed, through <see cref="IBifrostAuthContextFactory"/>. Data commands
    /// (GET/SET/HGETALL/SCAN…) attach at the <see cref="IRespCommandHandler"/> dispatch seam
    /// in later slices with no change to this loop.
    ///
    /// <para><b>Fail-closed identity is the load-bearing invariant.</b> A verified password
    /// only unlocks the <i>candidate</i> principal the credential store returned; the session
    /// becomes authenticated only if that principal projects to a non-empty Bifrost user
    /// context. A subject-less principal, a principal from an OIDC issuer with no registered
    /// claim mapper, or any projection error all fail the AUTH — the session never reaches an
    /// authenticated state with an anonymous or degraded identity. Unless a deployment
    /// explicitly clears <see cref="RespWireOptions.RequireAuthentication"/>, identity-bearing
    /// commands are refused with <c>NOAUTH</c> until AUTH succeeds.</para>
    /// </summary>
    internal sealed class RespConnectionHandler : ConnectionHandler
    {
        private readonly IRespCredentialStore _credentials;
        private readonly IBifrostAuthContextFactory _authFactory;
        private readonly IServiceProvider _services;
        private readonly RespWireOptions _options;
        private readonly TimeProvider _timeProvider;
        private readonly RespSessionHost _sessions;
        private readonly IReadOnlyDictionary<string, IRespCommandHandler> _dataHandlers;
        private readonly RespConnectionLimiter _connectionLimiter;
        private readonly RespAuthRateLimiter _authRateLimiter;
        private readonly IPasswordHasher<string> _passwordHasher;
        // The settings every stored hash is declared to have, and the hash with those settings that an
        // unknown username is verified against: it spends the same PBKDF2 work as a real
        // verification (invariant 2).
        private readonly RespPasswordHashSettings _hashSettings;
        private readonly string _standInHash;
        private readonly ILogger<RespConnectionHandler> _logger;
        private static long _connectionCounter;

        /// <summary>
        /// Marker the listener's admission middleware sets on a connection whose slot it already
        /// reserved (at ACCEPT, ahead of the TLS handshake). Its absence means this connection came
        /// in through some other path — a direct stream, a non-Kestrel host — and the handler takes
        /// the slot itself, so admission is enforced on every path but never counted twice.
        /// </summary>
        internal const string AdmittedItemKey = "bifrost.resp.admitted";

        public RespConnectionHandler(
            IRespCredentialStore credentials,
            IBifrostAuthContextFactory authFactory,
            IServiceProvider services,
            RespWireOptions options,
            IEnumerable<IRespCommandHandler>? dataHandlers = null,
            ILogger<RespConnectionHandler>? logger = null,
            RespConnectionLimiter? connectionLimiter = null,
            TimeProvider? timeProvider = null,
            RespAuthRateLimiter? authRateLimiter = null,
            IPasswordHasher<string>? passwordHasher = null,
            RespSessionHost? sessionHost = null)
        {
            // Drives the pre-auth deadline and every read timer on this connection. Production
            // uses the system clock; a test injects a fake provider and advances it, so a deadline
            // fact never waits on (or races) the host's wall clock — and so no await on the path
            // still measures real time, which would make the seam decorative.
            _timeProvider = timeProvider ?? TimeProvider.System;
            // One handler instance serves every connection (Kestrel resolves it once), so the
            // admission counter and the session host live for the front door's lifetime, as in
            // pgwire. Admission and the pre-auth deadline are the shared host's, not this
            // adapter's: three private copies of that one rule drifted three times, always open.
            _connectionLimiter = connectionLimiter ?? new RespConnectionLimiter(options?.MaxConnections ?? 100);
            _sessions = sessionHost ?? new RespSessionHost(
                options ?? throw new ArgumentNullException(nameof(options)), _connectionLimiter, _timeProvider);
            // Shared across every connection of this front door, like the admission counter: a
            // per-connection limiter would bound nothing, since reconnecting is free.
            _authRateLimiter = authRateLimiter ?? new RespAuthRateLimiter(
                options?.MaxAuthAttemptsPerSource ?? 100,
                options?.MaxAuthAttemptsPerAccount ?? 10,
                options?.MaxAuthAttemptsPerAccountAcrossSources ?? 100,
                options?.AuthRateLimitWindow ?? TimeSpan.FromMinutes(1),
                () => _timeProvider.GetUtcNow());
            _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
            _passwordHasher = passwordHasher ?? new PasswordHasher<string>();
            _authFactory = authFactory ?? throw new ArgumentNullException(nameof(authFactory));
            _services = services ?? throw new ArgumentNullException(nameof(services));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _hashSettings = new RespPasswordHashSettings(_options.PasswordHashAlgorithm, _options.PasswordHashIterations);
            _standInHash = _hashSettings.NewStandIn();
            // SLICE 2-5 attach data commands here: registered IRespCommandHandler instances are
            // indexed by their upper-case command name for O(1) case-insensitive dispatch below.
            _dataHandlers = (dataHandlers ?? Enumerable.Empty<IRespCommandHandler>())
                .ToDictionary(h => h.Name.ToUpperInvariant(), StringComparer.Ordinal);
            _logger = logger ?? NullLogger<RespConnectionHandler>.Instance;
        }

        /// <summary>The limits this door holds sign-ins to, for the state model's driver.</summary>
        internal RespAuthRateLimiter RateLimiter => _authRateLimiter;

        public override async Task OnConnectedAsync(ConnectionContext connection)
        {
            // TLS detection: when the listener was configured with RespWireOptions.ServerCertificate,
            // Kestrel performs the handshake before the handler runs and the TLS handshake feature
            // is present. Direct-SslStream callers (tests) are detected in HandleConnectionAsync.
            var confidential = connection.Features.Get<ITlsHandshakeFeature>() is not null;
            await using var stream = new DuplexPipeStream(connection.Transport);
            await HandleConnectionAsync(
                stream, connection.ConnectionClosed, confidential,
                alreadyAdmitted: connection.Items.ContainsKey(AdmittedItemKey),
                closeRequested: ProtocolConnectionClose.Requested(connection),
                // The ADDRESS only: including the ephemeral port would give every reconnect a fresh
                // budget and make the per-source cap inert. The shared key rule, as LDAP uses it.
                source: ProtocolSourceKey.Of(connection.RemoteEndPoint));
        }

        /// <summary>
        /// Drives one connection: read a command frame, dispatch it, write the reply, repeat.
        /// Written against a plain <see cref="Stream"/> so it runs identically over a real
        /// socket (tests, production). A wire-framing violation answers a clean protocol-error
        /// reply and closes (Redis semantics); connection-lifecycle faults are swallowed.
        /// <paramref name="confidentialTransport"/> marks a connection Kestrel already made
        /// confidential (TLS on the listener) — the transport gate consults it before any
        /// credential is read.
        /// </summary>
        internal async Task HandleConnectionAsync(
            Stream stream, CancellationToken ct, bool confidentialTransport = false,
            bool alreadyAdmitted = false, string? source = null, CancellationToken closeRequested = default)
        {
            // ---- Admission, BEFORE the codec reads a byte ----
            // The listener had NO connection cap at all: any peer could exhaust sockets, threads
            // and memory with no credentials. On the Kestrel path the slot is reserved even earlier
            // — by listener middleware at ACCEPT, ahead of the TLS handshake — and that connection
            // arrives marked, so taking it again here would halve the cap. Every other path (a
            // direct stream, a non-Kestrel host) still acquires here, so no path is uncapped.
            if (alreadyAdmitted)
            {
                await _sessions.RunAdmittedAsync(
                    ct, deadline => RunConnectionAsync(stream, deadline, ct, confidentialTransport, source, closeRequested));
                return;
            }

            await _sessions.RunAsync(
                ct,
                deadline => RunConnectionAsync(stream, deadline, ct, confidentialTransport, source, closeRequested),
                async () =>
                {
                    // A peer that never reads must not park the refusal on a full window.
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(_options.WriteTimeout);
                    await RespWriter.WriteAsync(stream, RespValue.Err(RespProtocol.TooManyConnectionsError), deadline.Token);
                });
        }

        private async Task RunConnectionAsync(
            Stream stream, ProtocolPreAuthDeadline deadline, CancellationToken ct,
            bool confidentialTransport, string? source = null, CancellationToken closeRequested = default)
        {
            var id = Interlocked.Increment(ref _connectionCounter);
            // A direct SslStream (tests, non-Kestrel hosts) is confidential too — detected on the
            // transport BEFORE it is wrapped below.
            var transportConfidential = confidentialTransport || stream is SslStream;
            // Every reply write is bounded: by the pre-auth deadline while one is armed, and by
            // WriteTimeout always. Without it a peer that pipelines commands and never reads parks
            // the flush on a full window and holds the slot past AuthenticationTimeout (unauth) or
            // IdleTimeout (auth). A door that requires no authentication has no pre-auth phase, so
            // only the write timeout applies there (H11).
            await using var bounded = new ProtocolWriteDeadlineStream(
                stream, _options.RequireAuthentication ? deadline : null, _options.WriteTimeout, _timeProvider);
            stream = bounded;
            var session = new RespSession(id)
            {
                // Peers with no known address share ONE bucket. A per-connection bucket gave every
                // reconnect a fresh per-source budget, so the cap bound nothing for such a peer;
                // the per-account cap still bounds guessing at any one login.
                Source = string.IsNullOrEmpty(source) ? ProtocolSourceKey.Of(null) : source,
                TransportConfidential = transportConfidential,
            };
            var reader = new RespReader(stream, _options.MaxBulkLength, _options.MaxAggregateElements, _options.MaxNestingDepth, _options.MaxFrameLength);
            // The pre-auth phase gets ONE cumulative deadline from connection start — not a fresh
            // AuthenticationTimeout per read. Otherwise a peer that sends any cheap frame (a failed
            // AUTH, a PING that answers NOAUTH) just before each read resets the timer forever and
            // holds an admission slot it never earned. The caller armed it; this loop only ever
            // reads the SHRINKING remainder, and a successful AUTH retires it below.
            // Whether the previous iteration ran authenticated: the credentialed→anonymous edge
            // (RESET) is the one transition that arms a fresh window (invariant 15).
            var wasAuthenticated = false;
            try
            {
                while (true)
                {
                    RespValue? frame;
                    IReadOnlyList<string> arguments;

                    // ---- Read deadline ----
                    // Unauthenticated: the REMAINING share of the one pre-auth budget (never reset).
                    // Authenticated: a fresh IdleTimeout per read — a pooled Redis client legitimately
                    // sits idle and each command resets the idle clock. Expiry cancels the in-flight
                    // read and the lifecycle catch closes.
                    // A front door that requires no authentication has no pre-auth phase to bound:
                    // its sessions never become IsAuthenticated, so keying the budget off that flag
                    // alone dropped every anonymous connection 30 seconds after connect. Such a
                    // session is treated as past the handshake and lives under the idle timeout,
                    // which an active client resets on every command.
                    // A successful AUTH (or HELLO … AUTH) retired the deadline itself, before its
                    // +OK was written (VerifyAsync). Nothing a peer reaches for free
                    // (PING, a failed AUTH, HELLO) touches it.
                    if (!session.IsAuthenticated && wasAuthenticated)
                        // RESET dropped a credentialed session back to anonymous. The deadline was
                        // retired by its AUTH, so without a fresh window that state would read with
                        // no timeout at all and hold its admission slot forever.
                        deadline.ReArmOnReturnToAnonymous();
                    wasAuthenticated = session.IsAuthenticated;
                    // A front door requiring no authentication never authenticates anyone, so its
                    // sessions would keep the pre-auth budget forever and be dropped one timeout
                    // after connect (H11). There is no pre-auth phase to bound there: such a
                    // session lives under the idle timeout from the start, WITHOUT retiring a
                    // deadline no credential paid for.
                    var pastHandshake = session.IsAuthenticated || !_options.RequireAuthentication;
                    // RESP leaves an unauthenticated read bounded by the pre-auth budget ALONE:
                    // an infinite AuthenticationTimeout there means no deadline, not an idle one.
                    var budget = deadline.ReadBudget(
                        pastHandshake, _options.IdleTimeout, clampToIdleWhileArmed: false);
                    if (budget is { } exhausted && exhausted <= TimeSpan.Zero)
                        return; // pre-auth budget spent without authenticating — drop the slot
                    using var readTimer = budget is { } window
                        ? new CancellationTokenSource(window, _timeProvider)
                        : new CancellationTokenSource();
                    // The host stopping ends the session between commands (ProtocolConnectionClose):
                    // the read for the next command is cancelled, the one being answered is not.
                    if (closeRequested.IsCancellationRequested)
                        return;
                    using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct, readTimer.Token, closeRequested);
                    var readToken = readDeadline.Token;

                    try
                    {
                        // Before the handshake the frame must look like AUTH/HELLO/PING/QUIT/RESET:
                        // a flat bulk-string array within MaxPreAuthFrameLength. A peer with no
                        // identity must not make the server buffer a MaxFrameLength frame.
                        frame = pastHandshake
                            ? await reader.ReadValueAsync(readToken)
                            : await reader.ReadUnauthenticatedCommandAsync(_options.MaxPreAuthFrameLength, readToken);
                        if (frame is null)
                            return; // clean EOF: peer closed

                        // ParseCommand belongs INSIDE this guard. A frame can be perfectly
                        // well-formed RESP yet not a command (`:1\r\n`, `+OK\r\n`, an array of
                        // integers): the decoder accepts it and ParseCommand raises the
                        // violation. Sitting outside, that throw matched neither this filter nor
                        // the outer IOException/OperationCanceledException one, so an
                        // unauthenticated peer could tear the connection down with four bytes —
                        // no -ERR reply, logged unhandled at error level (invariant 1).
                        arguments = ParseCommand(frame);
                    }
                    catch (Exception ex) when (ex is RespProtocolException or FormatException or OverflowException or ArgumentException)
                    {
                        // Malformed wire input from a (possibly unauthenticated) peer. Only the
                        // adapter's own curated RespProtocolException text is client-safe; any BCL
                        // parse fault sanitizes to a generic string (never forward internal detail).
                        var detail = ex is RespProtocolException ? ex.Message : "invalid input.";
                        _logger.LogDebug(ex, "resp protocol error; closing connection: {Detail}", BifrostQL.Server.Logging.LogText.Escape(detail));
                        await RespWriter.WriteAsync(stream, RespValue.Err(RespProtocol.ProtocolErrorPrefix + detail), ct);
                        return; // Redis closes the connection after a protocol error.
                    }

                    if (arguments.Count == 0)
                        continue; // Redis silently ignores an empty multibulk.

                    var keepOpen = await DispatchAsync(stream, session, deadline, frame, arguments, ct);
                    if (!keepOpen)
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                _logger.LogDebug(ex, "resp connection ended: {Reason}", ex.Message);
            }
        }

        /// <summary>
        /// Interprets a decoded frame as a command: an array of bulk/simple strings whose
        /// first element is the command name. Anything else is a protocol violation.
        /// </summary>
        private static IReadOnlyList<string> ParseCommand(RespValue frame)
        {
            if (frame is not RespArray { Items: { } items })
                throw new RespProtocolException("expected an array of bulk strings for a command.");
            var arguments = new string[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                arguments[i] = items[i] switch
                {
                    RespBulkString { Value: { } bytes } => Encoding.UTF8.GetString(bytes),
                    RespSimpleString s => s.Value,
                    _ => throw new RespProtocolException("command arguments must be bulk strings."),
                };
            }
            return arguments;
        }

        /// <summary>
        /// Dispatches one command case-insensitively. Returns whether the connection stays
        /// open (QUIT closes it). Plumbing commands that mutate session state are handled
        /// inline; every other name is looked up in the data-command seam, gated by auth.
        /// </summary>
        private async Task<bool> DispatchAsync(
            Stream stream, RespSession session, ProtocolPreAuthDeadline deadline, RespValue frame,
            IReadOnlyList<string> arguments, CancellationToken ct)
        {
            var name = arguments[0].ToUpperInvariant();
            switch (name)
            {
                case RespProtocol.Quit:
                    await Reply(stream, RespValue.Simple(RespProtocol.Ok), ct);
                    return false;

                case RespProtocol.Hello:
                    await HandleHelloAsync(stream, session, deadline, arguments, ct);
                    return true;

                case RespProtocol.Auth:
                    await HandleAuthAsync(stream, session, deadline, arguments, ct);
                    return true;

                case RespProtocol.Reset:
                    session.Reset();
                    await Reply(stream, RespValue.Simple(RespProtocol.ResetReply), ct);
                    return true;

                case RespProtocol.Ping:
                    if (await RequireAuthAsync(stream, session, ct))
                        await HandlePingAsync(stream, arguments, ct);
                    return true;

                case RespProtocol.Echo:
                    if (await RequireAuthAsync(stream, session, ct))
                        await HandleEchoAsync(stream, frame, ct);
                    return true;

                case RespProtocol.Select:
                    if (await RequireAuthAsync(stream, session, ct))
                        await HandleSelectAsync(stream, arguments, ct);
                    return true;

                case RespProtocol.Info:
                    if (await RequireAuthAsync(stream, session, ct))
                        await Reply(stream, RespValue.Bulk(BuildInfo(session)), ct);
                    return true;

                case RespProtocol.Command:
                    // redis-cli probes COMMAND DOCS on connect; a minimal empty reply lets it
                    // proceed without pretending to expose a command catalog.
                    if (await RequireAuthAsync(stream, session, ct))
                        await Reply(stream, RespValue.Arr(), ct);
                    return true;

                case RespProtocol.Client:
                    // redis-cli sends CLIENT SETINFO/SETNAME after HELLO; acknowledge minimally.
                    if (await RequireAuthAsync(stream, session, ct))
                        await Reply(stream, RespValue.Simple(RespProtocol.Ok), ct);
                    return true;

                default:
                    await DispatchDataCommandAsync(stream, session, name, arguments, ct);
                    return true;
            }
        }

        // ---- plumbing commands ------------------------------------------------

        private static async Task HandlePingAsync(Stream stream, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            // PING with no argument → +PONG; PING <msg> echoes the argument as a bulk string.
            var reply = arguments.Count > 1
                ? (RespValue)RespValue.Bulk(arguments[1])
                : RespValue.Simple(RespProtocol.Pong);
            await Reply(stream, reply, ct);
        }

        /// <summary>
        /// ECHO &lt;message&gt;. Returns the single message argument verbatim as a bulk string. Redis
        /// clients use ECHO as the per-connection handshake tracer, so answering it is what lets a real
        /// StackExchange.Redis / redis-cli client complete its connection to this front door.
        ///
        /// <para>Echoes the RAW argument bytes straight off the decoded frame, NOT the UTF-8-decoded
        /// command string: ECHO must be binary-safe (StackExchange.Redis's tracer is a 16-byte binary
        /// GUID), and round-tripping through the string dispatch path would re-encode non-UTF-8 bytes and
        /// change the bulk length, desyncing the client. This is the one command that needs the frame.</para>
        /// </summary>
        private static async Task HandleEchoAsync(Stream stream, RespValue frame, CancellationToken ct)
        {
            if (frame is RespArray { Items: { Count: 2 } items } && items[1] is RespBulkString { Value: { } raw })
            {
                await Reply(stream, new RespBulkString(raw), ct);
                return;
            }
            await Reply(stream, RespValue.Err(RespProtocol.WrongArgCount(RespProtocol.Echo)), ct);
        }

        /// <summary>
        /// SELECT db. BifrostQL exposes a single logical namespace, not Redis' 16 numbered
        /// databases; index 0 is accepted (Redis' default DB), any other index is rejected
        /// honestly with the standard out-of-range error rather than silently mapped. This is
        /// the documented SELECT semantics for this front door.
        /// </summary>
        private static async Task HandleSelectAsync(Stream stream, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            if (arguments.Count == 2 && int.TryParse(arguments[1], out var index) && index == 0)
            {
                await Reply(stream, RespValue.Simple(RespProtocol.Ok), ct);
                return;
            }
            await Reply(stream, RespValue.Err(RespProtocol.DbIndexOutOfRangeError), ct);
        }

        /// <summary>
        /// HELLO [protover [AUTH user pass] [SETNAME name]]. Negotiates the RESP protocol
        /// version, optionally authenticates inline, and returns the server-info reply as a
        /// map (RESP3) or a flat pair array (RESP2), per the negotiated version. On an
        /// auth-required front door, HELLO without an established identity and without inline
        /// AUTH is refused with NOAUTH — the protocol is not switched.
        /// </summary>
        private async Task HandleHelloAsync(
            Stream stream, RespSession session, ProtocolPreAuthDeadline deadline, IReadOnlyList<string> arguments,
            CancellationToken ct)
        {
            var requestedProtocol = session.Protocol;
            var index = 1;

            if (index < arguments.Count && !IsHelloOption(arguments[index]))
            {
                if (!int.TryParse(arguments[index], out var protocol) ||
                    (protocol != RespProtocol.Resp2 && protocol != RespProtocol.Resp3))
                {
                    await Reply(stream, RespValue.Err(RespProtocol.NoProtoError), ct);
                    return;
                }
                requestedProtocol = protocol;
                index++;
            }

            string? authUser = null, authPass = null, setName = null;
            while (index < arguments.Count)
            {
                var option = arguments[index].ToUpperInvariant();
                if (option == RespProtocol.HelloAuthOption && index + 2 < arguments.Count)
                {
                    authUser = arguments[index + 1];
                    authPass = arguments[index + 2];
                    index += 3;
                }
                else if (option == RespProtocol.HelloSetNameOption && index + 1 < arguments.Count)
                {
                    setName = arguments[index + 1];
                    index += 2;
                }
                else
                {
                    await Reply(stream, RespValue.Err("ERR Syntax error in HELLO"), ct);
                    return;
                }
            }

            if (authUser is not null)
            {
                // Same transport gate as AUTH: inline HELLO credentials obey the identical
                // confidentiality requirement, checked before the credential is resolved.
                if (!await RequireConfidentialTransportAsync(stream, session, ct))
                    return;
                if (await SignInAsync(session, deadline, authUser, authPass ?? string.Empty, ct) is { } refusal)
                {
                    await Reply(stream, RespValue.Err(refusal), ct);
                    return;
                }
            }
            else if (_options.RequireAuthentication && !session.IsAuthenticated)
            {
                await Reply(stream, RespValue.Err(RespProtocol.HelloNoAuthError), ct);
                return;
            }

            if (setName is not null)
                session.Name = setName;
            session.Protocol = requestedProtocol;
            await Reply(stream, BuildHelloReply(session), ct);
        }

        /// <summary>AUTH &lt;password&gt; (default user) or AUTH &lt;user&gt; &lt;password&gt;.</summary>
        private async Task HandleAuthAsync(
            Stream stream, RespSession session, ProtocolPreAuthDeadline deadline, IReadOnlyList<string> arguments,
            CancellationToken ct)
        {
            // Transport gate BEFORE the credential is resolved or compared — the same invariant
            // the LDAP simple-bind gate enforces. The refusal is uniform and names the transport
            // only, so a cleartext peer cannot distinguish an existing account from a missing one.
            if (!await RequireConfidentialTransportAsync(stream, session, ct))
                return;

            string user, pass;
            switch (arguments.Count)
            {
                case 2:
                    user = RespProtocol.DefaultUser;
                    pass = arguments[1];
                    break;
                case 3:
                    user = arguments[1];
                    pass = arguments[2];
                    break;
                default:
                    await Reply(stream, RespValue.Err("ERR wrong number of arguments for 'auth' command"), ct);
                    return;
            }

            if (await SignInAsync(session, deadline, user, pass, ct) is { } refusal)
            {
                // Redis keeps the connection usable after a failed AUTH so the client can retry.
                await Reply(stream, RespValue.Err(refusal), ct);
                return;
            }
            await Reply(stream, RespValue.Simple(RespProtocol.Ok), ct);
        }

        // ---- authentication (fail-closed) ------------------------------------

        /// <summary>
        /// The transport gate every credential-bearing command (AUTH, HELLO … AUTH) passes
        /// BEFORE the credential is resolved or compared. A cleartext connection is refused
        /// unless the deployment configured TLS (<see cref="RespWireOptions.ServerCertificate"/>)
        /// or explicitly opted into cleartext credentials
        /// (<see cref="RespWireOptions.AllowCleartextAuth"/> — development only, default off).
        /// The refusal is uniform and names the transport only: it never varies by account, so a
        /// cleartext peer cannot distinguish an existing user from a missing one. RESP has no
        /// STARTTLS, so there is no in-band upgrade path — the listener terminates TLS or the
        /// connection is not confidential.
        /// </summary>
        private async Task<bool> RequireConfidentialTransportAsync(
            Stream stream, RespSession session, CancellationToken ct)
        {
            if (session.TransportConfidential || _options.AllowCleartextAuth)
                return true;
            _logger.LogWarning(
                "resp: refused a credential-bearing AUTH over a cleartext transport on port {Port} " +
                "(TLS not configured and AllowCleartextAuth is off).",
                _options.Port);
            await Reply(stream, RespValue.Err(RespProtocol.CleartextAuthRefusedError), ct);
            return false;
        }

        /// <summary>
        /// One sign-in, by AUTH or inline <c>HELLO … AUTH</c>, held to the limits. Returns null when the
        /// session is authenticated, else the error to answer.
        ///
        /// <para>The limits are checked BEFORE the credential is resolved or compared, so a guessing
        /// loop is refused at essentially no cost. That refusal names only the rate limit: varying it by
        /// whether the account exists would rebuild the enumeration oracle the uniform WRONGPASS reply
        /// exists to prevent.</para>
        /// </summary>
        private async Task<string?> SignInAsync(
            RespSession session, ProtocolPreAuthDeadline deadline, string user, string pass, CancellationToken ct)
        {
            if (!_authRateLimiter.TryBegin(session.Source, user, out var attempt))
            {
                // The account is deliberately absent from the log line as well as the reply.
                _logger.LogWarning(
                    "resp: authentication attempt refused by the rate limiter (source {Source}).", session.Source);
                return RespProtocol.AuthRateLimitedError;
            }

            // Without an answer from the store no password is checked, so the attempt does not count.
            var outcome = RespAuthRateLimiter.Outcome.NotChecked;
            try
            {
                var login = await _credentials.FindAsync(user, ct);
                outcome = RespAuthRateLimiter.Outcome.Failed;
                if (!await VerifyAsync(session, deadline, user, WithDeclaredHashSettings(user, login), pass, ct))
                    return RespProtocol.WrongPassError;
                outcome = RespAuthRateLimiter.Outcome.SignedIn;
                return null;
            }
            finally
            {
                _authRateLimiter.Complete(attempt, outcome);
            }
        }

        /// <summary>
        /// The login, or null when its hash does not have the declared algorithm and iteration count. An
        /// unknown name is verified against a hash with the declared settings, so every login that is
        /// served must have them too; one that differs is answered like an unknown name, and the
        /// operator is told in the log.
        /// </summary>
        private RespLogin? WithDeclaredHashSettings(string user, RespLogin? login)
        {
            if (login is null)
                return null;
            var settings = RespPasswordHashSettings.Of(login.PasswordHash);
            if (settings == _hashSettings)
                return login;
            _logger.LogError(
                "resp: login {Username} is refused: its password hash has {Settings}, but RespWireOptions declares " +
                "{DeclaredAlgorithm} with {DeclaredIterations} iterations. Set PasswordHashAlgorithm and " +
                "PasswordHashIterations to what the credential store uses, or hash this login's password again.",
                LogText.Escape(user),
                settings is { } found ? $"{found.Algorithm} with {found.Iterations} iterations" : "another format than PasswordHasher's",
                _hashSettings.Algorithm, _hashSettings.Iterations);
            return null;
        }

        /// <summary>
        /// Verifies the supplied password against the resolved login in constant time and,
        /// only on a match, projects the candidate principal into a Bifrost identity. Returns
        /// false — leaving the session unauthenticated — on an unknown user, a wrong password,
        /// or an identity that does not project (never establishes an anonymous session).
        /// </summary>
        private async Task<bool> VerifyAsync(
            RespSession session, ProtocolPreAuthDeadline deadline, string user, RespLogin? login, string pass,
            CancellationToken ct)
        {
            // Run the hash verification UNCONDITIONALLY against the real hash or the stand-in,
            // BEFORE the null/existence check, so an unknown user spends the same
            // PBKDF2 work as a wrong password and is not distinguishable by timing —
            // short-circuiting on `login is null` would skip the verify and leak it (invariant 2).
            var hash = login?.PasswordHash ?? _standInHash;
            var matches = _passwordHasher.VerifyHashedPassword(user, hash, pass)
                != PasswordVerificationResult.Failed;
            if (login is null || !matches)
                return false;

            // The password proved the caller holds the secret; it does NOT by itself grant a
            // Bifrost identity. Project the candidate principal through the shared auth seam and
            // refuse unless it yields a real (non-empty) user context — fail closed, never anonymous.
            var userContext = await AdapterIdentityProjection.TryProjectAsync(
                _authFactory, _services, login.Principal, _logger, "resp", ct);
            if (userContext is null)
                return false;

            session.Authenticate(userContext);
            // Retired here, before the caller writes +OK: a client that has read the OK is entitled
            // to an authenticated session. Retiring on the next loop pass left a window in which
            // the pre-auth timer (and the write bound riding on it) could still close a session
            // the client had been told was authenticated. This is the one credentialed action
            // that retires the deadline (invariant 15).
            deadline.RetireOnCredentialedAction();
            return true;
        }

        // ---- data-command seam + auth gate -----------------------------------

        private async Task DispatchDataCommandAsync(
            Stream stream, RespSession session, string name, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            // SLICE 2-5 attach data commands here: a registered IRespCommandHandler answers
            // read/write commands under the authenticated identity. Slice 1 registers none, so
            // every non-plumbing command is an unknown command.
            if (!_dataHandlers.TryGetValue(name, out var handler))
            {
                await Reply(stream, RespValue.Err(RespProtocol.UnknownCommand(arguments)), ct);
                return;
            }
            if (handler.RequiresAuthentication && !await RequireAuthAsync(stream, session, ct))
                return;

            var reply = await handler.HandleAsync(
                new RespCommandContext(arguments, session, _services, _options.Endpoint), ct);
            await Reply(stream, reply, ct);
        }

        /// <summary>
        /// Enforces the identity gate for a command that needs one: on an auth-required front
        /// door, an unauthenticated session is answered NOAUTH and the command is skipped.
        /// Returns whether the command may proceed.
        /// </summary>
        private async Task<bool> RequireAuthAsync(Stream stream, RespSession session, CancellationToken ct)
        {
            if (!_options.RequireAuthentication || session.IsAuthenticated)
                return true;
            await Reply(stream, RespValue.Err(RespProtocol.NoAuthError), ct);
            return false;
        }

        // ---- replies ----------------------------------------------------------

        private static Task Reply(Stream stream, RespValue value, CancellationToken ct)
            => RespWriter.WriteAsync(stream, value, ct);

        /// <summary>Builds the HELLO server-info reply: a RESP3 map or a RESP2 flat pair array, per the negotiated version.</summary>
        private static RespValue BuildHelloReply(RespSession session)
        {
            var entries = new (string Key, RespValue Value)[]
            {
                (RespProtocol.HelloServer, RespValue.Bulk(RespProtocol.ServerName)),
                (RespProtocol.HelloVersion, RespValue.Bulk(RespProtocol.ServerVersion)),
                (RespProtocol.HelloProto, RespValue.Int(session.Protocol)),
                (RespProtocol.HelloId, RespValue.Int(session.Id)),
                (RespProtocol.HelloMode, RespValue.Bulk(RespProtocol.ServerMode)),
                (RespProtocol.HelloRole, RespValue.Bulk(RespProtocol.ServerRole)),
                (RespProtocol.HelloModules, new RespArray(Array.Empty<RespValue>())),
            };

            if (session.Protocol == RespProtocol.Resp3)
            {
                return new RespMap(entries
                    .Select(e => new KeyValuePair<RespValue, RespValue>(RespValue.Bulk(e.Key), e.Value))
                    .ToList());
            }

            var flat = new List<RespValue>(entries.Length * 2);
            foreach (var (key, value) in entries)
            {
                flat.Add(RespValue.Bulk(key));
                flat.Add(value);
            }
            return new RespArray(flat);
        }

        /// <summary>Builds a minimal, parseable INFO <c># Server</c> section (<c>key:value</c> lines).</summary>
        private static string BuildInfo(RespSession session)
        {
            var sb = new StringBuilder();
            sb.Append("# Server\r\n");
            sb.Append($"redis_version:{RespProtocol.ServerVersion}\r\n");
            sb.Append($"server_name:{RespProtocol.ServerName}\r\n");
            sb.Append($"redis_mode:{RespProtocol.ServerMode}\r\n");
            sb.Append($"role:{RespProtocol.ServerRole}\r\n");
            sb.Append($"connected_client_id:{session.Id}\r\n");
            sb.Append($"proto:{session.Protocol}\r\n");
            return sb.ToString();
        }

        private static bool IsHelloOption(string argument)
        {
            var upper = argument.ToUpperInvariant();
            return upper == RespProtocol.HelloAuthOption || upper == RespProtocol.HelloSetNameOption;
        }
    }
}
