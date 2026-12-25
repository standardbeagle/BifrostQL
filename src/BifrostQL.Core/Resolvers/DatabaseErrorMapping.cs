using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The one place a database error's answer is chosen after BifrostQL classified it: a host's
    /// <see cref="IDatabaseErrorMapper"/>s first, then the model's <c>db-refusal</c> prefixes, then
    /// its <c>constraint-messages</c>,
    /// then a default naming the unique key's or foreign key's columns, then its
    /// <c>db-error-passthrough</c> list. A unique refusal's code is the one its table declares in
    /// <c>db-refusal-constraint</c>, whatever words it. Called where a GraphQL field's
    /// <see cref="BifrostExecutionError"/> becomes the client's error
    /// (<see cref="BifrostDispatcher"/>), so a generated write, a <c>_batch</c>, a tree write and a
    /// server operation are answered alike.
    /// </summary>
    internal static class DatabaseErrorMapping
    {
        /// <summary>
        /// The answer for <paramref name="error"/>: the first non-null answer of the registered
        /// mappers for its <see cref="BifrostExecutionError.ConstraintViolation"/>; else the code
        /// and authored text of the <c>db-refusal</c> entry its message starts with; else, for a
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

            if (model is not null && DeclaredRefusals.FromPrefix(error, model) is { } declared)
            {
                // Logged at Debug, as a passed-through message below is.
                BifrostErrorSink.Sanitized(
                    declared.Message,
                    $"Database error answered as {declared.ErrorCode} because its message starts with a prefix declared in {MetadataKeys.Model.DbRefusal} (was {error.ErrorCode}).",
                    nameof(DatabaseErrorMapping),
                    declared.ErrorCode);
                return declared;
            }

            if (model is not null)
            {
                var worded = FromConstraintMessages(error, model)
                    ?? (userContext is null ? null
                        : FromUniqueColumns(error, model, userContext) ?? FromForeignKeyLink(error, model, userContext));
                if ((WithDeclaredCode(worded ?? error, model) ?? worded) is { } answered)
                    return answered;
            }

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

        /// <summary>
        /// <paramref name="answer"/> with the code its table declares in
        /// <c>db-refusal-constraint</c> for the unique constraint that refused the write, or null
        /// when none is declared.
        /// </summary>
        private static BifrostExecutionError? WithDeclaredCode(BifrostExecutionError answer, IDbModel model)
        {
            if (answer.ConstraintViolation is not { Kind: DatabaseConstraintKind.Unique } violation
                || answer.ErrorCode != BifrostExecutionError.ConflictCode
                || ConstraintNameOf(answer, model) is not { } constraint
                || DeclaredRefusals.CodeFor(model, violation, constraint) is not { } code)
                return null;
            return new BifrostExecutionError(answer.Message, answer)
            {
                ErrorCode = code,
                IsDeclaredRefusal = true,
                ConstraintName = constraint,
                ConstraintViolation = violation,
                Columns = answer.Columns,
            };
        }

        /// <summary>
        /// The name of the constraint that refused the write: the driver's, or for SQLite, whose
        /// unique refusal names only the columns, the one unique index of the model on exactly
        /// those columns. Null when neither says.
        /// </summary>
        private static string? ConstraintNameOf(BifrostExecutionError error, IDbModel model)
        {
            if (error.ConstraintName is { Length: > 0 } reported)
                return reported;
            if (error.ConstraintViolation is not { Kind: DatabaseConstraintKind.Unique, TableName: { } table, ColumnNames: { Count: > 0 } columns })
                return null;
            var names = model.Tables
                .Where(t => string.Equals(t.DbName, table, StringComparison.OrdinalIgnoreCase))
                .SelectMany(t => t.Indexes)
                .Where(i => i.IsUnique && i.ColumnNames.SequenceEqual(columns, StringComparer.OrdinalIgnoreCase))
                .Select(i => i.Name)
                .ToList();
            return names.Count == 1 ? names[0] : null;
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
                || ConstraintNameOf(error, model) is not { } constraint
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
        /// show it under the field ("A record with this Email already exists.") instead of the
        /// bare <see cref="BifrostExecutionError.ConflictMessage"/>. The columns come from the
        /// model's unique index of that name on the violation's table (PostgreSQL, SQL Server,
        /// MySQL), or from the column names SQLite's message gives. Null when they cannot be told
        /// apart: no name, no single matching index, or a column the model does not have; and null
        /// when the caller may not read the table or a column, so the answer never names what
        /// <c>_dbSchema</c> hides from them (invariant 4). The sentence names the columns as the editor
        /// labels them (<see cref="DisplayNames.Column"/>: "Sale Price", or a column's <c>label</c>);
        /// <c>extensions.columns</c> carries their GraphQL names. Never a value.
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
            return new BifrostExecutionError($"A record with this {Described(columns.Select(DisplayNames.Column).ToArray())} already exists.", error)
            {
                ErrorCode = error.ErrorCode,
                ConstraintName = error.ConstraintName,
                ConstraintViolation = violation,
                Columns = fields,
            };
        }

        /// <summary>
        /// The default answer for a foreign-key violation no <c>constraint-messages</c> entry
        /// words: the relationship it broke, in the labels the editor shows (tables and columns
        /// through <see cref="DisplayNames"/>), with the referencing columns' GraphQL names in
        /// <c>extensions.columns</c>. Worded for the side the driver reports
        /// (<see cref="DatabaseConstraintViolation.RowStillReferenced"/>): a delete of a row still
        /// referenced reads "This Customers record is still referenced by Orders (Customer ID).
        /// Delete or reassign those Orders first."; a write naming a missing row reads "Customer
        /// Id must match an existing Customers record."; an unknown side names both tables. Null
        /// when the driver named no constraint (SQLite), the model cannot tell which key it was, or
        /// the caller may not read either table or the referencing columns (invariant 4).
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

            var child = DisplayNames.Table(link.ChildTable);
            var parent = DisplayNames.Table(link.ParentTable);
            var columns = Described(link.ChildIds.Select(DisplayNames.Column).ToArray());
            var message = violation.RowStillReferenced switch
            {
                true => $"This {parent} record is still referenced by {child} ({columns}). Delete or reassign those {child} first.",
                false => $"{columns} must match an existing {parent} record.",
                null => $"This change breaks the link between {child} and {parent}: {columns} on {child} must match an existing {parent} record.",
            };
            return new BifrostExecutionError(message, error)
            {
                ErrorCode = error.ErrorCode,
                ConstraintName = constraint,
                ConstraintViolation = violation,
                Columns = link.ChildIds.Select(c => c.GraphQlName).ToArray(),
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
                RequireDatabaseCode(token);
                codes.Add(token);
            }

            if (codes.Count == 0)
                throw new InvalidOperationException("the list names no database error code.");
            return codes;
        }

        /// <summary>Throws <see cref="InvalidOperationException"/> unless <paramref name="token"/> is a SQLSTATE or a dialect error number.</summary>
        internal static void RequireDatabaseCode(string token)
        {
            if (token.Length > MaxCodeLength || !token.All(char.IsAsciiLetterOrDigit))
                throw new InvalidOperationException(
                    $"'{token}' is not a database error code (expected a SQLSTATE such as P0001 or an error number such as 50000).");
        }

        private const int MaxCodeLength = 10;
    }
}
