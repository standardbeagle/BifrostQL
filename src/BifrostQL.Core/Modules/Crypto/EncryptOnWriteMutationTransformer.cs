using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.QueryModel;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Modules.Crypto
{
    /// <summary>
    /// Encrypts columns marked with <c>encrypt</c> metadata on INSERT/UPDATE, replacing
    /// the plaintext with an AES-256-GCM ciphertext envelope before any SQL is built, and
    /// populating the deterministic <c>blind-index</c> sibling column for equality search.
    ///
    /// Priority 40 (security band): it runs after tenant/policy pinning and before
    /// soft-delete, so the plaintext is confined to the security band — every downstream
    /// transformer and the SQL layer see only ciphertext. The DEK is resolved per
    /// <c>key-ref</c> from the <see cref="EnvelopeKeyManager"/> in DI; if that manager is
    /// not configured the transformer FAILS CLOSED (aborts the write) rather than persist
    /// plaintext. Plaintext values are never logged.
    /// </summary>
    public sealed class EncryptOnWriteMutationTransformer : IMutationTransformer
    {
        public int Priority => 40;

        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
            => (mutationType == MutationType.Insert || mutationType == MutationType.Update)
               && table.Columns.Any(IsEncrypted);

        public async ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            // Resolve the key manager lazily from request services so encryption works
            // whether or not the manager was registered at construction time. Its absence
            // for a table that HAS encrypted columns is a fail-closed condition: writing
            // the plaintext would silently defeat the whole feature.
            var keyManager = context.Services?.GetService<EnvelopeKeyManager>();

            var result = new Dictionary<string, object?>(data, StringComparer.OrdinalIgnoreCase);
            var errors = new List<string>();
            var valueRefusals = 0;

            // An approved replay re-applies this transformer's own output (ciphertext plus its
            // original token), and an undo's restore the row as the database held it.
            var isApprovedReplay = ApprovedReplay.Of(context.MutationState) is not null;
            var isRestore = context.RestoreSoftDeleted || context.RestoreHardDeleted;
            var writesStoredValues = isApprovedReplay || isRestore;

            // Blind-index columns are derived server-side from their encrypted source;
            // a client-supplied value would desync the search token from the ciphertext
            // (equality search misses the row) or plant a forged token. The schema
            // already omits them from mutation input types; this is the fail-closed
            // backstop for programmatic writers (adapters, intents).
            if (!writesStoredValues)
            {
                var blindIndexTargets = BlindIndexColumns.TargetsOf(table);
                if (blindIndexTargets.Count > 0)
                {
                    foreach (var key in data.Keys)
                    {
                        var target = ResolveColumn(table, key);
                        if (target is not null && blindIndexTargets.Contains(target.ColumnName))
                            errors.Add(
                                $"Column '{table.TableSchema}.{table.DbName}.{target.ColumnName}' is a blind-index " +
                                "column derived from its encrypted source column; it cannot be written directly.");
                    }
                }
            }

            // Declared validation rules describe the plaintext. Server validation runs after
            // this transformer and sees only the envelope, so an encrypted column's rules run
            // here, before encryption. Stored values were validated when they were first written.
            if (!writesStoredValues)
            {
                var before = errors.Count;
                foreach (var column in table.Columns)
                    if (IsEncrypted(column))
                        Validation.ExtendedServerValidationTransformer.ValidatePlaintext(
                            table, column, mutationType, data, context, errors);
                valueRefusals = errors.Count - before;
            }

            foreach (var (key, value) in data)
            {
                var column = ResolveColumn(table, key);
                if (column is null || !IsEncrypted(column))
                    continue;

                var blindIndexColumn = column.GetMetadataValue(MetadataKeys.Crypto.BlindIndex);
                if (value is null or DBNull)
                {
                    // A null has nothing to encrypt, and its blind index is null as well.
                    // This needs no key, and holds for stored values too.
                    if (!string.IsNullOrWhiteSpace(blindIndexColumn))
                        result[blindIndexColumn] = null;
                    continue;
                }

                if (isApprovedReplay)
                    continue;

                if (keyManager is null)
                {
                    errors.Add(
                        $"Column '{table.TableSchema}.{table.DbName}.{column.ColumnName}' is marked for encryption " +
                        "but no encryption key manager is configured; the write is refused to avoid storing plaintext.");
                    continue;
                }

                var keyRef = column.GetMetadataValue(MetadataKeys.Crypto.KeyRef);
                if (string.IsNullOrWhiteSpace(keyRef))
                {
                    // ModelConfigValidator already rejects this at load; guard anyway.
                    errors.Add(
                        $"Encrypted column '{table.TableSchema}.{table.DbName}.{column.ColumnName}' has no key-ref.");
                    continue;
                }

                // Invariant culture so a decimal/DateTime value serializes to the SAME
                // plaintext (and therefore the SAME deterministic blind-index hash) on
                // every host, regardless of the server/thread culture.
                var plaintext = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                var aad = CryptoAad.Build(table.TableSchema, table.DbName, column.ColumnName);
                if (isRestore && FieldCipher.IsEnvelopeShaped(plaintext))
                {
                    // The row held ciphertext: it stays as it is, and its plaintext only gives the
                    // token. A row captured before the column was encrypted is encrypted below.
                    var storedDek = FieldCipher.PeekKeyVersion(plaintext) is { } storedVersion
                        ? await keyManager.GetDataKeyAsync(keyRef, storedVersion)
                        : await keyManager.GetDataKeyAsync(keyRef);
                    try
                    {
                        plaintext = FieldCipher.Decrypt(storedDek, plaintext, aad);
                    }
                    catch (CryptographicException)
                    {
                        errors.Add(
                            $"The stored value of encrypted column '{table.TableSchema}.{table.DbName}.{column.ColumnName}' " +
                            "does not decrypt; it cannot be restored.");
                        continue;
                    }
                }
                else
                {
                    // Encrypt under the key-ref's CURRENT DEK version and stamp that version into
                    // the envelope, so the value stays decryptable after the key-ref is rotated.
                    var version = await keyManager.GetCurrentVersionAsync(keyRef);
                    var dek = await keyManager.GetDataKeyAsync(keyRef, version);
                    result[key] = FieldCipher.Encrypt(dek, plaintext, aad, version);
                }

                // Populate the blind-index sibling column (if configured) with the keyed
                // deterministic hash of the plaintext, so equality search still works.
                if (!string.IsNullOrWhiteSpace(blindIndexColumn))
                {
                    // Single-definition derivation shared with the query-time equality
                    // rewrite (BlindIndexComputer.ComputeSearchToken) so write and read
                    // tokens can never drift.
                    var indexKey = await keyManager.GetBlindIndexKeyAsync(keyRef, aad);
                    result[blindIndexColumn] = BlindIndexComputer.ComputeSearchToken(indexKey, plaintext);
                }
            }

            return new MutationTransformResult
            {
                MutationType = mutationType,
                Data = result,
                Errors = errors.ToArray(),
                // A missing key manager is the server's fault, so only a refusal made wholly of
                // plaintext rules is the caller's value.
                RefusesValue = errors.Count > 0 && errors.Count == valueRefusals,
                AdditionalFilter = mutationType == MutationType.Update ? ReEncryptionPredicate(table, context) : null,
            };
        }

        /// <summary>
        /// The <c>UserContext</c> key under which <see cref="CryptoReEncryptionSweep"/> places its
        /// <see cref="ReEncryptionGuard"/>. Only a guard instance counts: a same-named claim
        /// deserializes to a scalar, and the guard has no public constructor.
        /// </summary>
        internal const string ReEncryptionGuardKey = "bifrost.crypto.reencrypt-guard";

        /// <summary>
        /// The envelopes a re-encryption sweep read, by column name. Engine-only (invariant 14):
        /// the constructor is internal, so only Core and its <c>InternalsVisibleTo</c> list mint one.
        /// </summary>
        internal sealed class ReEncryptionGuard
        {
            internal ReEncryptionGuard(IReadOnlyDictionary<string, string> expectedEnvelopes)
                => ExpectedEnvelopes = expectedEnvelopes;

            public IReadOnlyDictionary<string, string> ExpectedEnvelopes { get; }
        }

        // A sweep rewrites a value it decrypted from a snapshot. Guard the UPDATE on the stored
        // envelope still being that snapshot: a write that landed in between leaves the row
        // unmatched (zero rows, which the sweep reports as not rewritten) instead of being
        // overwritten with the old plaintext under the new key.
        private static TableFilter? ReEncryptionPredicate(IDbTable table, MutationTransformContext context)
        {
            if (!context.UserContext.TryGetValue(ReEncryptionGuardKey, out var value) || value is not ReEncryptionGuard guard)
                return null;
            TableFilter? combined = null;
            foreach (var (columnName, envelope) in guard.ExpectedEnvelopes)
            {
                var column = ResolveColumn(table, columnName)
                    ?? throw new Resolvers.BifrostExecutionError("The re-encryption guard names an unknown column.");
                var predicate = TableFilterFactory.Equals(table, column.ColumnName, envelope);
                combined = combined is null ? predicate : TableFilter.CombineAnd(combined, predicate);
            }
            return combined;
        }

        internal static bool IsEncrypted(ColumnDto column)
            => !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt));

        // The transformer chain rekeys its input to database column names before the
        // first transformer runs, so a mutation-data key is a column name here.
        private static ColumnDto? ResolveColumn(IDbTable table, string key)
            => table.ColumnLookup.TryGetValue(key, out var column) ? column : null;
    }
}
