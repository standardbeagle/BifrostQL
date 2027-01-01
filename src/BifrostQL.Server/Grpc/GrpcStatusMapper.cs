using BifrostQL.Core.Auth;
using BifrostQL.Core.Resolvers;
using Grpc.Core;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// The SINGLE error-mapping funnel every gRPC op class routes through — Get, List, Stream, and
    /// reflection. Mapping a Bifrost/pipeline exception onto a gRPC <see cref="Status"/> in exactly
    /// one place is what prevents the differential-oracle bug class (the OData-epic single-funnel
    /// lesson / the S3 cross-cutting error-mapping lesson): the SAME underlying condition maps to
    /// the SAME gRPC status on every RPC, so a read-denied caller cannot tell one op class from
    /// another by its status.
    ///
    /// <para><b>Sanitization (invariant 3).</b> Only the adapter's own curated
    /// <see cref="GrpcRequestException"/> surfaces its message verbatim. An authorization denial, a
    /// conflict, a broken constraint or stored rule, a read-only column, an unusable value or key, an
    /// update with no SET column and an operation-id refusal map by their
    /// <see cref="BifrostExecutionError.ErrorCode"/> to a named status with fixed text. Any other <see cref="BifrostExecutionError"/> or exception maps to a generic INTERNAL status
    /// with a fixed message; the real detail is logged server-side only, never forwarded onto the
    /// wire (it can wrap raw driver/schema text). Cancellation/deadline maps to CANCELLED /
    /// DEADLINE_EXCEEDED. Because this funnel catches the full exception family, a malformed request
    /// cannot escape unhandled to the host (invariant 1).</para>
    /// </summary>
    internal static class GrpcStatusMapper
    {
        private const string GenericMessage = "The gRPC request could not be completed.";

        /// <summary>Message used for BOTH a genuinely-missing row and an authorization-denied row on a
        /// Get, so the two are byte-identical on the wire (criterion 3 anti-oracle).</summary>
        internal const string RowNotFoundMessage = "No row matches the supplied key.";

        /// <summary>
        /// The detail Grpc.AspNetCore answers, with <see cref="StatusCode.Unimplemented"/>, for a
        /// method that is not registered. A read of a table the caller may not read answers with
        /// exactly this, so it cannot be told from a table that does not exist.
        /// </summary>
        internal const string UnimplementedMethodMessage = "Method is unimplemented.";

        /// <summary>Text for a <see cref="BifrostExecutionError.ConflictCode"/> write (ABORTED).</summary>
        internal const string ConflictMessage = "The write conflicts with the current state of the row; reload and retry.";

        /// <summary>Text for a <see cref="BifrostExecutionError.InvalidValueCode"/> fault (INVALID_ARGUMENT).</summary>
        internal const string InvalidValueMessage = "A value in the request is not valid.";

        /// <summary>
        /// Text for a write that a rule over the stored data refuses (FAILED_PRECONDITION): a foreign
        /// key, a check or exclusion constraint, a state transition, a refusal the model declares.
        /// </summary>
        internal const string StoredRuleMessage = "The write breaks a rule the stored data must meet.";

        /// <summary>Text for a <see cref="BifrostExecutionError.ColumnReadOnlyCode"/> write (INVALID_ARGUMENT).</summary>
        internal const string ColumnReadOnlyMessage = "The request sets a column that is read-only.";

        /// <summary>Text for a <see cref="MutationArgumentBinder.PartialPrimaryKeyCode"/> write (INVALID_ARGUMENT).</summary>
        internal const string PartialPrimaryKeyMessage = "The request does not carry the whole primary key.";

        /// <summary>
        /// Maps <paramref name="ex"/> to the gRPC status to fault the call with. A caller
        /// cancellation/deadline is distinguished from an internal failure; everything that is not
        /// a curated adapter fault is sanitized to INTERNAL with detail logged.
        ///
        /// <para>When <paramref name="denialIsNotFound"/> is set (a row-addressed Get), an
        /// authorization denial is mapped to NOT_FOUND with the same message a missing row uses, so a
        /// caller cannot distinguish "row exists but is denied to me" from "row does not exist" — no
        /// NOT_FOUND-vs-PERMISSION_DENIED existence oracle (criterion 3).</para>
        /// </summary>
        public static Status Map(Exception ex, ServerCallContext context, ILogger logger, bool denialIsNotFound = false)
            => Map(ex, context.Method, () => context.Deadline, context.CancellationToken, logger, denialIsNotFound);

        /// <summary>
        /// The same mapping for a fault raised before the call has a <see cref="ServerCallContext"/>:
        /// the check <see cref="GrpcListenerIsolation"/> runs before the request message is read.
        /// </summary>
        public static Status Map(Exception ex, string method, CancellationToken cancellationToken, ILogger logger)
            => Map(ex, method, () => DateTime.MaxValue, cancellationToken, logger, denialIsNotFound: false);

        private static Status Map(
            Exception ex, string method, Func<DateTime> deadline, CancellationToken cancellationToken,
            ILogger logger, bool denialIsNotFound)
        {
            switch (ex)
            {
                case RpcException rpc:
                    // An op class already chose a precise, non-leaking status (e.g. NotFound for a
                    // missing/out-of-scope key). Preserve it — it went through this same contract.
                    return rpc.Status;

                case GrpcRequestException req:
                    // Adapter-owned, curated for the caller — safe to surface verbatim.
                    return new Status(req.StatusCode, req.Message);

                case OperationCanceledException:
                    // A client cancel or an elapsed deadline — never an internal fault to log noisily.
                    return cancellationToken.IsCancellationRequested
                        && deadline() <= DateTime.UtcNow
                            ? new Status(StatusCode.DeadlineExceeded, "The deadline was exceeded.")
                            : new Status(StatusCode.Cancelled, "The call was cancelled.");

                case BifrostExecutionError refused when refused.ErrorCode == BifrostExecutionError.AccessDeniedCode
                                                       && WriteOnlyRefusalText(refused.Message) is { } refusalText:
                    // A self-deny or write-scope refusal is judged only on a row inside the scope the
                    // write already runs under (a row the chain hides is the zero-row no-op), it has no read-side
                    // counterpart to stay in parity with (invariant 10), and GraphQL already returns the
                    // same text, so naming it on this door leaks nothing more. It
                    // answers PERMISSION_DENIED with Core's own fixed, identifier-free text, the refusal
                    // GraphQL, pgwire (42501) and RESP (-NOPERM) give for the same condition.
                    return new Status(StatusCode.PermissionDenied, refusalText);

                case BifrostExecutionError denied when denied.ErrorCode == BifrostExecutionError.AccessDeniedCode:
                    // A fail-closed authorization denial (missing tenant context, row/column policy).
                    // Deny equals absent (invariant 9): on a Get it is INDISTINGUISHABLE from a
                    // missing row; on every other RPC it is the status the host gives a method that
                    // is not registered, which is also what a table the caller may not read answers
                    // (GrpcListenerIsolation). PERMISSION_DENIED here told a caller the table exists and is
                    // merely closed to them. The text is fixed: the exception's names the table/tenant
                    // key and must not reach the wire (invariant 3).
                    return denialIsNotFound
                        ? new Status(StatusCode.NotFound, RowNotFoundMessage)
                        : new Status(StatusCode.Unimplemented, UnimplementedMethodMessage);

                case BifrostExecutionError stale when stale.ErrorCode == QueryIntentExecutor.StaleModelCode:
                    // A schema reload overtook the read: nothing ran, and the same call runs on the
                    // new model. UNAVAILABLE is gRPC's "transient, retry the call" status, the one
                    // client retry policies retry by default; ABORTED is a concurrency conflict the
                    // caller resolves by re-reading (CONFLICT, below). Untagged, it fell to
                    // INTERNAL. The text is the core's fixed, identifier-free one (invariant 3).
                    return new Status(StatusCode.Unavailable, QueryIntentExecutor.StaleModelMessage);

                case BifrostExecutionError conflict when conflict.ErrorCode == BifrostExecutionError.ConflictCode:
                    // A write that collides with a stored row (unique key) or an operation already in
                    // flight: the caller should re-read and retry, which is ABORTED's contract.
                    // Fixed text, since the exception's may name the table or constraint (invariant 3).
                    return new Status(StatusCode.Aborted, ConflictMessage);

                case BifrostExecutionError lost when lost.ErrorCode == BifrostExecutionError.SaveConflictCode:
                    // The database chose the write as a deadlock victim and rolled it back whole:
                    // re-read and retry, ABORTED's contract. The core's fixed text names no relation.
                    return new Status(StatusCode.Aborted, BifrostExecutionError.SaveConflictMessage);

                case BifrostExecutionError readOnly when readOnly.ErrorCode == ReadOnlyCaller.Code:
                    // The caller may only read, whatever the table: terminal, so PERMISSION_DENIED.
                    // The text is the core's constant and names no table (invariant 3).
                    return new Status(StatusCode.PermissionDenied, ReadOnlyCaller.Message);

                case BifrostExecutionError denied when denied.ErrorCode == BifrostExecutionError.PermissionDeniedCode:
                    // The database login lacks the privilege (a read-only login writing). Terminal,
                    // so PERMISSION_DENIED, never INTERNAL (which a client retries). Fixed text: the
                    // database's names the object (invariant 3).
                    return new Status(StatusCode.PermissionDenied, BifrostExecutionError.PermissionDeniedMessage);

                case BifrostExecutionError timeout when timeout.ErrorCode == BifrostExecutionError.StatementTimeoutCode:
                    // The database ended the statement at its own time limit and its transaction
                    // rolled back: the caller may retry, which is DEADLINE_EXCEEDED's contract.
                    // Fixed text, never the driver's (invariant 3).
                    return new Status(StatusCode.DeadlineExceeded, BifrostExecutionError.StatementTimeoutMessage);

                case BifrostExecutionError noSet when noSet.ErrorCode == MutationArgumentBinder.NoUpdateColumnsCode:
                    // An update that sets no non-key column is the caller's request to fix, not a
                    // server fault. The binder's constant text names no table or column.
                    return new Status(StatusCode.InvalidArgument, MutationArgumentBinder.NoUpdateColumnsMessage);

                case BifrostExecutionError refused when OperationIdWireRefusal.TextOf(refused) is { } refusalText:
                    // An operation-id refusal is the client's to fix, never a fault to retry: a
                    // reused id conflicts with a stored record (ALREADY_EXISTS); a missing,
                    // unsupported or anonymous id is a request the server cannot accept as sent
                    // (FAILED_PRECONDITION). The text is the per-code constant (invariant 3).
                    return new Status(
                        OperationIdWireRefusal.IsReused(refused) ? StatusCode.AlreadyExists : StatusCode.FailedPrecondition,
                        refusalText);

                case BifrostExecutionError invalid when invalid.ErrorCode is BifrostExecutionError.InvalidValueCode
                    or BifrostQL.Core.Storage.FileStorageErrors.FileReferenceNotAllowedCode:
                    // A value the caller sent cannot be used: one the database could not read as
                    // its column's type, or a blank or over-long idempotency-key. The caller's to
                    // fix, so INVALID_ARGUMENT, never INTERNAL (which a client retries). Fixed text:
                    // an authored INVALID_VALUE message can echo the value (invariant 3).
                    return new Status(StatusCode.InvalidArgument, InvalidValueMessage);

                case BifrostExecutionError unusable when unusable.IsValueRefusal
                    || (unusable.ErrorCode == BifrostExecutionError.DatabaseErrorCode && BifrostExecutionError.IsUnstorableValue(unusable)):
                    // Also the caller's value, though its code does not say so: a model rule refused
                    // it (validation gives that no code), or the database found a required column
                    // with none or text too long for its column (DATABASE_ERROR). Fixed text: the
                    // exception's names the column (invariant 3).
                    logger.LogDebug(ex, "gRPC {Method} refused a value: {Code}.", method, unusable.ErrorCode);
                    return new Status(StatusCode.InvalidArgument, InvalidValueMessage);

                case BifrostExecutionError broken when broken.IsDeclaredRefusal || broken.ErrorCode is
                    BifrostExecutionError.ForeignKeyViolationCode or BifrostExecutionError.CheckViolationCode
                    or BifrostExecutionError.ExclusionViolationCode or BifrostExecutionError.ValidationFailedCode:
                    // The request is well formed and the stored data refuses it. Sending it again
                    // changes nothing until the data does, which is FAILED_PRECONDITION's contract,
                    // not ABORTED's. Fixed text: the exception's can name the table, the constraint or
                    // the value, and a declared refusal's sentence and code are the model's (invariant 3).
                    logger.LogDebug(ex, "gRPC {Method} refused: {Code}.", method, broken.ErrorCode);
                    return new Status(StatusCode.FailedPrecondition, StoredRuleMessage);

                case BifrostExecutionError readOnly when readOnly.ErrorCode == BifrostExecutionError.ColumnReadOnlyCode:
                    logger.LogDebug(ex, "gRPC {Method} refused: {Code}.", method, readOnly.ErrorCode);
                    return new Status(StatusCode.InvalidArgument, ColumnReadOnlyMessage);

                case BifrostExecutionError keyless when keyless.ErrorCode == MutationArgumentBinder.PartialPrimaryKeyCode:
                    logger.LogDebug(ex, "gRPC {Method} refused: {Code}.", method, keyless.ErrorCode);
                    return new Status(StatusCode.InvalidArgument, PartialPrimaryKeyMessage);

                default:
                    // BifrostExecutionError and everything else: treat as untrusted on the wire.
                    // Log the full detail server-side; return a generic sanitized status.
                    logger.LogError(ex, "Unhandled error in gRPC {Method}.", method);
                    return new Status(StatusCode.Internal, GenericMessage);
            }
        }

        /// <summary>
        /// The wire text for an access denial that only a write can raise on a row the caller can see:
        /// <c>policy-self-deny</c> and <c>policy-write-scope</c>. Matched against Core's constants, so
        /// only their exact text is ever forwarded; every other denial stays deny-equals-absent.
        /// </summary>
        private static string? WriteOnlyRefusalText(string message) => message switch
        {
            Core.Auth.SelfDeny.DeniedMessage => Core.Auth.SelfDeny.DeniedMessage,
            Core.Auth.WriteScope.DeniedMessage => Core.Auth.WriteScope.DeniedMessage,
            _ => null,
        };

        /// <summary>
        /// Maps <paramref name="ex"/> and wraps it as the <see cref="RpcException"/> to throw,
        /// attaching a google.rpc.BadRequest status-details trailer when (and only when) the fault is
        /// an adapter-owned validation exception carrying request-field violations.
        /// </summary>
        private static RpcException ToRpcException(
            Exception ex, ServerCallContext context, ILogger logger, bool denialIsNotFound)
        {
            var status = Map(ex, context, logger, denialIsNotFound);
            if (ex is GrpcRequestException req)
            {
                var trailers = GrpcRichError.TrailersFor(req, status.StatusCode, status.Detail);
                if (trailers is not null)
                    return new RpcException(status, trailers);
            }
            return new RpcException(status);
        }

        /// <summary>
        /// Runs <paramref name="handler"/> and, on any exception, throws the single-funnel-mapped
        /// <see cref="RpcException"/>. Every op-class handler wraps its body in this so no op class
        /// can diverge from the shared mapping or leak an unhandled exception to Kestrel. A
        /// row-addressed Get passes <paramref name="denialIsNotFound"/> so an authorization denial is
        /// hidden as NOT_FOUND (criterion 3).
        /// </summary>
        public static async Task<T> GuardAsync<T>(
            ServerCallContext context, ILogger logger, Func<Task<T>> handler, bool denialIsNotFound = false)
        {
            try
            {
                return await handler();
            }
            catch (Exception ex)
            {
                throw ToRpcException(ex, context, logger, denialIsNotFound);
            }
        }

        /// <summary>Void-returning counterpart for streaming handlers.</summary>
        public static async Task GuardAsync(
            ServerCallContext context, ILogger logger, Func<Task> handler)
        {
            try
            {
                await handler();
            }
            catch (Exception ex)
            {
                throw ToRpcException(ex, context, logger, denialIsNotFound: false);
            }
        }
    }
}
