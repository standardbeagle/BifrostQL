namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// Wire constants for the PostgreSQL frontend/backend protocol v3.0 as used by
    /// this front door's startup + authentication phase (slice 1). Only the message
    /// types the handshake exchanges are named here; the simple/extended query
    /// protocol constants arrive with the query-loop slice.
    ///
    /// <para>Reference: PostgreSQL protocol, section "Message Formats". Integers are
    /// big-endian; a typed message is <c>[Byte1 type][Int32 length incl. self][body]</c>;
    /// the untyped startup / SSLRequest packets are <c>[Int32 length incl. self][body]</c>.</para>
    /// </summary>
    internal static class PgWireProtocol
    {
        /// <summary>Protocol 3.0 version code sent in the StartupMessage (major 3, minor 0).</summary>
        public const int ProtocolVersion3 = 196608; // (3 << 16) | 0

        /// <summary>
        /// The magic version code an SSLRequest carries in place of a protocol version
        /// (80877103 = 1234 &lt;&lt; 16 | 5679). The packet is exactly 8 bytes.
        /// </summary>
        public const int SslRequestCode = 80877103;

        /// <summary>
        /// The magic code a GSSENCRequest carries (80877104). We do not offer GSSAPI
        /// encryption; the client is told 'N' and expected to fall back.
        /// </summary>
        public const int GssEncRequestCode = 80877104;

        /// <summary>The CancelRequest magic code (80877102); rejected during startup.</summary>
        public const int CancelRequestCode = 80877102;

        // ---- Backend (server → client) message type bytes ----
        public const byte AuthenticationRequest = (byte)'R';
        public const byte ErrorResponse = (byte)'E';
        public const byte ReadyForQuery = (byte)'Z';
        public const byte ParameterStatus = (byte)'S';
        public const byte BackendKeyData = (byte)'K';

        // ---- Simple query protocol message type bytes (slice 2) ----
        public const byte RowDescription = (byte)'T';   // backend: result column layout
        public const byte DataRow = (byte)'D';          // backend: one result row (text values)
        public const byte CommandComplete = (byte)'C';  // backend: command tag, e.g. "SELECT 3"

        public const byte EmptyQueryResponse = (byte)'I'; // backend: in place of CommandComplete, the query held no statement

        // ---- Extended query protocol backend message type bytes (slice 5) ----
        // Direction disambiguates the reused letters: '1'/'2'/'3'/'t'/'n'/'s' are
        // backend-only here, while the frontend Parse/Bind/Describe/Execute/Sync/Close
        // messages below share letters with unrelated backend types (e.g. frontend
        // Execute 'E' vs backend ErrorResponse 'E') but never on the same direction.
        public const byte ParseComplete = (byte)'1';         // backend: Parse succeeded
        public const byte BindComplete = (byte)'2';          // backend: Bind succeeded
        public const byte CloseComplete = (byte)'3';         // backend: Close succeeded
        public const byte ParameterDescription = (byte)'t';  // backend: prepared-statement param type OIDs
        public const byte NoData = (byte)'n';                // backend: statement/portal yields no rows
        public const byte PortalSuspended = (byte)'s';       // backend: Execute row-limit reached, more rows remain

        // ---- Frontend (client → server) message type bytes ----
        public const byte PasswordMessage = (byte)'p'; // also SASLInitialResponse / SASLResponse
        public const byte Query = (byte)'Q';           // simple query: a single SQL string
        public const byte Terminate = (byte)'X';       // client asks to close the session

        // ---- Extended query protocol frontend message type bytes (slice 5) ----
        public const byte ParseMessage = (byte)'P';    // frontend: prepare a named/unnamed statement
        public const byte BindMessage = (byte)'B';     // frontend: bind params into a portal
        public const byte DescribeMessage = (byte)'D'; // frontend: describe a statement ('S') or portal ('P')
        public const byte ExecuteMessage = (byte)'E';  // frontend: run a portal
        public const byte SyncMessage = (byte)'S';     // frontend: close the extended sequence → ReadyForQuery
        public const byte CloseMessage = (byte)'C';    // frontend: drop a statement ('S') or portal ('P')
        public const byte FlushMessage = (byte)'H';    // frontend: flush buffered output (no-op here — we flush each frame)

        /// <summary>
        /// The highest <c>$N</c> placeholder ordinal a statement may use. Bind and
        /// ParameterDescription carry the parameter count as an Int16, so no client can bind
        /// more than this many values; a higher ordinal is refused as a syntax error.
        /// </summary>
        public const int MaxParameterOrdinal = short.MaxValue;

        /// <summary>Describe/Close target discriminator: a prepared statement.</summary>
        public const byte DescribeStatement = (byte)'S';

        /// <summary>Describe/Close target discriminator: a portal.</summary>
        public const byte DescribePortal = (byte)'P';

        /// <summary>
        /// ReadyForQuery transaction-status byte for autocommit: 'I' = idle, not inside a
        /// transaction block. Slice 2 is autocommit only, so every ReadyForQuery is idle.
        /// </summary>
        public const byte TransactionStatusIdle = (byte)'I';

        /// <summary>
        /// Format code for a result column value in the simple query protocol. Simple
        /// query has no binary format negotiation — every value is text (0).
        /// </summary>
        public const short FormatText = 0;

        /// <summary>ErrorResponse/RowDescription/DataRow use a NULL value length of -1.</summary>
        public const int NullValueLength = -1;

        // ---- Authentication request sub-codes (Int32 following the 'R' header) ----
        public const int AuthOk = 0;
        public const int AuthCleartextPassword = 3;
        public const int AuthSasl = 10;
        public const int AuthSaslContinue = 11;
        public const int AuthSaslFinal = 12;

        /// <summary>The only SASL mechanism this front door offers.</summary>
        public const string ScramSha256 = "SCRAM-SHA-256";

        // ---- ErrorResponse field codes (see protocol "Error and Notice Message Fields") ----
        public const byte ErrorFieldSeverity = (byte)'S';
        public const byte ErrorFieldSeverityNonLocalized = (byte)'V';
        public const byte ErrorFieldCode = (byte)'C';
        public const byte ErrorFieldMessage = (byte)'M';
        public const byte ErrorFieldTerminator = 0;

        // SQLSTATE codes used by the handshake.
        public const string SqlStateInvalidAuthorization = "28000"; // invalid_authorization_specification
        public const string SqlStateInvalidPassword = "28P01";      // invalid_password
        public const string SqlStateProtocolViolation = "08P01";    // protocol_violation
        public const string SqlStateFeatureNotSupported = "0A000";  // feature_not_supported

        // SQLSTATE codes used by the simple query path (slice 2). A query-phase error
        // is non-fatal: it surfaces as a "ERROR"-severity ErrorResponse and the session
        // stays usable (autocommit), unlike the "FATAL" handshake rejections above.
        public const string SqlStateSyntaxError = "42601";    // syntax_error (unrecognized SQL)
        public const string SqlStateUndefinedColumn = "42703"; // undefined_column (absent OR read-denied column)
        public const string SqlStateInternalError = "XX000";  // internal_error (execution fault)
        public const string SqlStateInsufficientPrivilege = "42501"; // insufficient_privilege (authorization denial)
        /// <summary>
        /// serialization_failure: the statement was overtaken by a schema reload and did not run.
        /// Chosen over 57P01 (admin_shutdown), which tells a driver the CONNECTION is ending; the
        /// session survives here. 40001 is the class drivers and ORMs already retry (Npgsql's
        /// <c>IsTransient</c>, JDBC retry loops), and its meaning (a concurrent change made this
        /// statement unrunnable as issued; run it again) matches the condition.
        /// </summary>
        public const string SqlStateSerializationFailure = "40001";

        /// <summary>deadlock_detected: the write was a deadlock victim and rolled back whole; retryable.</summary>
        public const string SqlStateDeadlockDetected = "40P01";

        /// <summary>
        /// fdw_error: the backing database refused the statement (an untagged
        /// <c>DATABASE_ERROR</c>). Postgres's own code for an error raised by a foreign data
        /// source, which is what the backing database is to a pgwire client. Chosen over
        /// XX000 because drivers treat class XX as connection-fatal (Npgsql's
        /// <c>IsCriticalFailure</c>: 53, 57P01-03, 58, F0, XX), so a statement error would end
        /// a session the server keeps open. Not a transient class: a blind retry repeats it.
        /// </summary>
        public const string SqlStateFdwError = "HV000";

        /// <summary>Message for <see cref="SqlStateFdwError"/>: fixed, identifier-free text (invariant 3).</summary>
        public const string DatabaseErrorMessage = "the database could not run the statement.";

        // SQLSTATE codes used by the extended query protocol + connection admission (slice 5).
        public const string SqlStateQueryCanceled = "57014";        // query_canceled (CancelRequest matched)
        public const string SqlStateTooManyConnections = "53300";   // too_many_connections (over the limit)
        public const string SqlStateAdminShutdown = "57P01";        // admin_shutdown (the host is stopping)
        public const string SqlStateInvalidSqlStatementName = "26000"; // reference to an unknown prepared statement/portal
        /// <summary>
        /// program_limit_exceeded, for a per-session cap (<c>MaxPreparedStatements</c>,
        /// <c>MaxPortals</c>, <c>MaxSessionStatementBytes</c>, <c>MaxSessionPortalBytes</c>): the
        /// statement is refused and the session keeps running. Not 53400
        /// (configuration_limit_exceeded): Npgsql breaks the connection on any class-53 code
        /// (<c>PostgresErrorCodes.IsCriticalFailure</c>: 53, 57P01-03, 58, F0, XX, and 08P01
        /// after startup) and also counts 53400 as transient, so a retry policy repeats a refusal
        /// that only closing statements or portals clears. Class 54 is a limit the server puts on
        /// what a statement may do, which is this condition; it is neither critical nor transient.
        /// </summary>
        public const string SqlStateSessionLimitExceeded = "54000";

        /// <summary>
        /// invalid_text_representation: a Bind parameter's text the declared type cannot read
        /// (<c>not-a-number</c> for an int8). PostgreSQL's own code for this Bind failure.
        /// </summary>
        public const string SqlStateInvalidTextRepresentation = "22P02";

        /// <summary>
        /// numeric_value_out_of_range: a Bind parameter's number the declared type cannot hold
        /// (an int8 past 2^63). PostgreSQL's own code for this Bind failure.
        /// </summary>
        public const string SqlStateNumericValueOutOfRange = "22003";

        /// <summary>
        /// data_exception: the backing database could not read a value as its column's type (an
        /// <c>INVALID_VALUE</c>: a malformed uuid, a bad date, a number out of range). The class
        /// code, because the core's condition spans several class-22 codes (22P02, 22007, 22008,
        /// 22003) and engines that report none. Not XX000, which Npgsql treats as
        /// connection-fatal.
        /// </summary>
        public const string SqlStateDataException = "22000";

        /// <summary>Message for <see cref="SqlStateDataException"/>: fixed, value-free text (invariant 3).</summary>
        public const string InvalidValueMessage = "a value could not be read as its column's type.";
        public const string SqlStateProgramLimitExceeded = "54000"; // program_limit_exceeded (result over max-query-rows)

        /// <summary>
        /// Client-safe ErrorResponse message when an unbounded or over-ceiling SELECT has more
        /// rows than the server's max-query-rows ceiling allows. Fixed text: no table, column
        /// or limit value.
        /// </summary>
        public const string RowCeilingExceededMessage = "result exceeds the server row limit; add a LIMIT clause";

        /// <summary>
        /// Client-safe ErrorResponse message for a query aborted by a matching CancelRequest.
        /// This is the standard PostgreSQL wording; it carries no server-internal detail.
        /// </summary>
        public const string QueryCanceledMessage = "canceling statement due to user request";

        /// <summary>
        /// Client-safe ErrorResponse message, with <see cref="SqlStateQueryCanceled"/>, for a
        /// statement the backing database cancelled at its own time limit (a
        /// <c>STATEMENT_TIMEOUT</c>). PostgreSQL's own wording for its statement_timeout; it
        /// carries no server-internal detail.
        /// </summary>
        public const string StatementTimeoutMessage = "canceling statement due to statement timeout";

        /// <summary>Client-safe ErrorResponse message when the connection limit is reached.</summary>
        public const string TooManyConnectionsMessage = "too many connections for the pgwire endpoint";
        public const string AdminShutdownMessage = "terminating connection due to server shutdown";

        /// <summary>
        /// Generic, client-safe ErrorResponse message for a query that failed with an
        /// unexpected or non-user-facing execution fault. The raw exception text (driver/DB
        /// identifiers, schema names, stack detail) is logged server-side and NEVER sent on
        /// the wire — only a deliberately user-facing query error (a translation/syntax
        /// error) forwards its curated message. Fail-closed toward this string.
        /// </summary>
        public const string InternalQueryErrorMessage = "internal error during query execution.";

        /// <summary>
        /// Client-safe ErrorResponse message for a query refused by the authorization
        /// policy. Deliberately identifier-free: the caller learns the CATEGORY of the
        /// refusal — and, via SQLSTATE 42501, that retrying is pointless — but never which
        /// table or column it was denied, so the message cannot be used to enumerate a
        /// schema the caller cannot read. See
        /// <c>.claude/rules/protocol-adapter-security.md</c> invariants 3 and 10.
        /// </summary>
        public const string AccessDeniedErrorMessage = "permission denied.";

        /// <summary>ErrorResponse severity for a handshake rejection: the connection closes.</summary>
        public const string SeverityFatal = "FATAL";

        /// <summary>ErrorResponse severity for a query error: the connection stays alive.</summary>
        public const string SeverityError = "ERROR";
    }
}
