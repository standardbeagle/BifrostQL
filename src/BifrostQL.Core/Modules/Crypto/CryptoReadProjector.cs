using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Crypto
{
    /// <summary>
    /// Rewrites encrypted column values on read: decrypts for a caller holding the
    /// column's <c>unmask-role</c> (or the model's <c>:root { policy-admin-role }</c>), otherwise returns a masked
    /// value per the column's <c>mask</c> mode. The raw ciphertext is NEVER returned
    /// to the client — if decryption is impossible (no key manager, wrong/absent key,
    /// tampered value) the projector falls back to a redaction, so a misconfiguration
    /// hides the value rather than leaking ciphertext.
    ///
    /// Non-encrypted columns pass through untouched. Masking of <c>last4</c>/<c>email</c>
    /// decrypts server-side to compute the masked form; only the masked value leaves the
    /// process. Built per query from the caller's roles, so two callers of the same row
    /// see different projections.
    /// </summary>
    public sealed class CryptoReadProjector
    {
        private const string Redacted = "••••••";

        private readonly EnvelopeKeyManager? _keyManager;
        private readonly HashSet<string> _roles;
        private readonly bool _isAdmin;
        private readonly IReadOnlySet<string> _unavailableKeyRefs;

        // Columns whose decrypt failure this projector already reported. A projector lives
        // for one read, so a table full of undecryptable values logs once per column, not
        // once per row.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reportedColumns = new();

        /// <summary>
        /// Builds a projector for a caller's roles after loading every DEK version the model's
        /// encrypted columns can name, so <see cref="Project"/> decrypts per row without I/O.
        /// </summary>
        public static async ValueTask<CryptoReadProjector> CreateAsync(IDbModel model, EnvelopeKeyManager? keyManager,
            IEnumerable<string> callerRoles, CancellationToken cancellationToken = default)
        {
            var unavailable = await WarmAsync(model, keyManager, cancellationToken);
            return new CryptoReadProjector(model, keyManager, callerRoles, unmaskAll: false, unavailable);
        }

        /// <summary>
        /// A projector that decrypts every column for the engine's own reads (the change
        /// diff), whose rows never leave the process. Not reachable from a caller's roles.
        /// </summary>
        internal static async ValueTask<CryptoReadProjector> CreateUnmaskedAsync(IDbModel model,
            EnvelopeKeyManager? keyManager, CancellationToken cancellationToken = default)
        {
            var unavailable = await WarmAsync(model, keyManager, cancellationToken);
            return new CryptoReadProjector(model, keyManager, Array.Empty<string>(), unmaskAll: true, unavailable);
        }

        /// <summary>
        /// Loads the data keys of the model's encrypted columns and returns the key-refs that could
        /// not be loaded. The failure is logged there; it must not refuse a table that needs no key.
        /// </summary>
        private static async ValueTask<IReadOnlySet<string>> WarmAsync(IDbModel model, EnvelopeKeyManager? keyManager,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(model);
            var unavailable = new HashSet<string>(StringComparer.Ordinal);
            if (keyManager is null)
                return unavailable;
            var keyRefs = model.Tables
                .SelectMany(table => table.Columns)
                .Where(column => !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
                .Select(column => column.GetMetadataValue(MetadataKeys.Crypto.KeyRef))
                .Where(keyRef => !string.IsNullOrWhiteSpace(keyRef))
                .Select(keyRef => keyRef!)
                .Distinct(StringComparer.Ordinal);
            foreach (var keyRef in keyRefs)
            {
                try { await keyManager.WarmAsync(new[] { keyRef }, cancellationToken); }
                catch (BifrostExecutionError) { unavailable.Add(keyRef); }
            }
            return unavailable;
        }

        /// <summary>
        /// Refuses a read of <paramref name="table"/> when the key of one of its encrypted columns
        /// could not be loaded, whichever columns the read selects: a wrong key must not look like
        /// ordinary masking.
        /// </summary>
        internal void EnsureReadable(IDbTable table)
        {
            if (_unavailableKeyRefs.Count > 0 && table.Columns.Any(IsUnavailable))
                throw DataKeyUnavailable.Refusal();
        }

        /// <summary><see cref="EnsureReadable(IDbTable)"/> for every table a query reads.</summary>
        internal void EnsureReadable(QueryModel.GqlObjectQuery query)
        {
            EnsureReadable(query.DbTable);
            foreach (var join in query.RecurseJoins)
                EnsureReadable(join.ConnectedTable.DbTable);
        }

        private bool IsUnavailable(ColumnDto column)
            => !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt))
                && column.GetMetadataValue(MetadataKeys.Crypto.KeyRef) is { } keyRef
                && _unavailableKeyRefs.Contains(keyRef);

        private CryptoReadProjector(IDbModel model, EnvelopeKeyManager? keyManager, IEnumerable<string> callerRoles, bool unmaskAll,
            IReadOnlySet<string> unavailableKeyRefs)
        {
            _unavailableKeyRefs = unavailableKeyRefs;
            _keyManager = keyManager;
            _roles = new HashSet<string>(callerRoles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            _isAdmin = unmaskAll || Auth.PolicyEvaluator.AdminRoleOf(model) is { } adminRole && _roles.Contains(adminRole);
        }

        /// <summary>
        /// Projects <paramref name="raw"/> for the column identified by
        /// <paramref name="fieldName"/> (a GraphQL field name or DB column name) on
        /// <paramref name="table"/>. Returns <paramref name="raw"/> unchanged for
        /// non-encrypted columns. The caller passes the resolved table, never a bare name:
        /// one name can exist in two schemas, and a lookup miss here would skip decryption
        /// and masking and return the stored value as-is.
        /// </summary>
        public object? Project(IDbTable table, string fieldName, object? raw)
        {
            var column = ResolveColumn(table, fieldName);
            if (column is null)
                return raw;

            var algorithm = column.GetMetadataValue(MetadataKeys.Crypto.Encrypt);
            if (string.IsNullOrWhiteSpace(algorithm))
                return raw; // Not an encrypted column.

            if (raw is null)
                return null;

            // Every read calls EnsureReadable first; one that did not is refused here.
            if (IsUnavailable(column))
                throw DataKeyUnavailable.Refusal();

            var keyRef = column.GetMetadataValue(MetadataKeys.Crypto.KeyRef);
            var canUnmask = _isAdmin || HoldsUnmaskRole(column);

            if (canUnmask)
                return TryDecrypt(table, column, keyRef, raw.ToString()) ?? Redacted;

            // Masked callers: redact needs no plaintext; last4/email need the plaintext
            // to derive the masked form, so decrypt server-side and mask the result.
            var maskMode = column.GetMetadataValue(MetadataKeys.Crypto.Mask) ?? MetadataKeys.Crypto.MaskRedact;
            if (string.Equals(maskMode, MetadataKeys.Crypto.MaskRedact, StringComparison.OrdinalIgnoreCase))
                return Redacted;

            var plaintext = TryDecrypt(table, column, keyRef, raw.ToString());
            return plaintext is null ? Redacted : Mask(maskMode, plaintext);
        }

        private bool HoldsUnmaskRole(ColumnDto column)
        {
            var unmaskRole = column.GetMetadataValue(MetadataKeys.Crypto.UnmaskRole);
            // No unmask-role configured ⇒ only admin sees plaintext (fail-closed).
            return !string.IsNullOrWhiteSpace(unmaskRole) && _roles.Contains(unmaskRole);
        }

        private string? TryDecrypt(IDbTable table, ColumnDto column, string? keyRef, string? envelope)
        {
            if (_keyManager is null || string.IsNullOrWhiteSpace(keyRef) || string.IsNullOrEmpty(envelope))
                return null;
            try
            {
                // Version-directed: resolve the EXACT DEK version stamped in the envelope so a
                // value written under an old key still decrypts after rotation. A legacy
                // (unversioned-format) envelope has no version and uses the original DEK. We
                // never trial-decrypt across candidate keys. The DEKs were loaded when the
                // projector was created; a version minted after that (a rotation elsewhere
                // mid-request) is not in the cache and redacts.
                var version = FieldCipher.PeekKeyVersion(envelope);
                if (!_keyManager.TryGetCachedDataKey(keyRef, version, out var dek))
                {
                    ReportRedaction(table, column, $"no data key '{keyRef}' version {version?.ToString() ?? "legacy"} is loaded", null);
                    return null;
                }
                var aad = CryptoAad.Build(table.TableSchema, table.DbName, column.ColumnName);
                return FieldCipher.Decrypt(dek, envelope, aad);
            }
            catch (Exception ex)
            {
                // Never surface ciphertext or crypto errors as data. A decrypt failure
                // (wrong key, tampered value, legacy plaintext) redacts, and is logged so a
                // key misconfiguration or tampering does not look like a normal masked read.
                ReportRedaction(table, column, "the stored value did not decrypt", ex);
                return null;
            }
        }

        private void ReportRedaction(IDbTable table, ColumnDto column, string reason, Exception? exception)
        {
            var columnRef = $"{table.TableSchema}.{table.DbName}.{column.ColumnName}";
            if (_reportedColumns.TryAdd(columnRef, 0))
                Resolvers.BifrostErrorSink.Handled(nameof(CryptoReadProjector),
                    $"Redacted encrypted column {columnRef}: {reason}. Further failures on this column in this read are not logged.",
                    exception);
        }

        private static string Mask(string maskMode, string plaintext)
        {
            if (string.Equals(maskMode, MetadataKeys.Crypto.MaskLast4, StringComparison.OrdinalIgnoreCase))
            {
                // Only reveal the last 4 when at least one character stays hidden.
                // A value of 4 chars or fewer would otherwise be shown in full — a leak
                // of the whole plaintext (e.g. a 4-digit PIN) — so redact it entirely.
                return plaintext.Length <= 4 ? Redacted : "••••" + plaintext[^4..];
            }

            if (string.Equals(maskMode, MetadataKeys.Crypto.MaskEmail, StringComparison.OrdinalIgnoreCase))
            {
                var at = plaintext.IndexOf('@');
                if (at <= 0)
                    return Redacted; // Not an email shape — redact rather than reveal.
                var firstChar = plaintext[0];
                return $"{firstChar}••••{plaintext[at..]}";
            }

            return Redacted;
        }

        private static ColumnDto? ResolveColumn(IDbTable table, string fieldName)
        {
            if (table.GraphQlLookup.TryGetValue(fieldName, out var byGraphQl))
                return byGraphQl;
            if (table.ColumnLookup.TryGetValue(fieldName, out var byDb))
                return byDb;
            return null;
        }
    }
}
