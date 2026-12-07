using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The one place a database error's answer is chosen after BifrostQL classified it: a host's
    /// <see cref="IDatabaseErrorMapper"/>s first, then the model's <c>constraint-messages</c>,
    /// then a default naming the unique key's or foreign key's columns, then its
    /// <c>db-error-passthrough</c> list. Called where a GraphQL field's
    /// <see cref="BifrostExecutionError"/> becomes the client's error
    /// (<see cref="BifrostDispatcher"/>), so a generated write, a <c>_batch</c>, a tree write and a
    /// server operation are answered alike.
    /// </summary>
    internal static class DatabaseErrorMapping
    {
        /// <summary>
        /// The answer for <paramref name="error"/>: the first non-null answer of the registered
        /// mappers for its <see cref="BifrostExecutionError.ConstraintViolation"/>; else, for a
        /// classified constraint refusal whose constraint a table lists in
        /// <c>constraint-messages</c>, that sentence with the same code and constraint and the
        /// listed columns' GraphQL field names; else, for a unique or foreign-key refusal the
        /// model can tie to its key and whose tables and columns the caller behind
        /// <paramref name="userContext"/> may read, a sentence naming them with those columns;
        /// else, when the driver error it wraps has a code <paramref name="model"/> lists in
        /// <c>db-error-passthrough</c>, <c>VALIDATION_FAILED</c> with the database's message;
        /// else <paramref name="error"/> itself. A mapper that throws fails the field: its
        /// exception propagates.
        /// </summary>
        public static BifrostExecutionError Apply(BifrostExecutionError error, IServiceProvider? services, IDbModel? model = null,
            IDictionary<string, object?>? userContext = null)
        {
            if (error.ConstraintViolation is { } violation && services is not null)
            {
                foreach (var mapper in services.GetServices<IDatabaseErrorMapper>())
                {
                    if (mapper.Map(violation) is { } mapped)
                        return mapped;
                }
            }

            if (model is not null && FromConstraintMessages(error, model) is { } worded)
                return worded;

            if (model is not null && userContext is not null
                && (FromUniqueColumns(error, model, userContext) ?? FromForeignKeyLink(error, model, userContext)) is { } named)
                return named;

            if (model is null
                || BifrostExecutionError.FromListedDatabaseError(error, PassthroughCodes(model)) is not { } passed)
                return error;

            // A client-caused refusal the schema author chose to word: logged at Debug like the
            // sink's other refusals, so a caller who trips it at will cannot flood the log.
            var wire = BifrostErrorSink.Sanitized(
                passed.Message,
                $"Database error answered verbatim because its code is listed in {MetadataKeys.Model.DbErrorPassthrough} (was {error.ErrorCode}).",
                nameof(DatabaseErrorMapping),
                passed.ErrorCode);
            return new BifrostExecutionError(wire.Message, error)
            {
                ErrorCode = wire.ErrorCode,
                ConstraintName = passed.ConstraintName,
            };
        }

        private static readonly HashSet<string> ConstraintCodes = new(StringComparer.Ordinal)
        {
            BifrostExecutionError.ConflictCode,
            BifrostExecutionError.ForeignKeyViolationCode,
            BifrostExecutionError.CheckViolationCode,
            BifrostExecutionError.ExclusionViolationCode,
        };

        /// <summary>
        /// The operator's sentence for a unique, foreign-key, check or exclusion refusal whose
        /// constraint is listed in a table's <c>constraint-messages</c>, or null. Only a refusal
        /// BifrostQL classified itself (it carries <see cref="BifrostExecutionError.ConstraintViolation"/>)
        /// qualifies, so a hook's error that happens to carry a code is never reworded.
        /// </summary>
        private static BifrostExecutionError? FromConstraintMessages(BifrostExecutionError error, IDbModel model)
        {
            if (error.ConstraintViolation is null
                || error.ErrorCode is not { } code || !ConstraintCodes.Contains(code)
                || error.ConstraintName is not { Length: > 0 } constraint
                || ConstraintMessages.Find(model, error.ConstraintViolation, constraint) is not { } message)
                return null;

            return new BifrostExecutionError(message.Sentence, error)
            {
                ErrorCode = code,
                ConstraintName = constraint,
                ConstraintViolation = error.ConstraintViolation,
                Columns = message.Columns.Count > 0 ? message.Columns.Select(c => c.GraphQlName).ToArray() : null,
            };
        }

        /// <summary>
        /// The default answer for a unique violation no <c>constraint-messages</c> entry words: the
        /// columns it is about, named in the sentence and in <c>extensions.columns</c>, so a form can
        /// show it under the field ("A record with this email already exists.") instead of the
        /// bare <see cref="BifrostExecutionError.ConflictMessage"/>. The columns come from the
        /// model's unique index of that name on the violation's table (PostgreSQL, SQL Server,
        /// MySQL), or from the column names SQLite's message gives. Null when they cannot be told
        /// apart: no name, no single matching index, or a column the model does not have; and null
        /// when the caller may not read the table or a column, so the answer never names what
        /// <c>_dbSchema</c> hides from them (invariant 4). Names are GraphQL names; never a value.
        /// </summary>
        private static BifrostExecutionError? FromUniqueColumns(BifrostExecutionError error, IDbModel model, IDictionary<string, object?> userContext)
        {
            if (error.ConstraintViolation is not { Kind: DatabaseConstraintKind.Unique } violation
                || error.ErrorCode != BifrostExecutionError.ConflictCode
                || UniqueColumns(model, violation) is not { Columns.Count: > 0 } unique
                || !Readable(unique.Table, unique.Columns, userContext))
                return null;
            var columns = unique.Columns;

            var fields = columns.Select(c => c.GraphQlName).ToArray();
            return new BifrostExecutionError($"A record with this {Described(fields)} already exists.", error)
            {
                ErrorCode = error.ErrorCode,
                ConstraintName = error.ConstraintName,
                ConstraintViolation = violation,
                Columns = fields,
            };
        }

        /// <summary>
        /// The default answer for a foreign-key violation no <c>constraint-messages</c> entry
        /// words: the relationship it broke, by its two tables' GraphQL names and the referencing
        /// columns ("This change breaks the link between orders and customers: each orders
        /// record's customer_id must match an existing customers record."), with those columns in
        /// <c>extensions.columns</c>. One sentence serves both directions (a write naming a
        /// missing parent, a delete of a parent still referenced), because PostgreSQL reports the
        /// same table for both. Null when the driver named no constraint (SQLite), the model
        /// cannot tell which key it was, or the caller may not read either table or the
        /// referencing columns (invariant 4).
        /// </summary>
        private static BifrostExecutionError? FromForeignKeyLink(BifrostExecutionError error, IDbModel model, IDictionary<string, object?> userContext)
        {
            if (error.ConstraintViolation is not { Kind: DatabaseConstraintKind.ForeignKey } violation
                || error.ErrorCode != BifrostExecutionError.ForeignKeyViolationCode
                || error.ConstraintName is not { Length: > 0 } constraint
                || ConstraintMessages.ForeignKeyLink(model, violation, constraint) is not { } link
                || !Readable(link.ChildTable, link.ChildIds, userContext)
                || !Readable(link.ParentTable, Array.Empty<ColumnDto>(), userContext))
                return null;

            var child = link.ChildTable.GraphQlName;
            var parent = link.ParentTable.GraphQlName;
            var fields = link.ChildIds.Select(c => c.GraphQlName).ToArray();
            return new BifrostExecutionError(
                $"This change breaks the link between {child} and {parent}: each {child} record's {Described(fields)} must match an existing {parent} record.",
                error)
            {
                ErrorCode = error.ErrorCode,
                ConstraintName = constraint,
                ConstraintViolation = violation,
                Columns = fields,
            };
        }

        private static string Described(IReadOnlyList<string> fields)
            => fields.Count == 1 ? fields[0] : string.Join(", ", fields.Take(fields.Count - 1)) + " and " + fields[^1];

        /// <summary>Whether the caller may read <paramref name="table"/> and every one of <paramref name="columns"/>: the projection <c>_dbSchema</c> uses.</summary>
        private static bool Readable(IDbTable table, IEnumerable<ColumnDto> columns, IDictionary<string, object?> userContext)
            => SchemaReadVisibility.ProjectTable(table, userContext) is { } visible && visible.HasColumns(columns);

        private static (IDbTable Table, IReadOnlyList<ColumnDto> Columns)? UniqueColumns(IDbModel model, DatabaseConstraintViolation violation)
        {
            var tables = model.Tables.Where(t =>
                (violation.TableName is null || string.Equals(t.DbName, violation.TableName, StringComparison.OrdinalIgnoreCase))
                && (violation.TableSchema is null || string.Equals(t.TableSchema, violation.TableSchema, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            IReadOnlyList<string>? names = null;
            IDbTable? owner = null;
            if (violation.ColumnNames is { Count: > 0 } named && tables.Count == 1)
                (names, owner) = (named, tables[0]);
            else if (violation.ConstraintName is { Length: > 0 } constraint)
            {
                var matches = tables
                    .SelectMany(t => t.Indexes.Where(i => (i.IsUnique || i.IsPrimaryKey)
                        && string.Equals(i.Name, constraint, StringComparison.OrdinalIgnoreCase)).Select(i => (Table: t, Index: i)))
                    .ToList();
                if (matches.Count == 1)
                    (names, owner) = (matches[0].Index.ColumnNames, matches[0].Table);
            }
            if (names is null || owner is null)
                return null;

            var columns = new List<ColumnDto>(names.Count);
            foreach (var name in names)
            {
                if (!owner.ColumnLookup.TryGetValue(name, out var column))
                    return null;
                columns.Add(column);
            }
            return (owner, columns);
        }

        /// <summary>
        /// The one reading of <c>:root { db-error-passthrough: … }</c>
        /// (<see cref="MetadataKeys.Model.DbErrorPassthrough"/>): the database error codes whose own
        /// message reaches the client. Empty when the key is absent. Each comma-separated entry is
        /// a SQLSTATE or a dialect error number: letters and digits only, at most 10. Throws
        /// <see cref="InvalidOperationException"/> for any other entry or a list naming no code;
        /// ModelConfigValidator calls this at load.
        /// </summary>
        public static IReadOnlyCollection<string> PassthroughCodes(IDbModel model)
        {
            var raw = model.GetMetadataValue(MetadataKeys.Model.DbErrorPassthrough);
            if (raw is null)
                return Array.Empty<string>();

            var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Length > MaxCodeLength || !token.All(char.IsAsciiLetterOrDigit))
                    throw new InvalidOperationException(
                        $"'{token}' is not a database error code (expected a SQLSTATE such as P0001 or an error number such as 50000).");
                codes.Add(token);
            }

            if (codes.Count == 0)
                throw new InvalidOperationException("the list names no database error code.");
            return codes;
        }

        private const int MaxCodeLength = 10;
    }
}
