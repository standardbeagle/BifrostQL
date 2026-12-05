using BifrostQL.Core.Model;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The one place a database error's answer is chosen after BifrostQL classified it: a host's
    /// <see cref="IDatabaseErrorMapper"/>s first, then the model's <c>constraint-messages</c>,
    /// then its <c>db-error-passthrough</c> list. Called where a GraphQL field's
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
        /// listed columns' GraphQL field names; else, when the
        /// driver error it wraps has a code <paramref name="model"/> lists in
        /// <c>db-error-passthrough</c>, <c>VALIDATION_FAILED</c> with the database's message;
        /// else <paramref name="error"/> itself. A mapper that throws fails the field: its
        /// exception propagates.
        /// </summary>
        public static BifrostExecutionError Apply(BifrostExecutionError error, IServiceProvider? services, IDbModel? model = null)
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
