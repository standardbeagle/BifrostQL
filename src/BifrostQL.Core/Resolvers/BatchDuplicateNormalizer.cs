using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using static BifrostQL.Core.Resolvers.DbParameterBinder;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Resolves duplicate-key actions in a batch DETERMINISTICALLY, in Core, before any SQL is
    /// built — on both the per-row and set-based paths, so the database never sees two actions
    /// addressing one row and engine join semantics never decide the outcome. The resolution is
    /// the table's <see cref="MetadataKeys.Batch.DuplicatePolicy"/>:
    ///
    /// <list type="bullet">
    /// <item><b>last-wins</b> (default) — collapse duplicates to their sequential net effect,
    /// exactly what applying the actions one-by-one would leave behind: update+update merges per
    /// column with the later action winning; update-then-delete and delete-then-update both net
    /// to the delete (a deleted row's update matches nothing); delete+delete is one delete. The
    /// survivor takes the LAST occurrence's position, so ordering stays deterministic.</item>
    /// <item><b>reject</b> — a duplicate key is a clean <see cref="BifrostExecutionError"/> and
    /// the batch executes nothing.</item>
    /// </list>
    ///
    /// Row identity is static: the action's primary-key values (updates, upserts, and PK-keyed
    /// deletes), or the full predicate for a non-PK delete (which therefore only collapses
    /// against an IDENTICAL predicate — a predicate's runtime overlap with a PK row is
    /// undecidable here). A collision involving an UPSERT is refused under both policies: its
    /// net effect depends on row existence, so no deterministic collapse exists. Inserts carry
    /// no prior row identity and pass through (a duplicate inserted PK is the database
    /// constraint's error, identically on every path). An insert that names the full key does
    /// end that key's collapse chain under last-wins: actions on the key after it address the
    /// row the insert made, so they are kept apart and run in document order.
    /// </summary>
    internal static class BatchDuplicateNormalizer
    {
        internal const string LastWins = "last-wins";
        internal const string Reject = "reject";

        // PostgreSQL's uuid_in grammar: optional braces, 32 hex digits, an optional hyphen after any four.
        private static readonly Regex UuidSpelling = new(
            @"^(\{)?(?:[0-9a-fA-F]{4}-?){7}[0-9a-fA-F]{4}(?(1)\})\z",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static IReadOnlyList<BatchMutationPipeline.BatchAction> Normalize(
            ISqlDialect dialect, IDbTable table, IReadOnlyList<BatchMutationPipeline.BatchAction> actions)
        {
            var policy = ResolvePolicy(table);

            // (order, action) survivors; bySignature points at the survivor slot for a key.
            var survivors = new List<(int Order, BatchMutationPipeline.BatchAction Action)>(actions.Count);
            var bySignature = new Dictionary<string, int>(StringComparer.Ordinal);
            var anyCollapsed = false;

            for (var i = 0; i < actions.Count; i++)
            {
                var action = actions[i];
                if (action.Action == MutationAction.Insert)
                {
                    // An insert that names the full key (re)creates that row, so an action on the
                    // key after it addresses a different row state than one before it. Collapsing
                    // across it would reorder them: [delete k, insert k, update k] would fold the
                    // update into the delete, run after the insert, and delete the new row. End
                    // the key's chain here; later actions on it start their own.
                    // Under 'reject' the chain stays, so the later action is still refused as a duplicate.
                    if (policy == LastWins && InsertedKeySignature(dialect, table, action) is { } inserted)
                        bySignature.Remove(inserted);
                    survivors.Add((i, action));
                    continue;
                }

                var signature = Signature(dialect, table, action);
                if (signature is null || !bySignature.TryGetValue(signature, out var slot))
                {
                    if (signature is not null)
                        bySignature[signature] = survivors.Count;
                    survivors.Add((i, action));
                    continue;
                }

                var existing = survivors[slot].Action;
                if (existing.Action == MutationAction.Upsert || action.Action == MutationAction.Upsert)
                    throw new BifrostExecutionError(
                        $"Batch for '{table.TableSchema}.{table.DbName}' contains an upsert and another action for the same key; " +
                        "an upsert's net effect depends on row existence, so the duplicate cannot be collapsed deterministically. Split the batch.")
                    {
                        ActionIndex = action.Index >= 0 ? action.Index : null,
                    };

                if (policy == Reject)
                    throw new BifrostExecutionError(
                        $"Batch for '{table.TableSchema}.{table.DbName}' contains multiple actions for the same key " +
                        $"and '{MetadataKeys.Batch.DuplicatePolicy}' is '{Reject}'.")
                    {
                        ActionIndex = action.Index >= 0 ? action.Index : null,
                    };

                anyCollapsed = true;
                survivors[slot] = (i, Collapse(existing, action));
            }

            if (!anyCollapsed)
                return actions;
            return survivors.OrderBy(s => s.Order).Select(s => s.Action).ToList();
        }

        /// <summary>The sequential net effect of <paramref name="later"/> applied after <paramref name="earlier"/> on one row.</summary>
        private static BatchMutationPipeline.BatchAction Collapse(
            BatchMutationPipeline.BatchAction earlier, BatchMutationPipeline.BatchAction later)
        {
            // A delete on either side wins: an earlier delete makes the later update match
            // nothing; a later delete makes the earlier update moot.
            if (earlier.Action == MutationAction.Delete)
                return earlier;
            if (later.Action == MutationAction.Delete)
                return later;

            // update + update: per-column merge, the later action's columns overwrite.
            var merged = new Dictionary<string, object?>(earlier.Data, StringComparer.OrdinalIgnoreCase);
            foreach (var (column, value) in later.Data)
                merged[column] = value;
            // The merged update runs at the later action's position, so it reports that one.
            return new BatchMutationPipeline.BatchAction(MutationAction.Update, merged, later.Index);
        }

        /// <summary>
        /// The action's static row identity, or null when it has none (inserts; updates missing
        /// part of the key, which the executors skip downstream anyway). PK identities and
        /// non-PK delete predicates use disjoint prefixes so they can never collide.
        /// </summary>
        private static string? Signature(ISqlDialect dialect, IDbTable table, BatchMutationPipeline.BatchAction action)
        {
            if (action.Action == MutationAction.Insert)
                return null;

            var keyColumns = table.KeyColumns.Select(c => c.ColumnName).ToList();
            var pkValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in action.Data)
                if (IsPrimaryKeyColumn(table, name))
                    pkValues[ToDbColumnName(table, name)] = value;

            if (action.Action == MutationAction.Delete && !(pkValues.Count == keyColumns.Count && action.Data.Count == keyColumns.Count))
            {
                // Predicate delete: identity is the exact predicate, nothing else.
                return "pred|" + Render(dialect, table, action.Data.ToDictionary(kv => ToDbColumnName(table, kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase));
            }

            if (pkValues.Count != keyColumns.Count)
                return null;
            return "pk|" + Render(dialect, table, pkValues);
        }

        /// <summary>The PK identity an insert supplies, or null when it leaves any key column to the database.</summary>
        private static string? InsertedKeySignature(ISqlDialect dialect, IDbTable table, BatchMutationPipeline.BatchAction action)
        {
            var pkValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in action.Data)
                if (IsPrimaryKeyColumn(table, name))
                    pkValues[ToDbColumnName(table, name)] = value;
            return pkValues.Count == table.KeyColumns.Count() ? "pk|" + Render(dialect, table, pkValues) : null;
        }

        /// <summary>
        /// What one key value compares as, in both batch paths. An engine that stores the column as
        /// a uuid compares by value, so every spelling it reads as one uuid is one identity here.
        /// Text it would refuse keeps its own identity, so the refusal comes from the database as it
        /// does for any bad key. An engine that stores the column as text compares the text, so each
        /// spelling is its own row and keeps its own identity. A date, a time and bytes are rendered in
        /// full: their plain text drops what tells two keys apart (the fraction of a second, the content).
        /// </summary>
        internal static string? KeyIdentity(ISqlDialect dialect, IDbTable table, string dbColumn, object? value)
            => value is string text
                && table.ColumnLookup.TryGetValue(dbColumn, out var column)
                && dialect.ComparesAsUuid(column.DataType)
                && UuidSpelling.IsMatch(text)
                    ? Guid.ParseExact(text.Trim('{', '}').Replace("-", ""), "N").ToString("D")
                    : value switch
                    {
                        // Without the kind: it is not part of what the database stores.
                        DateTime moment => moment.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                        DateTimeOffset or TimeOnly => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
                        byte[] bytes => Convert.ToHexString(bytes),
                        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
                    };

        /// <summary>
        /// The columns and values as one text. Each part carries its length, so a value that holds a
        /// separator can't read like another set of values, and a null is not an empty text.
        /// </summary>
        private static string Render(ISqlDialect dialect, IDbTable table, IReadOnlyDictionary<string, object?> values)
        {
            var sb = new StringBuilder();
            foreach (var column in values.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                AppendPart(column.ToLowerInvariant());
                AppendPart(values[column] is null or DBNull ? null : KeyIdentity(dialect, table, column, values[column]));
            }
            return sb.ToString();

            void AppendPart(string? part)
            {
                if (part is null)
                    sb.Append("null|");
                else
                    sb.Append(part.Length).Append(':').Append(part).Append('|');
            }
        }

        /// <summary>The table's <c>batch-duplicate-policy</c>; model load calls it too, so a bad value fails load.</summary>
        internal static string ResolvePolicy(IDbTable table)
        {
            var raw = table.GetMetadataValue(MetadataKeys.Batch.DuplicatePolicy);
            if (string.IsNullOrWhiteSpace(raw))
                return LastWins;
            var policy = StringNormalizer.Normalize(raw);
            if (policy is LastWins or Reject)
                return policy;
            throw new InvalidOperationException(
                $"Metadata '{MetadataKeys.Batch.DuplicatePolicy}' must be '{LastWins}' or '{Reject}', but was '{raw}'.");
        }
    }
}
