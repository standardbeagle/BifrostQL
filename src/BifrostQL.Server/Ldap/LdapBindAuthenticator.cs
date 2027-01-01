using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BifrostQL.Server.Ldap
{
    /// <summary>
    /// The LDAP simple-bind credential verifier (criterion 1). It resolves the configured account via
    /// a pluggable <see cref="ILdapCredentialStore"/>, verifies the presented password against the
    /// stored HASH via a pluggable <see cref="ILdapPasswordHasher"/> (never a plaintext compare, no
    /// default ambient store — both seams are required, so binds fail closed until a deployment wires
    /// them), and projects the candidate principal through the shared
    /// <see cref="IBifrostAuthContextFactory"/> every transport uses.
    ///
    /// <para><b>Anti-enumeration (invariant 2).</b> The adaptive-hash verify runs UNCONDITIONALLY
    /// against the account's hash or a decoy hash, and the existence/enabled checks are AND-ed AFTER
    /// the compare — never short-circuited before it. So an unknown DN, a wrong password, and a
    /// disabled account all perform the same hash work and are timing-indistinguishable, and every
    /// failure class (those three plus a subject-less principal and an unmapped issuer) returns the
    /// SAME uniform invalidCredentials result (criterion 2).</para>
    ///
    /// <para><b>Hardening (criterion 3).</b> The limits on failed binds (<see cref="LdapBindRateLimiter"/>) and an oversized
    /// password are both refused BEFORE any hash work (a rate-limit trip or a hash-DoS attempt costs
    /// nothing); the presented password is zeroed after the verify; every attempt is reported to the
    /// optional <see cref="ILdapBindObserver"/> as a secret-free audit record that also drives the
    /// deployment's lockout policy. No verifier/store fault ever reaches the wire — a store exception
    /// is logged server-side and the bind fails as invalidCredentials (invariant 3).</para>
    /// </summary>
    internal sealed class LdapBindAuthenticator
    {
        private readonly ILdapCredentialStore _store;
        private readonly ILdapPasswordHasher _hasher;
        private readonly IBifrostAuthContextFactory _authFactory;
        private readonly LdapWireOptions _options;
        private readonly IServiceProvider? _services;
        private readonly LdapBindRateLimiter _rateLimiter;
        private readonly ILdapBindObserver? _observer;
        private readonly Func<DateTimeOffset> _clock;
        private readonly ILogger _logger;

        public LdapBindAuthenticator(
            ILdapCredentialStore store,
            ILdapPasswordHasher hasher,
            IBifrostAuthContextFactory authFactory,
            LdapWireOptions options,
            IServiceProvider? services = null,
            LdapBindRateLimiter? rateLimiter = null,
            ILdapBindObserver? observer = null,
            Func<DateTimeOffset>? clock = null,
            ILogger? logger = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
            _authFactory = authFactory ?? throw new ArgumentNullException(nameof(authFactory));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _services = services;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _rateLimiter = rateLimiter ?? new LdapBindRateLimiter(
                options.MaxBindAttemptsPerSource, options.MaxBindAttemptsPerAccount,
                options.MaxBindAttemptsPerAccountAcrossSources, options.BindRateLimitWindow, _clock);
            _observer = observer;
            _logger = logger ?? NullLogger.Instance;
        }

        /// <summary>The limits this authenticator holds binds to, for the state model's driver.</summary>
        internal LdapBindRateLimiter RateLimiter => _rateLimiter;

        /// <summary>
        /// Authenticates one bind from <paramref name="source"/> (the connection's remote endpoint, the
        /// per-source rate-limit key). Returns a uniform success/anonymous/invalidCredentials result;
        /// the presented password is zeroed before this returns on every path.
        /// </summary>
        public async Task<LdapBindResult> AuthenticateAsync(LdapBindRequest bind, string source, CancellationToken ct)
        {
            var account = bind.Name ?? string.Empty;
            var password = bind.SimplePassword;
            LdapBindRateLimiter.Attempt? attempt = null;
            var outcome = LdapBindRateLimiter.Outcome.Failed;
            try
            {
                // Anonymous bind (zero-length DN + zero-length password): gated separately (criterion 4).
                if (bind.IsAnonymous)
                    return Anonymous(account, source);

                // Rate limit before any hash work; a trip costs nothing (criterion 3). The attempt is
                // completed in the finally below, so one that throws after the lookup counts as failed.
                if (!_rateLimiter.TryBegin(source, account, out var admitted))
                    return Fail(LdapBindOutcome.RateLimited, account, source);
                attempt = admitted;

                // Only simple binds with a non-empty, in-bound password are credentialed here. A SASL/
                // unknown choice (password null), an empty password (unauthenticated bind), or an
                // oversized password (hash-DoS) is refused BEFORE hashing — but with the SAME uniform
                // invalidCredentials result, so none is a distinguishable signal.
                if (password is null || password.Length == 0)
                    return Fail(LdapBindOutcome.InvalidCredentials, account, source);
                if (password.Length > _options.MaxPasswordLength)
                    return Fail(LdapBindOutcome.PasswordTooLong, account, source);

                // Resolve. A store fault must never reach the wire (invariant 3): log it, treat the DN
                // as unknown, and still run the decoy verify below so the timing profile is unchanged.
                // Without an answer from the store no password is checked, so the bind does not count.
                LdapCredentialRecord? record;
                outcome = LdapBindRateLimiter.Outcome.NotChecked;
                try
                {
                    record = await _store.FindAsync(account, ct);
                    outcome = LdapBindRateLimiter.Outcome.Failed;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ldap credential store fault resolving a bind DN; failing closed.");
                    record = null;
                }

                // UNCONDITIONAL adaptive-hash verify against the real hash or a decoy (invariant 2).
                // Existence + enabled are AND-ed AFTER the compare, never short-circuited before it —
                // reordering these into `record is not null && Verify(...)` would skip the hash work for
                // an unknown DN and reintroduce the timing/branch enumeration oracle this prevents.
                var matches = VerifyFailingClosed(password, record?.PasswordHash ?? _hasher.DecoyHash);
                var credentialOk = record is not null && record.Enabled && matches;
                if (!credentialOk)
                    return Fail(
                        outcome == LdapBindRateLimiter.Outcome.NotChecked ? LdapBindOutcome.StoreUnavailable : LdapBindOutcome.InvalidCredentials,
                        account, source);

                // Project the candidate principal through the shared factory. A subject-less principal
                // projects to an empty context (rejected); an unmapped issuer throws (rejected). Both
                // are failure classes 4 & 5 and return the same uniform invalidCredentials — never a
                // degraded anonymous identity.
                var userContext = await AdapterIdentityProjection.TryProjectAsync(
                    _authFactory, _services!, record!.Principal, _logger, "ldap", ct);
                if (userContext is null)
                    return Fail(LdapBindOutcome.InvalidCredentials, account, source);

                outcome = LdapBindRateLimiter.Outcome.SignedIn;
                Audit(LdapBindOutcome.Success, account, source);
                return LdapBindResult.Success(userContext);
            }
            finally
            {
                if (attempt is { } completed)
                    _rateLimiter.Complete(completed, outcome);
                // Secret hygiene: wipe the presented password on every path (success or failure).
                if (password is { Length: > 0 })
                    CryptographicOperations.ZeroMemory(password);
            }
        }

        // A stored hash the hasher cannot parse (corrupt row, unknown format) made Verify throw, and
        // the throw escaped the bind: the connection dropped with no response, an answer no other
        // DN draws, so a malformed row became an enumeration signal and a way to kill the session.
        // It is a failed verification instead, answered with the same invalidCredentials. The
        // decoy verify then pays the adaptive-hash cost the throw skipped, so the timing stays on
        // the ordinary path too (invariant 2).
        private bool VerifyFailingClosed(byte[] password, string passwordHash)
        {
            try
            {
                return _hasher.Verify(password, passwordHash);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException
                                          or CryptographicException or OverflowException or IndexOutOfRangeException)
            {
                _logger.LogWarning("ldap stored password hash could not be verified ({Kind}); failing the bind closed.",
                    ex.GetType().Name);
                try
                {
                    _hasher.Verify(password, _hasher.DecoyHash);
                }
                catch (Exception decoyEx) when (decoyEx is FormatException or ArgumentException or InvalidOperationException
                                                     or CryptographicException or OverflowException or IndexOutOfRangeException)
                {
                    // The decoy is the hasher's own; if it cannot verify, the timing match is lost
                    // but the answer is still the uniform failure.
                }
                return false;
            }
        }

        private LdapBindResult Anonymous(string account, string source)
        {
            if (!_options.AnonymousBindEnabled)
                return Fail(LdapBindOutcome.AnonymousDisabled, account, source);
            Audit(LdapBindOutcome.AnonymousSuccess, account, source);
            return LdapBindResult.Anonymous();
        }

        private LdapBindResult Fail(LdapBindOutcome outcome, string account, string source)
        {
            Audit(outcome, account, source);
            return LdapBindResult.Invalid();
        }

        private void Audit(LdapBindOutcome outcome, string account, string source)
        {
            try
            {
                _observer?.OnBind(new LdapBindAuditRecord(outcome, account, source, _clock()));
            }
            catch (Exception ex)
            {
                // The audit/lockout hook is best-effort; a faulty observer must never break the bind.
                _logger.LogWarning(ex, "ldap bind observer threw; ignoring.");
            }
        }

    }
}
