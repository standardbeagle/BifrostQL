using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The one reading of the error codes a model declares for the database's own refusals:
    /// <c>:root { db-refusal: … }</c> (<see cref="MetadataKeys.Model.DbRefusal"/>), matched by the
    /// error's code and the start of its message, and a table's <c>db-refusal-constraint</c>
    /// (<see cref="MetadataKeys.Validation.DbRefusalConstraint"/>), matched by the unique
    /// constraint's name. ModelConfigValidator calls the parsers at load and
    /// <see cref="DatabaseErrorMapping"/> answers with them.
    /// </summary>
    internal static class DeclaredRefusals
    {
        /// <summary>One <c>db-refusal</c> entry: the database error code, the message's prefix and the code to answer.</summary>
        internal sealed record PrefixRule(string DatabaseCode, string Prefix, string Code);

        private const string PrefixWord = "prefix";
        private const string Arrow = "->";

        /// <summary>
        /// Parses the model's <c>db-refusal</c>, longest prefix first. Entries are separated by
        /// <c>|</c>, each <c>&lt;SQLSTATE or error number&gt; prefix &lt;text&gt; [-&gt; code]</c>; without
        /// <c>-&gt;</c> the code is the prefix less its trailing colon. Throws
        /// <see cref="InvalidOperationException"/> for an entry of another shape, a code that is
        /// not one, and a code and prefix listed twice.
        /// </summary>
        public static IReadOnlyList<PrefixRule> ByPrefix(IDbModel model)
        {
            var raw = model.GetMetadataValue(MetadataKeys.Model.DbRefusal);
            if (raw is null)
                return Array.Empty<PrefixRule>();

            var rules = new List<PrefixRule>();
            foreach (var entry in raw.Split('|', StringSplitOptions.TrimEntries))
            {
                var words = entry.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length < 3 || !string.Equals(words[1], PrefixWord, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"entry '{entry}' is not '<database error code> prefix <text> [-> code]', such as '23514 prefix booking_refused:'.");
                DatabaseErrorMapping.RequireDatabaseCode(words[0]);
                if (BifrostExecutionError.IsDeadlockCode(words[0]))
                    throw new InvalidOperationException(
                        $"entry '{entry}' names the database's own deadlock error, which always answers {BifrostExecutionError.SaveConflictCode}.");

                var arrow = words[2].LastIndexOf(Arrow, StringComparison.Ordinal);
                var prefix = (arrow < 0 ? words[2] : words[2][..arrow]).Trim();
                if (prefix.Length == 0)
                    throw new InvalidOperationException($"entry '{entry}' has no prefix.");
                var code = DeclaredRefusalCode.Parse(
                    MetadataKeys.Model.DbRefusal, arrow < 0 ? prefix.TrimEnd(':') : words[2][(arrow + Arrow.Length)..]);

                if (rules.Any(r => r.Prefix == prefix && string.Equals(r.DatabaseCode, words[0], StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"'{words[0]} prefix {prefix}' is listed twice.");
                rules.Add(new PrefixRule(words[0], prefix, code));
            }
            return rules.OrderByDescending(r => r.Prefix.Length).ToList();
        }

        /// <summary>
        /// The answer for a database error the model declares by prefix, or null: the declared code
        /// with the text after the prefix. Only the message the SQL wrote is read
        /// (<see cref="BifrostExecutionError.FromListedDatabaseError"/>), never the driver's detail
        /// nor the constraint an author's <c>RAISE … USING CONSTRAINT</c> names.
        /// A message that is the prefix alone says nothing to a person, so it does not match.
        /// </summary>
        public static BifrostExecutionError? FromPrefix(BifrostExecutionError error, IDbModel model)
        {
            foreach (var rule in ByPrefix(model))
            {
                if (BifrostExecutionError.FromListedDatabaseError(error, new[] { rule.DatabaseCode }) is not { } listed
                    || !listed.Message.StartsWith(rule.Prefix, StringComparison.Ordinal)
                    || listed.Message[rule.Prefix.Length..].Trim() is not { Length: > 0 } text)
                    continue;
                return new BifrostExecutionError(text, error)
                {
                    ErrorCode = rule.Code,
                    IsDeclaredRefusal = true,
                };
            }
            return null;
        }

        /// <summary>
        /// Parses <paramref name="table"/>'s <c>db-refusal-constraint</c>: entries separated by
        /// <c>|</c>, each <c>constraint -&gt; code</c>. Throws <see cref="InvalidOperationException"/>
        /// for another shape, a code that is not one, and a constraint listed twice.
        /// </summary>
        public static IReadOnlyDictionary<string, string> ByConstraint(IDbTable table)
        {
            var codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (table.GetMetadataValue(MetadataKeys.Validation.DbRefusalConstraint) is not { } raw)
                return codes;

            foreach (var entry in raw.Split('|', StringSplitOptions.TrimEntries))
            {
                var parts = entry.Split(Arrow, StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || parts[0].Length == 0)
                    throw new InvalidOperationException($"entry '{entry}' is not 'constraint_name -> code'.");
                if (!codes.TryAdd(parts[0], DeclaredRefusalCode.Parse(MetadataKeys.Validation.DbRefusalConstraint, parts[1])))
                    throw new InvalidOperationException($"constraint '{parts[0]}' is listed twice.");
            }
            return codes;
        }

        /// <summary>
        /// The code declared for the unique constraint <paramref name="constraint"/> that
        /// <paramref name="violation"/> reports, or null. A constraint name can recur on another
        /// table, so it is the reported table's entry that answers. Where the driver names no table
        /// (MySQL before 8.0.19), the one table of the model with a unique index of that name; when
        /// several have one, nothing says which refused the write and no code is declared.
        /// </summary>
        public static string? CodeFor(IDbModel model, DatabaseConstraintViolation violation, string constraint)
        {
            var tables = model.Tables
                .Where(t => violation.TableName is { } name
                    ? string.Equals(t.DbName, name, StringComparison.OrdinalIgnoreCase)
                    : t.Indexes.Any(i => i.IsUnique && string.Equals(i.Name, constraint, StringComparison.OrdinalIgnoreCase)))
                .Where(t => violation.TableSchema is null || string.Equals(t.TableSchema, violation.TableSchema, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return tables.Count == 1 ? ByConstraint(tables[0]).GetValueOrDefault(constraint) : null;
        }
    }
}
