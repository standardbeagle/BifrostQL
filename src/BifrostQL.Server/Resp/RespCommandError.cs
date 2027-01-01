using BifrostQL.Core.Auth;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// The single funnel mapping a data-command exception to the client-safe RESP error
    /// the wire may carry. Every command class — read, scan, write — maps through here so
    /// the same condition cannot read differently depending on which command hit it.
    ///
    /// <para>Bifrost-internal exception text is untrusted on a client-facing wire (it can
    /// carry schema/driver detail), so nothing is forwarded verbatim: the real exception is
    /// logged server-side and only a fixed, identifier-free string crosses the wire. See
    /// <c>.claude/rules/protocol-adapter-security.md</c> invariant 3.</para>
    ///
    /// <para>An authorization denial is mapped by CONDITION rather than lumped into the
    /// internal-fault bucket. The policy transformers tag their throw with
    /// <see cref="BifrostExecutionError.AccessDeniedCode"/>; reporting that as
    /// <c>-ERR internal error</c> tells the client the server faulted and the command is
    /// worth retrying, when in fact it can never succeed. <c>-NOPERM</c> is the prefix
    /// Redis clients already treat as a terminal permission failure. The category crosses
    /// the wire; the denied table or column never does. See invariant 10.</para>
    ///
    /// <para>A read a schema reload overtook (<see cref="QueryIntentExecutor.StaleModelCode"/>)
    /// is answered <c>-TRYAGAIN</c>, the prefix Redis clients already retry, with the fixed
    /// reload text. Reported as <c>-ERR internal error</c> it told the client the server faulted,
    /// when sending the command again succeeds.</para>
    ///
    /// <para>An operation-id refusal is likewise the client's to fix, not a fault to retry. Its
    /// code (<c>OPERATION_ID_REQUIRED</c>, …) is the error prefix, the word Redis clients read as
    /// the error kind, followed by the fixed description from <see cref="OperationIdWireRefusal"/>.</para>
    /// </summary>
    internal static class RespCommandError
    {
        public static string Map(Exception ex)
        {
            if (ex is RespRowCeilingExceededException ceiling)
                return ceiling.WireMessage;
            if (ex is BifrostExecutionError { ErrorCode: BifrostExecutionError.AccessDeniedCode or ReadOnlyCaller.Code })
                return RespProtocol.AccessDeniedError;
            if (ex is BifrostExecutionError { ErrorCode: QueryIntentExecutor.StaleModelCode })
                return RespProtocol.SchemaReloadedError;
            if (OperationIdWireRefusal.Of(ex) is var (code, description))
                return code + " " + description;
            // A value the database could not read as its column's type: the caller's to fix, not
            // an internal fault. Fixed text: the authored message can echo the value (invariant 3).
            if (ex is BifrostExecutionError
                {
                    ErrorCode: BifrostExecutionError.InvalidValueCode or BifrostQL.Core.Storage.FileStorageErrors.FileReferenceNotAllowedCode
                })
                return RespProtocol.InvalidValueError;
            // Also the caller's value, though its code does not say so: a model rule refused it
            // (validation gives that no code), or the database found a required column with none
            // or text too long for its column (DATABASE_ERROR).
            if (ex is BifrostExecutionError { IsValueRefusal: true }
                || (ex is BifrostExecutionError { ErrorCode: BifrostExecutionError.DatabaseErrorCode }
                    && BifrostExecutionError.IsUnstorableValue(ex)))
                return RespProtocol.InvalidValueError;
            // The database refused the write for what is, or is not, already stored: the caller's to
            // resolve. Which table, column or constraint never crosses the wire.
            if (ex is BifrostExecutionError
                {
                    ErrorCode: BifrostExecutionError.ConflictCode or BifrostExecutionError.ForeignKeyViolationCode
                    or BifrostExecutionError.CheckViolationCode or BifrostExecutionError.ExclusionViolationCode
                    or BifrostExecutionError.ValidationFailedCode
                })
                return RespProtocol.ConstraintError;
            if (ex is BifrostExecutionError { ErrorCode: BifrostExecutionError.SaveConflictCode })
                return RespProtocol.SaveConflictError;
            if (ex is BifrostExecutionError { ErrorCode: BifrostExecutionError.StatementTimeoutCode })
                return RespProtocol.StatementTimeoutError;
            if (ex is BifrostExecutionError { ErrorCode: BifrostExecutionError.PermissionDeniedCode })
                return RespProtocol.AccessDeniedError;
            return RespProtocol.InternalError;
        }
    }

    /// <summary>
    /// A multi-key read asked for more rows in one query than the model's <c>max-query-rows</c>
    /// ceiling allows. Adapter-owned: the wire text is built only from the two counts, never from
    /// a table or column name (invariant 3), and the refusal is explicit rather than a shorter
    /// answer (new-front-door checklist: report limits, never truncate silently).
    /// </summary>
    internal sealed class RespRowCeilingExceededException : Exception
    {
        public RespRowCeilingExceededException(int requestedKeys, int ceiling)
            : base($"{requestedKeys} distinct keys requested against one table; the row ceiling allows {ceiling}")
        {
            WireMessage = $"{RespProtocol.ErrPrefix}too many keys for one table: {requestedKeys} requested, " +
                          $"at most {ceiling} per command";
        }

        public string WireMessage { get; }
    }
}
