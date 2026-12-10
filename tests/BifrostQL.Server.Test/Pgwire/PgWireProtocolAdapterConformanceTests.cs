using System.Security.Claims;
using BifrostQL.AdapterConformance;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Test;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server.Test.Pgwire
{
    /// <summary>
    /// Runs the shared protocol-adapter security-conformance suite against the pgwire front
    /// door. Every read is issued as a real SELECT over the ACTUAL pgwire wire (SSL-less
    /// cleartext handshake → simple Query) through <see cref="PgWireLoopback"/>, reaching the
    /// same transformer-pipeline <see cref="IQueryIntentExecutor"/> the base fixture builds —
    /// so tenant isolation, soft-delete, policy read guards and parameterization are proven on
    /// the wire, not shortcut into core.
    ///
    /// <para><b>Read-only.</b> pgwire slices 1-6 implement no write path, so
    /// <see cref="AdapterSupportsMutations"/> stays false and the kit's mutation facts are
    /// skipped by design — an honest reflection of the adapter's surface, not an opt-out.</para>
    ///
    /// <para><b>Sanitized rejections.</b> Per protocol-adapter-security invariant 3 the wire
    /// maps every non-translation fault to a generic internal_error string, and per invariant 10
    /// it maps an authorization denial (tenant-context-required, policy-read-deny) by CONDITION
    /// to 42501 insufficient_privilege; either way the specific reason is logged server-side,
    /// never sent to the client. So <see cref="ExpectedRejectionFragment"/> is overridden to the sanitized
    /// wire text: the fail-closed facts still prove the read is REJECTED (the wire returns an
    /// ErrorResponse and <see cref="ExecuteReadAsync"/> throws — zero rows delivered), while
    /// honoring the adapter's no-leak contract. The positive facts (tenant sees only its own
    /// rows, tenant/soft-delete WHERE present in the generated SQL, values bind as parameters)
    /// carry the security proof that the pipeline actually ran.</para>
    /// </summary>
    public sealed class PgWireProtocolAdapterConformanceTests : ProtocolAdapterConformanceTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        // pgwire is not an HTTP-endpoint adapter: it is driven here on its own loopback front
        // door bound to the fixture's real executor, so nothing is registered on the HTTP
        // endpoint options. The base host still builds the transformer-pipeline executor and
        // the SQL-capture observer this derivation relies on.
        protected override void RegisterAdapter(BifrostMultiDbOptions options) { }

        // No write path exists on the pgwire wire; the mutation facts are correctly skipped.
        protected override bool AdapterSupportsMutations => false;

        // The wire withholds the specific rejection reason (invariant 3); the fail-closed
        // facts assert the sanitized text the client actually receives.
        // Both fail-closed conditions the kit exercises (tenant-context-required and
        // policy-read-deny) are authorization denials, which the wire maps by CONDITION to
        // SQLSTATE 42501 rather than the XX000 internal-fault bucket — XX000 tells a driver
        // the server faulted and the query is worth retrying, which a denial never is. The
        // message stays identifier-free, so invariant 3 is unaffected.
        protected override string ExpectedRejectionFragment(string canonicalServerFragment)
            => PgWireProtocol.AccessDeniedErrorMessage;

        // Reject: the wire speaks SQL (SELECT id, body FROM documents), so the selection is
        // explicit and refused. The translator resolves column names against the caller's read
        // projection, so a denied column answers exactly like a nonexistent one (42703, invariant
        // 9) before the pipeline's column guard is reached; selecting and filtering it alike.
        protected override DeniedColumnSelectionExpectation DeniedColumnSelection => DeniedColumnSelectionExpectation.Reject;

        protected override string ExpectedSelectRejectionFragment(string canonicalServerFragment)
            => "column \"body\" does not exist";

        protected override string ExpectedFilterRejectionFragment(string canonicalServerFragment)
            => "column \"body\" does not exist";

        // ---- (a2) malformed pre-auth wire input ------------------------------
        //
        // pgwire is where invariant 1 and invariant 5 were both first found: a protocol exception
        // outside the handler's catch filter, then an OverflowException out of a Bind-parameter
        // decode on a boundary value. Both reached Kestrel unhandled on one adversary-controlled
        // message. The kit's corpus goes through the REAL connection loop.

        protected override bool AdapterSupportsMalformedFrameProbe => true;

        protected override async Task<MalformedFrameOutcome> ProbeMalformedFrameAsync(byte[] frame)
        {
            var handler = new PgConnectionHandler(
                new FakePgCredentialStore(),
                BifrostAuthContextFactory.Instance,
                new ServiceCollection().BuildServiceProvider(),
                new PgWireOptions());

            return await ProbeAsync(frame, (wire, ct) => handler.HandleConnectionAsync(wire, ct));
        }

        // ---- kit fact (b): admission before the TLS handshake ----------------
        //
        // pgwire negotiates TLS IN BAND: the peer sends SSLRequest and the server answers 'S'
        // before any handshake. The slot must be taken ahead of that exchange, not after it — the
        // SSLRequest/GSSENCRequest ping-pong and the handshake it leads to are exactly the work an
        // unadmitted peer would otherwise force for free.

        // The host's own URLs still bind beside this adapter's code-declared listener (kit fact
        // HostingUrls_StillBind_BesideTheAdaptersListener; ProtocolHostUrlCarryOver).
        protected override bool AdapterDeclaresItsOwnListener => true;

        protected override void AddAdapterOnPort(IServiceCollection services, int port)
        {
            services.AddSingleton<IPgCredentialStore>(new PgConformanceCredentialStore());
            services.AddSingleton<IBifrostAuthContextFactory>(BifrostAuthContextFactory.Instance);
            services.AddBifrostPgwire(o =>
            {
                o.Port = port;
                o.ServerCertificate = ProtocolTlsAdmissionHarness.SelfSigned();
            });
        }

        protected override bool AdapterSupportsTlsAdmissionProbe => true;

        protected override async Task<TlsAdmissionProbe> ProbeTlsAdmissionAsync()
        {
            var (slots, closed, handshook) = await ProtocolTlsAdmissionHarness.ProbeAsync(
                async (port, certificate) =>
                {
                    var host = await new HostBuilder().ConfigureWebHost(web =>
                    {
                        web.UseKestrel();
                        web.UseUrls();
                        web.ConfigureServices(services =>
                        {
                            services.AddSingleton<IPgCredentialStore>(new PgConformanceCredentialStore());
                            services.AddSingleton<IBifrostAuthContextFactory>(BifrostAuthContextFactory.Instance);
                            services.AddBifrostPgwire(o =>
                            {
                                o.Port = port;
                                o.MaxConnections = 1;
                                o.ServerCertificate = certificate;
                            });
                        });
                        web.Configure(_ => { });
                    }).StartAsync();

                    return ((IAsyncDisposable)new ProtocolTlsAdmissionHarness.HostStopper(host),
                        () => host.Services.GetRequiredService<PgwireConnectionLimiter>().Count);
                },
                TryNegotiateSslRequestAsync);

            return new TlsAdmissionProbe
            {
                SlotsHeldBySilentPeer = slots,
                OverCapPeerClosed = closed,
                OverCapPeerCompletedTlsHandshake = handshook,
            };
        }

        /// <summary>
        /// pgwire's in-band upgrade, driven as a client: SSLRequest, then the handshake if the
        /// server answered 'S'. Reports completion rather than throwing — an over-cap peer is
        /// answered with a 53300 ErrorResponse ('E') and closed, which is a refusal, not an error.
        /// </summary>
        private static async Task<bool> TryNegotiateSslRequestAsync(System.Net.Sockets.TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                var packet = new byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), 8);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(
                    packet.AsSpan(4, 4), PgWireProtocol.SslRequestCode);
                await stream.WriteAsync(packet);
                await stream.FlushAsync();

                var response = new byte[1];
                await stream.ReadExactlyAsync(response).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (response[0] != (byte)'S')
                    return false; // 'E' (refused at the door) or 'N' (TLS declined): no handshake

                var ssl = new System.Net.Security.SslStream(stream, leaveInnerStreamOpen: true);
                await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                }).WaitAsync(TimeSpan.FromSeconds(5));
                return true;
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException
                                          or OperationCanceledException or TimeoutException
                                          or EndOfStreamException or ObjectDisposedException
                                          or InvalidOperationException or System.Net.Sockets.SocketException)
            {
                return false;
            }
        }

        /// <summary>
        /// A credential store the probe never reaches: the fact ends at admission, before any
        /// StartupMessage. Registering one is only what makes the listener start (the registration
        /// is fail-closed without it).
        /// </summary>
        private sealed class PgConformanceCredentialStore : IPgCredentialStore
        {
            public Task<PgLogin?> FindAsync(string username, CancellationToken ct)
                => Task.FromResult<PgLogin?>(null);
        }

        protected override async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteReadAsync(
            ConformanceReadRequest request)
        {
            var executor = Host.Services.GetRequiredService<IQueryIntentExecutor>();
            var sql = PgWireLoopback.BuildSelect(request.Table, request.Columns, request.Filter);

            // A null principal models "no tenant identity". The wire cannot authenticate
            // "nobody", so it authenticates an identity that simply carries no tenant claim —
            // the tenant transformer then fails closed exactly as the kit intends.
            var principal = request.Principal ?? NoTenantPrincipal();

            var result = await PgWireLoopback.RunAsync(executor, principal, sql, request.Endpoint, Timeout,
                Host.Services.GetRequiredService<IBifrostAuthContextFactory>());
            if (result.HasError)
                throw new PgWireQueryException(result.ErrorSqlState!, result.ErrorMessage!);

            return PgWireLoopback.Decode(result);
        }

        // ---- (c2) table existence probe -------------------------------------

        protected override bool AdapterSupportsTableExistenceProbe => true;

        protected override async Task<string> ProbeTableReadAsync(string table, ClaimsPrincipal principal)
        {
            var executor = Host.Services.GetRequiredService<IQueryIntentExecutor>();
            var result = await PgWireLoopback.RunAsync(executor, principal, $"SELECT id FROM {table}", EndpointPath, Timeout);
            return string.Join("\n",
                $"sqlstate={result.ErrorSqlState} message={result.ErrorMessage}",
                $"tag={result.CommandTag} status={result.TransactionStatus}",
                "fields=" + string.Join(",", result.Fields.Select(f => f.Name)),
                "rows=" + result.Rows.Count);
        }

        // ---- (e) pre-auth attempt limiter -----------------------------------
        //
        // Every pgwire connection carries one password attempt, and PgAuthRateLimiter caps them
        // per source IP and per login BEFORE the credential store is consulted (no PBKDF2 work
        // for an over-cap peer). One handler (one limiter) serves the whole fact; each attempt is
        // a fresh connection from the same source, which is the reconnect loop the limiter exists
        // for. Cleartext keeps the probe simple: the limiter sits ahead of the method choice.

        protected override bool AdapterSupportsAuthRateLimit => true;

        protected override int AuthAttemptBudget => 3;

        protected override string KnownAuthAccount => "conformance-known";

        private const string AuthProbeSource = "203.0.113.90";

        private CountingPgCredentialStore? _authStore;
        private PgConnectionHandler? _authHandler;

        protected override async Task<AuthAttemptOutcome> AttemptAuthAsync(string account, string secret)
        {
            _authStore ??= new CountingPgCredentialStore(new FakePgCredentialStore()
                .Add(KnownAuthAccount, "conformance-right-secret", NoTenantPrincipal()));
            _authHandler ??= new PgConnectionHandler(
                _authStore,
                BifrostAuthContextFactory.Instance,
                new ServiceCollection().BuildServiceProvider(),
                new PgWireOptions
                {
                    AuthMethod = PgAuthMethod.Cleartext,
                    AllowCleartextPasswordWithoutTls = true, // the loopback probe is not TLS
                    MaxAuthAttemptsPerSource = AuthAttemptBudget,
                    MaxAuthAttemptsPerAccount = AuthAttemptBudget,
                });

            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            using var clientSocket = new System.Net.Sockets.TcpClient();
            var connect = clientSocket.ConnectAsync(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
            using var serverSocket = await listener.AcceptTcpClientAsync();
            await connect;
            var server = _authHandler.HandleConnectionAsync(serverSocket.GetStream(), CancellationToken.None, AuthProbeSource);
            try
            {
                var lookupsBefore = _authStore.Lookups;
                var client = new PgHandshakeClient(clientSocket.GetStream());
                await client.SendStartupAsync(account);

                var (type, body) = await client.ReadNextMessageAsync().WaitAsync(Timeout);
                string wireText;
                bool refused;
                if (type == PgWireProtocol.ErrorResponse)
                {
                    // Refused before the password was even requested: the raw ErrorResponse
                    // body is the wire text, compared byte-for-byte by the kit.
                    refused = true;
                    wireText = Convert.ToHexString(body);
                }
                else
                {
                    using var password = new MemoryStream();
                    password.Write(System.Text.Encoding.UTF8.GetBytes(secret));
                    password.WriteByte(0);
                    await client.SendRawFrontendAsync(PgWireProtocol.PasswordMessage, password.ToArray());
                    var result = await client.WaitForReadyOrErrorAsync().WaitAsync(Timeout);
                    refused = result.WasRejected;
                    wireText = $"{result.ErrorSqlState}:{result.ErrorMessage}";
                }

                return new AuthAttemptOutcome
                {
                    Refused = refused,
                    WireText = refused ? wireText : null,
                    CredentialResolved = _authStore.Lookups > lookupsBefore,
                };
            }
            finally
            {
                clientSocket.Dispose();
                try { await server.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* teardown races on dispose are expected */ }
                listener.Stop();
            }
        }

        /// <summary>A credential store that counts resolutions, so the kit can prove an over-cap refusal never reaches it.</summary>
        private sealed class CountingPgCredentialStore(IPgCredentialStore inner) : IPgCredentialStore
        {
            private int _lookups;

            public int Lookups => Volatile.Read(ref _lookups);

            public Task<PgLogin?> FindAsync(string username, CancellationToken ct)
            {
                Interlocked.Increment(ref _lookups);
                return inner.FindAsync(username, ct);
            }
        }

        /// <summary>An authenticated identity with no tenant claim — the wire equivalent of the kit's null principal.</summary>
        private static ClaimsPrincipal NoTenantPrincipal() =>
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user-no-tenant") }, authenticationType: "pgwire"));
    }
}
