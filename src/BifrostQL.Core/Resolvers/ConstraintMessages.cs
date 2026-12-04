using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>One <c>constraint-messages</c> entry: the sentence and the columns it is about.</summary>
    internal sealed record ConstraintMessage(string Constraint, string Sentence, IReadOnlyList<ColumnDto> Columns);

    /// <summary>
    /// The one reading of a table's <c>constraint-messages</c>
    /// (<see cref="MetadataKeys.Validation.ConstraintMessages"/>): constraint name → the
    /// operator's sentence and the columns to show it under. ModelConfigValidator calls
    /// <see cref="FromTable"/> and <see cref="Validate"/> at load; <see cref="DatabaseErrorMapping"/>
    /// calls <see cref="Find"/> when a classified constraint refusal names a constraint.
    ///
    /// <para>Grammar: entries separated by <c>|</c> (as <c>transitions</c>, because a sentence
    /// has commas), each <c>constraint_name[col1, col2] = Sentence.</c>. The bracket is the shared
    /// <c>name[list]</c> grammar of <c>operations</c> and <c>policy-actions</c> and is optional;
    /// its columns are database column names of the table carrying the key. The sentence is
    /// everything after the first <c>=</c>, trimmed, and cannot contain <c>|</c>; a sentence
    /// with <c>;</c> needs the whole value in backticks, like any metadata value.</para>
    /// </summary>
    internal static class ConstraintMessages
    {
        /// <summary>
        /// Parses <paramref name="table"/>'s list. Empty when the key is absent. Throws
        /// <see cref="InvalidOperationException"/> for an entry with no <c>=</c>, no name, no
        /// sentence, a malformed or empty bracket, a column the table does not have, or a
        /// constraint named twice.
        /// </summary>
        public static IReadOnlyDictionary<string, ConstraintMessage> FromTable(IDbTable table)
        {
            var raw = table.GetMetadataValue(MetadataKeys.Validation.ConstraintMessages);
            var result = new Dictionary<string, ConstraintMessage>(StringComparer.OrdinalIgnoreCase);
            if (raw is null)
                return result;

            foreach (var entry in raw.Split('|'))
            {
                if (string.IsNullOrWhiteSpace(entry))
                    throw new InvalidOperationException("an entry is empty (two '|' in a row, or a leading or trailing '|').");
                var equals = entry.IndexOf('=');
                if (equals < 0)
                    throw new InvalidOperationException($"entry '{entry.Trim()}' has no '='; expected 'constraint_name[column, ...] = Sentence.'.");
                var head = entry[..equals].Trim();
                var sentence = entry[(equals + 1)..].Trim();
                var (name, bracket) = BracketGrammar.SplitOptionalBracket(head, () =>
                    new InvalidOperationException($"entry '{head}' has a malformed column bracket; expected 'constraint_name[column, ...]'."));
                if (name.Length == 0)
                    throw new InvalidOperationException($"entry '{entry.Trim()}' names no constraint.");
                if (sentence.Length == 0)
                    throw new InvalidOperationException($"constraint '{name}' has no sentence after '='.");

                var columns = new List<ColumnDto>();
                if (bracket is not null)
                {
                    var names = bracket.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (names.Length == 0)
                        throw new InvalidOperationException($"constraint '{name}' has an empty column bracket; omit '[]' or name a column.");
                    foreach (var column in names)
                    {
                        if (!table.ColumnLookup.TryGetValue(column, out var dto))
                            throw new InvalidOperationException($"constraint '{name}' names column '{column}', which {table.TableSchema}.{table.DbName} does not have.");
                        columns.Add(dto);
                    }
                }

                if (!result.TryAdd(name, new ConstraintMessage(name, sentence, columns)))
                    throw new InvalidOperationException($"constraint '{name}' is listed twice.");
            }
            return result;
        }

        /// <summary>
        /// Every table's list parses, and no constraint name is listed on two tables: the
        /// database does not always say which table a violation belongs to, so a name must
        /// resolve to one entry. Returns one problem line per failure.
        /// </summary>
        public static IEnumerable<string> Validate(IDbModel model)
        {
            var owner = new Dictionary<string, IDbTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in model.Tables)
            {
                var raw = table.GetMetadataValue(MetadataKeys.Validation.ConstraintMessages);
                if (raw is null)
                    continue;
                IReadOnlyDictionary<string, ConstraintMessage> messages;
                string? problem = null;
                try
                {
                    messages = FromTable(table);
                }
                catch (InvalidOperationException ex)
                {
                    messages = new Dictionary<string, ConstraintMessage>();
                    problem = ex.Message;
                }
                if (problem is not null)
                {
                    yield return $"  {table.TableSchema}.{table.DbName} [{MetadataKeys.Validation.ConstraintMessages}]: {problem}";
                    continue;
                }
                foreach (var name in messages.Keys)
                {
                    if (owner.TryGetValue(name, out var first))
                        yield return $"  {table.TableSchema}.{table.DbName} [{MetadataKeys.Validation.ConstraintMessages}]: " +
                                     $"constraint '{name}' is also listed on {first.TableSchema}.{first.DbName}; list each constraint on one table.";
                    else
                        owner[name] = table;
                }
            }
        }

        /// <summary>
        /// The entry for <paramref name="constraintName"/>, from the one table that lists it, or
        /// null. A table whose list does not parse contributes nothing (model load refuses it).
        /// </summary>
        public static ConstraintMessage? Find(IDbModel model, string constraintName)
        {
            ConstraintMessage? found = null;
            foreach (var table in model.Tables)
            {
                if (table.GetMetadataValue(MetadataKeys.Validation.ConstraintMessages) is null)
                    continue;
                IReadOnlyDictionary<string, ConstraintMessage> messages;
                try
                {
                    messages = FromTable(table);
                }
                catch (InvalidOperationException)
                {
                    continue;
                }
                if (!messages.TryGetValue(constraintName, out var message))
                    continue;
                if (found is not null)
                    return null; // listed twice: ambiguous, and model load refuses it
                found = message;
            }
            return found;
        }
    }
}
