using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// The PostgreSQL wire-protocol front door as an <see cref="IProtocolAdapter"/>.
    /// Per-connection work is done by <see cref="PgConnectionHandler"/> bound onto a
    /// Kestrel TCP listener (see <c>AddBifrostPgwire</c>); this adapter owns the
    /// front-door lifecycle and the startup-time configuration guard.
    ///
    /// <para><b>Fail fast.</b> <see cref="StartAsync"/> throws when no server
    /// certificate is configured, aborting host startup rather than bringing the port
    /// up in a state where it would answer 'N' to every SSLRequest and invite
    /// credentials across the wire in the clear. The credential store is a hard DI
    /// dependency for the same reason — there is no anonymous default.</para>
    /// </summary>
    public sealed class PgWireAdapter : IProtocolAdapter
    {
        private readonly PgWireOptions _options;
        private readonly IPgCredentialStore _credentials;
        private readonly ILogger<PgWireAdapter> _logger;

        public PgWireAdapter(
            PgWireOptions options,
            IPgCredentialStore credentials,
            ILogger<PgWireAdapter>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
            _logger = logger ?? NullLogger<PgWireAdapter>.Instance;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (_options.ServerCertificate is null)
                throw new InvalidOperationException(
                    "PgWireOptions.ServerCertificate is required: the pgwire front door refuses to " +
                    "start without TLS, so credentials are never invited across the wire in the clear.");

            if (_options.WriteTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(_options.WriteTimeout), _options.WriteTimeout,
                    "pgwire WriteTimeout must be positive: an unbounded write lets a peer that stops reading hold its slot forever.");

            if (_options.MaxSessionStatementBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(_options.MaxSessionStatementBytes), _options.MaxSessionStatementBytes,
                    "pgwire MaxSessionStatementBytes must be positive.");
            if (_options.MaxSessionPortalBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(_options.MaxSessionPortalBytes), _options.MaxSessionPortalBytes,
                    "pgwire MaxSessionPortalBytes must be positive.");

            if (_options.ScramIterations < 1)
                throw new ArgumentOutOfRangeException(nameof(_options.ScramIterations), _options.ScramIterations,
                    "pgwire ScramIterations must be at least 1: it is the iteration count of the credential store's verifiers.");
            if (_options.ScramSaltLength is < 1 or > PgScramVerifier.MaxSaltLength)
                throw new ArgumentOutOfRangeException(nameof(_options.ScramSaltLength), _options.ScramSaltLength,
                    $"pgwire ScramSaltLength must be 1..{PgScramVerifier.MaxSaltLength}: it is the salt length of the credential store's verifiers.");

            if (_options.AuthMethod == PgAuthMethod.ScramSha256 && string.IsNullOrEmpty(_options.DecoySaltSecret))
                _logger.LogWarning(
                    "pgwire: DecoySaltSecret is not set, so the salt answered for an unknown login name comes from a " +
                    "random key made at start: it changes with a restart and differs between instances. Set " +
                    "DecoySaltSecret to the same value on every instance to keep it the same.");

            if (_options.AuthMethod == PgAuthMethod.Cleartext && _options.AllowCleartextPasswordWithoutTls)
                _logger.LogWarning(
                    "pgwire: AllowCleartextPasswordWithoutTls is ON — passwords may cross the wire in the " +
                    "clear for clients that skip SSLRequest. This is a development-only override; turn it " +
                    "off (and rely on TLS or SCRAM) for any real deployment.");

            _logger.LogInformation(
                "pgwire front door ready on port {Port} (auth: {AuthMethod}, endpoint: {Endpoint}).",
                _options.Port, _options.AuthMethod, _options.Endpoint ?? "(default)");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
