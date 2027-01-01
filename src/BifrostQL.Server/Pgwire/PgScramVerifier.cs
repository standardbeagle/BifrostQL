using System.Security.Cryptography;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// A SCRAM-SHA-256 verifier (RFC 5802 §3): the salt, iteration count, StoredKey and
    /// ServerKey derived from a password. This is ALL the credential store holds — the
    /// plaintext secret never needs to be stored, because the server-side exchange verifies
    /// the client's proof against <see cref="StoredKey"/> and proves itself to the client
    /// with <see cref="ServerKey"/>, neither of which is sufficient to impersonate the user.
    ///
    /// <para>Provision one with <see cref="Derive(string, int, int)"/>; verify a cleartext-path
    /// password against one with <see cref="VerifyPassword"/>.</para>
    /// </summary>
    /// <param name="Salt">The PBKDF2 salt the password was derived with.</param>
    /// <param name="Iterations">The PBKDF2 iteration count the password was derived with.</param>
    /// <param name="StoredKey">SHA-256 of the derived Client Key — the proof-verification key.</param>
    /// <param name="ServerKey">HMAC key for the server signature the client checks.</param>
    public sealed record PgScramVerifier(byte[] Salt, int Iterations, byte[] StoredKey, byte[] ServerKey)
    {
        /// <summary>The iteration count <see cref="Derive(string, int, int)"/> uses when none is given, and the
        /// default of <see cref="PgWireOptions.ScramIterations"/>.</summary>
        public const int DefaultIterations = 4096;

        private const int KeyLength = 32; // SHA-256 output / SaltedPassword length
        private static readonly byte[] ClientKeyLabel = System.Text.Encoding.ASCII.GetBytes("Client Key");
        private static readonly byte[] ServerKeyLabel = System.Text.Encoding.ASCII.GetBytes("Server Key");

        /// <summary>Derives a verifier from a password with a fresh random salt.</summary>
        public static PgScramVerifier Derive(string password, int iterations = DefaultIterations, int saltBytes = SaltLength)
            => Derive(password, RandomNumberGenerator.GetBytes(saltBytes), iterations);

        /// <summary>Derives a verifier from a password with an explicit salt (deterministic tests).</summary>
        public static PgScramVerifier Derive(string password, byte[] salt, int iterations)
        {
            if (iterations <= 0) throw new ArgumentOutOfRangeException(nameof(iterations));
            ArgumentNullException.ThrowIfNull(password);
            ArgumentNullException.ThrowIfNull(salt);
            var saltedPassword = Rfc2898DeriveBytes.Pbkdf2(
                System.Text.Encoding.UTF8.GetBytes(password), salt, iterations,
                HashAlgorithmName.SHA256, KeyLength);
            var clientKey = HMACSHA256.HashData(saltedPassword, ClientKeyLabel);
            return new PgScramVerifier(
                salt, iterations,
                StoredKey: SHA256.HashData(clientKey),
                ServerKey: HMACSHA256.HashData(saltedPassword, ServerKeyLabel));
        }

        /// <summary>
        /// Verifies a cleartext-path password against this verifier: re-derives the
        /// SaltedPassword with the stored salt and iteration count and compares the resulting
        /// StoredKey in constant time. Costs one PBKDF2 run either way, so a miss and a
        /// wrong password are timing-indistinguishable.
        /// </summary>
        public bool VerifyPassword(string password)
        {
            var derived = Derive(password, Salt, Iterations);
            return CryptographicOperations.FixedTimeEquals(derived.StoredKey, StoredKey);
        }

        /// <summary>The salt length <see cref="Derive(string, int, int)"/> uses when none is given, and the
        /// default of <see cref="PgWireOptions.ScramSaltLength"/>.</summary>
        internal const int SaltLength = 16;

        /// <summary>The longest declared salt: far above any real one, and within one HKDF expansion.</summary>
        internal const int MaxSaltLength = 1024;

        // The key the decoy salt is derived from. A real user's verifier has ONE salt, so its
        // server-first message advertises the same s= on every connection; the decoy salt
        // must therefore be a deterministic function of the username (RFC 5802 §5.1,
        // RFC 7677 — Postgres derives its mock salt from a per-cluster nonce the same way),
        // or two connections as the same unknown name reveal the user by salt change. A real salt
        // also outlives the process, which only a configured secret gives the decoy's.
        internal static byte[] DecoySaltKey(string? secret) => string.IsNullOrEmpty(secret)
            ? RandomNumberGenerator.GetBytes(KeyLength)
            : SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret));

        /// <summary>
        /// A structurally identical verifier for an unknown user: a salt derived
        /// deterministically from <paramref name="saltKey"/> (<see cref="DecoySaltKey"/>) and the username, the iteration count and salt length the store
        /// declares (<see cref="PgWireOptions.ScramIterations"/>,
        /// <see cref="PgWireOptions.ScramSaltLength"/>), and random keys no proof can match. The exchange then fails at the proof step with the same work
        /// and the same wire shape as a wrong password (no user-existence oracle, invariant 2).
        /// </summary>
        internal static PgScramVerifier Decoy(byte[] saltKey, string username, int iterations, int saltLength)
            => new(HKDF.Expand(HashAlgorithmName.SHA256, saltKey, saltLength, System.Text.Encoding.UTF8.GetBytes(username)),
                iterations,
                RandomNumberGenerator.GetBytes(KeyLength), RandomNumberGenerator.GetBytes(KeyLength));
    }
}
