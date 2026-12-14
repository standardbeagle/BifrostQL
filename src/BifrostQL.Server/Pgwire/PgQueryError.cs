namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// Maps a query-phase exception to the client-safe <c>(SQLSTATE, message)</c> pair the
    /// wire may carry. Shared by the simple-query loop and the extended query protocol so
    /// both sanitize identically.
    ///
    /// <para>Only a <see cref="PgQueryTranslationException"/> — the recognizer's own curated,
    /// deliberately user-facing message (bad syntax, unknown relation/column) — is forwarded
    /// verbatim, with its own SQLSTATE. Every other exception, including
    /// <see cref="BifrostQL.Core.Resolvers.BifrostExecutionError"/>, is sanitized to a generic
    /// internal_error: its message is NOT provably leak-free (it can wrap raw driver/DB text
    /// or caller-supplied detail), so forwarding it could leak schema/infrastructure detail.
    /// The full exception is logged server-side by the caller; only the sanitized string
    /// crosses the wire. Fail closed toward sanitization — see
    /// <c>.claude/rules/protocol-adapter-security.md</c> invariant 3.</para>
    ///
    /// <para>An authorization denial is mapped by CONDITION, not lumped into the internal
    /// fault bucket. The policy transformers tag their throw with
    /// <see cref="BifrostQL.Core.Resolvers.BifrostExecutionError.AccessDeniedCode"/>, and a
    /// funnel that ignores that tag reports a denial as XX000 — the SQLSTATE that tells a
    /// driver the server faulted and the request is worth retrying. A denial can never
    /// succeed on retry, so it maps to 42501 (insufficient_privilege), which clients
    /// already treat as terminal. Only the code and the category cross the wire; the
    /// message stays identifier-free, so this does not weaken invariant 3. See invariant
    /// 10 — map by condition so the same condition reads the same on every door.</para>
    /// </summary>
    internal static class PgQueryError
    {
        public static (string SqlState, string Message) Map(Exception ex) => ex switch
        {
            PgQueryTranslationException t => (t.SqlState, t.Message),
            BifrostQL.Core.Resolvers.BifrostExecutionError b
                when b.ErrorCode == BifrostQL.Core.Resolvers.BifrostExecutionError.AccessDeniedCode
                => (PgWireProtocol.SqlStateInsufficientPrivilege, PgWireProtocol.AccessDeniedErrorMessage),
            // The backing database refused the statement for the login's own privileges (a
            // read-only login writing). Terminal like a policy denial, so the same 42501 and the
            // same identifier-free text: the database's message names the object (invariant 3).
            BifrostQL.Core.Resolvers.BifrostExecutionError b
                when b.ErrorCode == BifrostQL.Core.Resolvers.BifrostExecutionError.PermissionDeniedCode
                => (PgWireProtocol.SqlStateInsufficientPrivilege, PgWireProtocol.AccessDeniedErrorMessage),
            // A statement a schema reload overtook did not run and runs on the new model when sent
            // again: the retryable 40001 with the core's fixed, identifier-free text. Untagged, it
            // fell to XX000, which reads as a server fault (invariant 10).
            BifrostQL.Core.Resolvers.BifrostExecutionError b
                when b.ErrorCode == BifrostQL.Core.Resolvers.QueryIntentExecutor.StaleModelCode
                => (PgWireProtocol.SqlStateSerializationFailure, BifrostQL.Core.Resolvers.QueryIntentExecutor.StaleModelMessage),
            // The database chose the write as a deadlock victim and rolled it back whole: Postgres's
            // own retryable 40P01, with the core's fixed text (it names no relation; invariant 3).
            BifrostQL.Core.Resolvers.BifrostExecutionError b
                when b.ErrorCode == BifrostQL.Core.Resolvers.BifrostExecutionError.SaveConflictCode
                => (PgWireProtocol.SqlStateDeadlockDetected, BifrostQL.Core.Resolvers.BifrostExecutionError.SaveConflictMessage),
            // The backing database refused the statement (a stale model naming a dropped column,
            // a failed cast in the database). A statement error, not a session error: XX000 made
            // Npgsql break the connection, though the server keeps the session usable.
            BifrostQL.Core.Resolvers.BifrostExecutionError b
                when b.ErrorCode == BifrostQL.Core.Resolvers.BifrostExecutionError.DatabaseErrorCode
                => (PgWireProtocol.SqlStateFdwError, PgWireProtocol.DatabaseErrorMessage),
            // The database cancelled the statement at its own time limit. Postgres answers its
            // statement_timeout with 57014 query_canceled, a statement error. XX000 made Npgsql
            // break the connection, though the server keeps the session usable.
            BifrostQL.Core.Resolvers.BifrostExecutionError b
                when b.ErrorCode == BifrostQL.Core.Resolvers.BifrostExecutionError.StatementTimeoutCode
                => (PgWireProtocol.SqlStateQueryCanceled, PgWireProtocol.StatementTimeoutMessage),
            // The database could not read a value as its column's type (a malformed uuid, a bad
            // date, a number out of range). A data exception the caller can fix, not a server
            // fault: XX000 made Npgsql break the connection. The text is pgwire's own, because an
            // authored INVALID_VALUE message can carry caller detail (invariant 3).
            BifrostQL.Core.Resolvers.BifrostExecutionError b
                when b.ErrorCode == BifrostQL.Core.Resolvers.BifrostExecutionError.InvalidValueCode
                => (PgWireProtocol.SqlStateDataException, PgWireProtocol.InvalidValueMessage),
            _ => (PgWireProtocol.SqlStateInternalError, PgWireProtocol.InternalQueryErrorMessage),
        };
    }
}
