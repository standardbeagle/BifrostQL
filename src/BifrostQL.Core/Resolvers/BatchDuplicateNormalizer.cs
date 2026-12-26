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

        private const string KeyPrefix = "pk|";
        private const string PredicatePrefix = "pred|";

        private static readonly Regex LeadingZeros = new("(?<![0-9])0+(?=[0-9])", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static IReadOnlyList<BatchMutationPipeline.BatchAction> Normalize(
            ISqlDialect dialect, IDbTable table, IReadOnlyList<BatchMutationPipeline.BatchAction> actions)
        {
            var policy = ResolvePolicy(table);

            // (order, action) survivors; chains points at the survivor slot for a key. Under last-wins
            // it is looked up by the rough identity, so an action whose key may be the same row, but is
            // not certainly so, ends the chain instead of being overtaken by a later collapse. 'reject'
            // moves nothing, so there only certain duplicates count.
            var survivors = new List<(int Order, BatchMutationPipeline.BatchAction Action)>(actions.Count);
            var chains = new Dictionary<string, (string? Exact, int Slot)>(StringComparer.Ordinal);
            var anyCollapsed = false;
            var opaque = policy == LastWins ? OpaqueColumns(dialect, table, actions) : new HashSet<string>();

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
                    if (policy == LastWins && InsertedKeySignature(dialect, table, opaque, action) is { } inserted)
                        chains.Remove(inserted.Rough);
                    if (policy == LastWins)
                        EndChains(PredicatePrefix);
                    survivors.Add((i, action));
                    continue;
                }

                var signature = Signature(dialect, table, opaque, action);
                var chainKey = policy == LastWins ? signature?.Rough : signature?.Exact;
                if (policy == LastWins && signature is not null)
                {
                    // A delete by a condition may take any row, as an earlier update left it, and an update may
                    // move its row in or out of the condition: neither may be passed over by a collapse.
                    if (chainKey!.StartsWith(PredicatePrefix, StringComparison.Ordinal))
                        EndChains(KeyPrefix);
                    else if (action.Action != MutationAction.Delete)
                        EndChains(PredicatePrefix);
                }
                if (chainKey is null || !chains.TryGetValue(chainKey, out var chain)
                    || chain.Exact is null || chain.Exact != signature!.Value.Exact)
                {
                    if (chainKey is not null)
                        chains[chainKey] = (signature!.Value.Exact, survivors.Count);
                    survivors.Add((i, action));
                    continue;
                }

                var slot = chain.Slot;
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

            void EndChains(string prefix)
            {
                foreach (var key in chains.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                    chains.Remove(key);
            }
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
        private static RowIdentity? Signature(ISqlDialect dialect, IDbTable table, IReadOnlySet<string> opaque, BatchMutationPipeline.BatchAction action)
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
                return Identify(PredicatePrefix, dialect, table, opaque, action.Data.ToDictionary(kv => ToDbColumnName(table, kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase));
            }

            if (pkValues.Count != keyColumns.Count)
                return null;
            return Identify(KeyPrefix, dialect, table, opaque, pkValues);
        }

        /// <summary>The PK identity an insert supplies, or null when it leaves any key column to the database.</summary>
        private static RowIdentity? InsertedKeySignature(ISqlDialect dialect, IDbTable table, IReadOnlySet<string> opaque, BatchMutationPipeline.BatchAction action)
        {
            var pkValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in action.Data)
                if (IsPrimaryKeyColumn(table, name))
                    pkValues[ToDbColumnName(table, name)] = value;
            return pkValues.Count == table.KeyColumns.Count() ? Identify(KeyPrefix, dialect, table, opaque, pkValues) : null;
        }

        /// <summary>
        /// What one key value compares as, in both batch paths. An engine that stores the column as
        /// a uuid compares by value, so every spelling it reads as one uuid is one identity here.
        /// Text it would refuse keeps its own identity, so the refusal comes from the database as it
        /// does for any bad key. An engine that stores the column as text compares the text, so each
        /// spelling is its own row and keeps its own identity.
        /// Not for collapsing: a date-time loses its fraction here and an array its content, so two
        /// keys may read alike. The callers take that for a possible duplicate and go row by row.
        /// </summary>
        internal static string? KeyIdentity(ISqlDialect dialect, IDbTable table, string dbColumn, object? value)
            => value is string text
                && table.ColumnLookup.TryGetValue(dbColumn, out var column)
                && dialect.ComparesAsUuid(column.DataType)
                && UuidSpelling.IsMatch(text)
                    ? Guid.ParseExact(text.Trim('{', '}').Replace("-", ""), "N").ToString("D")
                    : Convert.ToString(value, CultureInfo.InvariantCulture);

        /// <summary>
        /// What an action's key or predicate says about its row. Equal <c>Exact</c> texts are certainly
        /// the same row; null means that can't be told. Different <c>Rough</c> texts are different
        /// rows as far as the values show; equal ones may be the same row.
        /// </summary>
        private readonly record struct RowIdentity(string Rough, string? Exact);

        /// <summary>
        /// Each part carries its length, so a value that holds a separator can't read like another set
        /// of values, and a null is not an empty text.
        /// </summary>
        private static RowIdentity Identify(string prefix, ISqlDialect dialect, IDbTable table, IReadOnlySet<string> opaque, IReadOnlyDictionary<string, object?> values)
        {
            var rough = new StringBuilder(prefix);
            var exact = new StringBuilder(prefix);
            var isExact = true;
            foreach (var column in values.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                var name = column.ToLowerInvariant();
                AppendPart(rough, name);
                AppendPart(exact, name);

                var value = values[column];
                if (value is null or DBNull)
                {
                    rough.Append("null|");
                    exact.Append("null|");
                    continue;
                }

                var text = ExactText(dialect, table, column, value);
                isExact &= text is not null;
                AppendPart(exact, text ?? "");
                if (opaque.Contains(column) || RoughText(dialect, table, column, value) is not { } roughText)
                    rough.Append("any|");
                else
                    AppendPart(rough, roughText);
            }
            return new RowIdentity(rough.ToString(), isExact ? exact.ToString() : null);

            static void AppendPart(StringBuilder sb, string part)
                => sb.Append(part.Length).Append(':').Append(part).Append('|');
        }

        /// <summary>
        /// The key and delete-condition columns in which some action holds a value <see cref="RoughText"/> can't place, so that no two
        /// values of the column can be told apart here.
        /// </summary>
        private static HashSet<string> OpaqueColumns(ISqlDialect dialect, IDbTable table, IReadOnlyList<BatchMutationPipeline.BatchAction> actions)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var action in actions)
                foreach (var (name, value) in action.Data)
                {
                    if (action.Action != MutationAction.Delete && !IsPrimaryKeyColumn(table, name))
                        continue;
                    var column = ToDbColumnName(table, name);
                    if (value is not (null or DBNull) && RoughText(dialect, table, column, value) is null)
                        columns.Add(column);
                }
            return columns;
        }

        /// <summary>
        /// A text that is the same for any two values the column may take for one, or null when this value may
        /// equal one that reads differently. Text loses its case, spaces, punctuation and leading zeros, which a
        /// collation may ignore; outside printable ASCII it may equal almost any other text ("é" and "e", "ß" and
        /// "ss", an emoji and nothing). The column may round a date-time or a fraction, the kind or offset may
        /// shift a date-time, and SQL Server ignores the zero bytes at the end of a binary value.
        /// </summary>
        private static string? RoughText(ISqlDialect dialect, IDbTable table, string dbColumn, object value)
        {
            if (value is not (string or Guid or bool or sbyte or byte or short or ushort or int or uint or long or ulong or decimal)
                || !table.ColumnLookup.TryGetValue(dbColumn, out var column))
                return null;

            var text = KeyIdentity(dialect, table, dbColumn, value)!;
            if (dialect.ComparesAsUuid(column.DataType))
                return UuidSpelling.IsMatch(text) ? text : null;
            // PostgreSQL names an extension type by its quoted catalog name: "public"."citext".
            if (!DeclaredTypeFacts.IsCharacterType(column.DataType) && !column.DataType.EndsWith(".\"citext\"", StringComparison.OrdinalIgnoreCase))
                return value is bool flag ? (flag ? "1" : "0")
                    : decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
                        ? number == decimal.Truncate(number) ? number.ToString("0", CultureInfo.InvariantCulture) : null
                        : value is Guid ? text : null;
            if (text.Any(c => c is < ' ' or > '~'))
                return null;
            return string.Concat(LeadingZeros.Replace(text, "").Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
        }

        /// <summary>The value as a text no other value has, or null for a type whose text may leave something out (an array).</summary>
        private static string? ExactText(ISqlDialect dialect, IDbTable table, string dbColumn, object value) => value switch
        {
            DateTime or DateTimeOffset or TimeOnly => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
            byte[] bytes => Convert.ToHexString(bytes),
            IConvertible or IFormattable => KeyIdentity(dialect, table, dbColumn, value),
            _ => null,
        };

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
