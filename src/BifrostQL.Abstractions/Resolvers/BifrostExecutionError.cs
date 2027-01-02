using System;
using System.Data.Common;
using System.Text.RegularExpressions;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Bifrost-native execution error that replaces GraphQL.NET's ExecutionError.
    /// Represents an error encountered during field resolution or query execution.
    /// </summary>
    public class BifrostExecutionError : Exception
    {
        public BifrostExecutionError(string message)
            : base(message)
        {
        }

        public BifrostExecutionError(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        /// <summary>
        /// The field path where the error occurred, for structured error reporting.
        /// </summary>
        public IReadOnlyList<object>? ErrorPath { get; init; }

        /// <summary>
        /// Additional metadata about the error (error codes, hints, etc.).
        /// </summary>
        public IDictionary<string, object?>? Extensions { get; set; }
        
        /// <summary>
        /// Error code for programmatic handling.
        /// </summary>
        public string? ErrorCode { get; init; }

        /// <summary>
        /// True when <see cref="ErrorCode"/> is a code the model's metadata declares for a refusal
        /// of this row (<c>policy-write-when-code</c>), not one of BifrostQL's own. Code that acts
        /// on the condition cannot list such codes, so it asks this instead.
        /// </summary>
        public bool IsDeclaredRefusal { get; init; }

        /// <summary>
        /// True when the write was refused because of a value the caller sent: a model validation
        /// rule, or a null for a column that takes none. Such a refusal may carry no
        /// <see cref="ErrorCode"/>, so a protocol that cannot send the message asks this to tell
        /// the caller the value was at fault and not the server.
        /// </summary>
        public bool IsValueRefusal { get; init; }

        /// <summary>
        /// The name of the database constraint that refused the write, for a
        /// <see cref="ConflictCode"/>, <see cref="ExclusionViolationCode"/>,
        /// <see cref="ForeignKeyViolationCode"/> or <see cref="CheckViolationCode"/> error whose
        /// driver reports it (PostgreSQL does for every kind; SQL Server, MySQL and SQLite for a
        /// check), and for a <see cref="ValidationFailedCode"/> error raised with
        /// <c>RAISE ... USING CONSTRAINT</c>.
        /// It reaches the client as <c>extensions.constraint</c>: the schema author chose the name,
        /// and it is the one stable handle a client has to say which rule a write broke. The
        /// statement and the refused values never travel with it.
        /// </summary>
        public string? ConstraintName { get; init; }

        /// <summary>
        /// The constraint violation this error reports, set by <see cref="FromDatabaseException"/>
        /// for a unique, foreign-key, check or exclusion violation. It is server-side only: a
        /// host's <see cref="IDatabaseErrorMapper"/> reads it to answer with its own code, and
        /// it never reaches the wire (only <see cref="ConstraintName"/> does).
        /// </summary>
        public DatabaseConstraintViolation? ConstraintViolation { get; init; }

        /// <summary>
        /// For an error raised while a <c>&lt;table&gt;_batch</c> mutation ran one of its actions,
        /// the action's 0-based position in the <c>actions</c> list the client sent. It reaches
        /// the client as <c>extensions.actionIndex</c>, so a screen can show the refusal on the
        /// row that caused it. Null for an error that belongs to the batch as a whole (too many
        /// actions, a failed connection) and outside a batch.
        /// <para>Set by the batch pipeline after the error is raised, on the instance it
        /// catches. A transformer, hook or <see cref="IDatabaseErrorMapper"/> does not set it:
        /// the GraphQL answer takes it from the error the pipeline raised, so a mapper's
        /// replacement error keeps the index.</para>
        /// </summary>
        public int? ActionIndex { get; set; }

        /// <summary>
        /// The GraphQL field names a refusal is about, for a screen to show it under those
        /// fields. It reaches the client as <c>extensions.columns</c>. BifrostQL sets it when a
        /// table's <c>constraint-messages</c> lists columns for the constraint that refused the
        /// write, and otherwise for a unique violation (the key's columns) or a foreign-key
        /// violation (the child's key columns) whose table and columns the caller may read;
        /// null otherwise.
        /// </summary>
        public IReadOnlyList<string>? Columns { get; init; }

        /// <summary>
        /// <see cref="ErrorCode"/> for a unique or primary-key violation (PostgreSQL SQLSTATE
        /// <c>23505</c>), and for other conflicts with the stored rows.
        /// </summary>
        public const string ConflictCode = "CONFLICT";

        /// <summary>
        /// <see cref="ErrorCode"/> for an exclusion-constraint violation (PostgreSQL SQLSTATE
        /// <c>23P01</c>): the row conflicts with a stored one under the constraint's operators,
        /// such as two overlapping bookings of one room.
        /// </summary>
        public const string ExclusionViolationCode = "EXCLUSION_VIOLATION";

        /// <summary>
        /// <see cref="ErrorCode"/> for a foreign-key violation: the row refers to one that does not
        /// exist, or the write removes one still referenced. PostgreSQL SQLSTATE <c>23503</c>, MySQL
        /// errors 1451 and 1452, SQL Server error 547 on a <c>FOREIGN KEY</c> or <c>REFERENCE</c>
        /// constraint, and SQLite extended code 787.
        /// </summary>
        public const string ForeignKeyViolationCode = "FOREIGN_KEY_VIOLATION";

        /// <summary>
        /// <see cref="ErrorCode"/> for a <c>CHECK</c> constraint violation: PostgreSQL SQLSTATE
        /// <c>23514</c>, SQL Server error 547 on a <c>CHECK</c> constraint, MySQL error 3819, MariaDB
        /// error 4025 and SQLite's <c>SQLITE_CONSTRAINT_CHECK</c>. The message is fixed text and
        /// <c>extensions.constraint</c> names the constraint; the database's own message is not
        /// forwarded.
        /// </summary>
        public const string CheckViolationCode = "CHECK_VIOLATION";

        /// <summary>
        /// <see cref="ErrorCode"/> for a database error whose code the model lists in
        /// <c>:root { db-error-passthrough: … }</c>, such as a trigger's
        /// <c>RAISE EXCEPTION</c> (<c>P0001</c>): the message is the one the SQL wrote, verbatim,
        /// and <c>extensions.constraint</c> carries the name given with
        /// <c>RAISE ... USING CONSTRAINT</c> when there is one.
        /// <para>Also the code of a state transition a <c>state-column</c> table refuses. The
        /// message is then BifrostQL's own.</para>
        /// </summary>
        public const string ValidationFailedCode = "VALIDATION_FAILED";

        /// <summary>
        /// <see cref="ErrorCode"/> marking a read rejected by an authorization
        /// transformer (tenant scoping, row/column policy). It distinguishes a
        /// fail-closed access denial — which callers such as the MCP search tool
        /// treat as "table not visible, skip" — from validation or database
        /// failures, which must propagate rather than be swallowed as "no match".
        /// </summary>
        public const string AccessDeniedCode = "ACCESS_DENIED";

        /// <summary>
        /// <see cref="ErrorCode"/> for a GraphQL write that names a column no write may set: one an
        /// unconditional <c>policy-write-deny</c> denies to every caller, a computed column, or an
        /// identity column on insert. The message is
        /// <c>Column '&lt;column&gt;' on '&lt;table&gt;' is read-only.</c> and
        /// <c>extensions.columns</c> names the column. A column the caller may not read, or a name
        /// that does not exist, gets GraphQL's own unknown-field error instead.
        /// </summary>
        public const string ColumnReadOnlyCode = "COLUMN_READ_ONLY";

        /// <summary>
        /// <see cref="ErrorCode"/> marking an address that names nothing the caller can see: an
        /// unknown table or key, a malformed address, or a row scoped away by the read pipeline.
        /// Also a nested row in <c>save</c> or <c>sync</c> that isn't under the parent it was sent
        /// with; nothing is saved then.
        /// <para>The file-object seam raises it so a wire mapper can answer "not found" by condition
        /// rather than by exception type, and tell it apart from a fault that must answer 500.</para>
        /// </summary>
        public const string NotFoundCode = "NOT_FOUND";

        /// <summary>
        /// <see cref="ErrorCode"/> marking a value the database could not read as its column's
        /// type: a malformed uuid, a bad date, a number out of range. The caller can fix it, so
        /// it is not a <c>DATABASE_ERROR</c>. It is the code GraphQL.NET already answers with when
        /// a variable fails to coerce, so a client handles one word for both.
        /// </summary>
        public const string InvalidValueCode = "INVALID_VALUE";

        /// <summary>
        /// The code of a row an undo passes over because the row was erased (a retention purge
        /// removed it for good) or its <c>clear-columns</c> were cleared: the undo store holds none of its values.
        /// </summary>
        public const string ErasedCode = "ERASED";

        /// <summary>
        /// <see cref="ErrorCode"/> for a statement the database cancelled at its own time limit
        /// (<see cref="IsStatementTimeout"/>). Every front door answers with this code, which the
        /// caller may retry; the GraphQL HTTP mount throws it to the host as
        /// <see cref="BifrostStatementTimeoutException"/> instead only when the host opted in
        /// (<c>BifrostHttpOptions.ThrowStatementTimeoutToHost</c>).
        /// </summary>
        public const string StatementTimeoutCode = "STATEMENT_TIMEOUT";

        /// <summary>
        /// <see cref="ErrorCode"/> for a database failure no narrower code describes. The message
        /// is fixed text unless <see cref="ExposeDbErrorsEnvVar"/> is set (local debugging only).
        /// </summary>
        public const string DatabaseErrorCode = "DATABASE_ERROR";

        /// <summary>
        /// <see cref="ErrorCode"/> for a statement the database refused because the login the
        /// connection uses lacks the privilege: PostgreSQL SQLSTATE <c>42501</c>, SQL Server errors
        /// 229, 230 and 262, MySQL errors 1142, 1143 and 1044, and SQLite's <c>SQLITE_READONLY</c>
        /// and <c>SQLITE_AUTH</c>. A read-only login trying to write gets this instead of
        /// <c>DATABASE_ERROR</c>. The message is <see cref="PermissionDeniedMessage"/>; the
        /// database's own text, which names the object, is not forwarded.
        /// </summary>
        public const string PermissionDeniedCode = "PERMISSION_DENIED";

        /// <summary>The safe message for <see cref="PermissionDeniedCode"/>.</summary>
        public const string PermissionDeniedMessage =
            "Permission denied: the database login this connection uses is not allowed to do this.";

        /// <summary><see cref="ErrorCode"/> set by <see cref="ConnectionFailed"/>: the database could not be reached.</summary>
        public const string ConnectionFailedCode = "CONNECTION_FAILED";

        /// <summary><see cref="ErrorCode"/> set by <see cref="SchemaError"/>: the schema could not be loaded or read.</summary>
        public const string SchemaErrorCode = "SCHEMA_ERROR";

        /// <summary><see cref="ErrorCode"/> set by <see cref="QueryError"/>: the query failed validation.</summary>
        public const string QueryErrorCode = "QUERY_ERROR";

        /// <summary>
        /// <see cref="ErrorCode"/> for a write the database chose as a deadlock victim
        /// (<see cref="IsDeadlockVictim"/>): it rolled back whole, nothing of it was saved, and the
        /// same write may be sent again once the caller has reloaded what it changes. The message
        /// is <see cref="SaveConflictMessage"/>; the database's own text, which names relations, is
        /// not forwarded. Every other refusal, a stale <c>concurrency-token</c> (<c>CONFLICT</c>)
        /// or a state transition, keeps its own code.
        /// </summary>
        public const string SaveConflictCode = "SAVE_CONFLICT";

        /// <summary>The message for <see cref="SaveConflictCode"/>.</summary>
        public const string SaveConflictMessage =
            "Another save conflicted with yours. Nothing was saved. Reload the document, review the changes and try again.";

        /// <summary>Message for a <see cref="StatementTimeoutCode"/> error.</summary>
        public const string StatementTimeoutMessage =
            "This took too long, so the database stopped it. Nothing it was changing was saved; try again.";
        
        /// <summary>
        /// Suggested actions the user can take to resolve this error.
        /// </summary>
        public IReadOnlyList<string>? SuggestedActions { get; init; }

        /// <summary>
        /// Creates a connection-related error with helpful suggestions.
        /// </summary>
        public static BifrostExecutionError ConnectionFailed(string details, Exception? inner = null)
        {
            var message = $"Database connection failed: {details}";
            var extensions = new Dictionary<string, object?>
            {
                ["suggestions"] = new[]
                {
                    "Verify your connection string is correct",
                    "Ensure the database server is running and accessible",
                    "Check firewall settings allow connections on the database port",
                    "Verify the database name exists"
                }
            };
            
            var ex = inner != null 
                ? new BifrostExecutionError(message, inner) { ErrorCode = ConnectionFailedCode, Extensions = extensions }
                : new BifrostExecutionError(message) { ErrorCode = ConnectionFailedCode, Extensions = extensions };
            
            return ex;
        }

        /// <summary>
        /// Creates a schema-related error.
        /// </summary>
        public static BifrostExecutionError SchemaError(string details, string? tableName = null)
        {
            return new BifrostExecutionError($"Schema error: {details}")
            {
                ErrorCode = SchemaErrorCode,
                Extensions = new Dictionary<string, object?>
                {
                    ["tableName"] = tableName
                }
            };
        }

        /// <summary>Environment variable that opts into surfacing raw database
        /// error text to clients (local debugging only).</summary>
        public const string ExposeDbErrorsEnvVar = "BIFROST_EXPOSE_DB_ERRORS";

        /// <summary>Safe, client-facing message for a unique/duplicate-key
        /// violation whose columns cannot be named: the key is not in the model, or
        /// the caller may not read its table or columns. A nameable key answers
        /// "A record with this &lt;fields&gt; already exists." instead.</summary>
        public const string ConflictMessage = "A conflicting record already exists.";

        /// <summary>The safe message for <see cref="ExclusionViolationCode"/>.</summary>
        public const string ExclusionViolationMessage = "The change conflicts with an existing record.";

        /// <summary>The safe message for <see cref="ForeignKeyViolationCode"/> when the
        /// relationship cannot be named (not in the model, or not readable by the caller).</summary>
        public const string ForeignKeyViolationMessage =
            "The change refers to a record that does not exist, or removes one that is still referenced.";

        /// <summary>The safe message for <see cref="CheckViolationCode"/>.</summary>
        public const string CheckViolationMessage = "The change does not satisfy a rule the database checks.";

        /// <summary>The safe message for <see cref="InvalidValueCode"/>. The driver's own text echoes
        /// the value and the column's type, so it is not forwarded.</summary>
        public const string InvalidValueMessage = "A value could not be read as its column's type.";

        /// <summary>
        /// True when the exception chain holds a driver error whose code says a unique or primary-key
        /// constraint refused the write. Read from the driver's code, never its text: drivers echo the
        /// caller's values (Postgres 22P02, MySQL 1366, SQL Server 2628 all quote the rejected value),
        /// so a phrase match calls any error that quotes "duplicate key" a conflict. The codes, as the
        /// pinned drivers report them:
        /// <list type="bullet">
        /// <item>PostgreSQL: SqlState <c>23505</c>.</item>
        /// <item>MySQL: SqlState <c>23000</c>, which foreign-key and not-null failures share, with
        /// server error 1062 in <c>Data["Server Error Code"]</c>.</item>
        /// <item>SQL Server: no SqlState; error 2627 (constraint) or 2601 (unique index) in
        /// <c>Data["HelpLink.EvtID"]</c>.</item>
        /// <item>SQLite: no SqlState and nothing in <c>Data</c>; extended code 2067 (unique) or 1555
        /// (primary key) on <c>SqliteException.SqliteExtendedErrorCode</c>, read by name because this
        /// assembly references no driver. A trigger's RAISE text has the same message wrapper as the
        /// engine's unique check, so the text cannot stand in for the code.</item>
        /// </list>
        /// Pinned against the real engines by <c>ConstraintViolationClassificationTests</c>.
        /// </summary>
        public static bool IsUniqueViolation(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DbException db && IsUniqueViolationCode(db))
                    return true;
            }
            return false;
        }

        private static bool IsUniqueViolationCode(DbException db) => db.SqlState switch
        {
            UniqueViolationSqlState => true,
            MySqlIntegrityViolationSqlState => db.Data[MySqlServerErrorCodeKey] is MySqlDuplicateKeyErrorCode,
            null => db.Data[SqlServerErrorNumberKey] is SqlServerUniqueConstraintNumber or SqlServerUniqueIndexNumber
                || SqliteExtendedErrorCode(db) is SqliteUniqueExtendedCode or SqlitePrimaryKeyExtendedCode,
            _ => false,
        };

        /// <summary>The SQLite extended result code of a <c>SqliteException</c>, or null for any other error.</summary>
        private static int? SqliteExtendedErrorCode(DbException db)
        {
            var type = db.GetType();
            if (type.FullName != SqliteExceptionTypeName)
                return null;
            return type.GetProperty(SqliteExtendedErrorCodeProperty)?.GetValue(db) as int?;
        }

        /// <summary>MySQL SQLSTATE 23000, shared by duplicate-key, foreign-key and not-null failures.</summary>
        private const string MySqlIntegrityViolationSqlState = "23000";

        /// <summary>The <see cref="Exception.Data"/> key under which MySqlConnector carries the server error number.</summary>
        private const string MySqlServerErrorCodeKey = "Server Error Code";

        /// <summary>MySQL error 1062 <c>ER_DUP_ENTRY</c>.</summary>
        private const int MySqlDuplicateKeyErrorCode = 1062;

        /// <summary>The <see cref="Exception.Data"/> key under which Microsoft.Data.SqlClient carries the server error number.</summary>
        private const string SqlServerErrorNumberKey = "HelpLink.EvtID";

        /// <summary>SQL Server error 2627: violation of a PRIMARY KEY or UNIQUE constraint.</summary>
        private const string SqlServerUniqueConstraintNumber = "2627";

        /// <summary>SQL Server error 2601: duplicate key row in a unique index.</summary>
        private const string SqlServerUniqueIndexNumber = "2601";

        private const string SqliteExceptionTypeName = "Microsoft.Data.Sqlite.SqliteException";
        private const string SqliteExtendedErrorCodeProperty = "SqliteExtendedErrorCode";

        /// <summary>SQLite <c>SQLITE_CONSTRAINT_UNIQUE</c>.</summary>
        private const int SqliteUniqueExtendedCode = 2067;

        /// <summary>SQLite <c>SQLITE_CONSTRAINT_PRIMARYKEY</c>.</summary>
        private const int SqlitePrimaryKeyExtendedCode = 1555;

        private const string UniqueViolationSqlState = "23505";
        private const string ExclusionViolationSqlState = "23P01";
        private const string ForeignKeyViolationSqlState = "23503";
        private const string CheckViolationSqlState = "23514";

        /// <summary>
        /// The <see cref="Exception.Data"/> keys under which Npgsql's <c>PostgresException</c>
        /// carries the violated table's schema and name.
        /// </summary>
        private const string DriverSchemaNameKey = "SchemaName";
        private const string DriverTableNameKey = "TableName";

        /// <summary>
        /// The <see cref="Exception.Data"/> key under which Npgsql's <c>PostgresException</c>
        /// carries the constraint name. Read from <c>Data</c> because this assembly references
        /// no driver.
        /// </summary>
        private const string DriverConstraintNameKey = "ConstraintName";

        /// <summary>
        /// The first driver error in the chain whose SQLSTATE is a unique, exclusion or foreign-key
        /// violation. Read from the SQLSTATE rather than the text, which echoes the values. A driver
        /// that reports no such SQLSTATE (SQL Server, SQLite, and MySQL's shared <c>23000</c>) is
        /// left to <see cref="IsUniqueViolation"/>.
        /// </summary>
        private static DbException? FindIntegrityViolation(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DbException { SqlState: UniqueViolationSqlState or ExclusionViolationSqlState or ForeignKeyViolationSqlState } db)
                    return db;
            }
            return null;
        }

        /// <summary>
        /// True when the exception chain holds a driver error whose SQLSTATE says a value could not
        /// be read as its column's type (class 22, the data exceptions a bad input raises). Read from
        /// the code rather than the text, which echoes the value. SQL Server reports no SQLSTATE, so
        /// its conversion and overflow errors are read from <c>Data["HelpLink.EvtID"]</c>. MySQL
        /// files three under a general SQLSTATE, read from the server error number: 1265 (a label an
        /// <c>ENUM</c> or <c>SET</c> column lacks), 1366 (an incorrect value for a column) and 1525
        /// (an incorrect date in a comparison).
        /// </summary>
        public static bool IsInvalidValue(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DbException { SqlState: "22P02" or "22007" or "22008" or "22003" })
                    return true;
                if (current is DbException { Data: var data }
                    && (data[MySqlServerErrorCodeKey] is MySqlDataTruncatedErrorCode or MySqlWrongValueForColumnErrorCode or MySqlWrongValueErrorCode
                        || data[SqlServerErrorNumberKey] is string number && SqlServerInvalidValueNumbers.Contains(number)))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True when the exception chain holds a driver error whose code says a column cannot store
        /// what it was given: nothing for a required column (SQL Server 515, PostgreSQL <c>23502</c>,
        /// MySQL 1048 and 1364, SQLite extended code 1299) or text that is too long (SQL Server 2628
        /// and 8152, PostgreSQL <c>22001</c>, MySQL 1406). <see cref="FromDatabaseException"/> still
        /// answers such a failure as <see cref="DatabaseErrorCode"/>; a front door that words bad input
        /// asks this.
        /// </summary>
        public static bool IsUnstorableValue(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DbException db
                    && (db.SqlState is "23502" or "22001"
                        || db.Data[SqlServerErrorNumberKey] is "515" or "2628" or "8152"
                        || db.Data[MySqlServerErrorCodeKey] is 1048 or 1364 or 1406
                        || SqliteExtendedErrorCode(db) is SqliteNotNullExtendedCode))
                    return true;
            }
            return false;
        }

        /// <summary>SQLite <c>SQLITE_CONSTRAINT_NOTNULL</c>.</summary>
        private const int SqliteNotNullExtendedCode = 1299;

        /// <summary>
        /// True when the exception chain holds a driver error whose code says the database login
        /// lacks the privilege for the statement (<see cref="PermissionDeniedCode"/>). Read from the
        /// code, never the text: PostgreSQL SQLSTATE <c>42501</c>; SQL Server errors 229 (object),
        /// 230 (column), 262 (database) and 1088 (no <c>ALTER</c> on the table) in
        /// <c>Data["HelpLink.EvtID"]</c>; MySQL server errors
        /// 1142 (table), 1143 (column) and 1044 (database), whose SQLSTATE <c>42000</c> is shared
        /// with syntax errors; SQLite primary codes 8 <c>SQLITE_READONLY</c> and 23
        /// <c>SQLITE_AUTH</c>. Pinned against the real engines by
        /// <c>PermissionDeniedClassificationTests</c>.
        /// </summary>
        public static bool IsPermissionDenied(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is not DbException db)
                    continue;
                if (db.SqlState == InsufficientPrivilegeSqlState)
                    return true;
                if (db.Data[SqlServerErrorNumberKey] is "229" or "230" or "262" or "1088")
                    return true;
                if (db.Data[MySqlServerErrorCodeKey] is 1142 or 1143 or 1044)
                    return true;
                if (SqlitePrimaryErrorCode(db) is SqliteReadOnlyCode or SqliteAuthCode)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The answer for an insert that brings its own value for a column the database numbers, as an
        /// upsert with the id of a row that does not exist does.
        /// </summary>
        private const string GeneratedIdMessage =
            "The database gives a new row its id, so a write cannot choose one. Leave the id out to insert a new row.";

        /// <summary>
        /// True when the exception chain holds a driver error whose code says the write gave a value to a
        /// column only the database fills: SQL Server error 544 (an identity column) and PostgreSQL
        /// SQLSTATE <c>428C9</c> (<c>GENERATED ALWAYS</c>). The other engines store the value.
        /// </summary>
        private static bool IsGeneratedValueRefused(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DbException db
                    && (db.SqlState == "428C9" || db.Data[SqlServerErrorNumberKey] is "544"))
                    return true;
            }
            return false;
        }

        /// <summary>PostgreSQL <c>insufficient_privilege</c>.</summary>
        private const string InsufficientPrivilegeSqlState = "42501";

        /// <summary>SQLite <c>SQLITE_READONLY</c>: a write to a database opened, or mounted, read-only.</summary>
        private const int SqliteReadOnlyCode = 8;

        /// <summary>SQLite <c>SQLITE_AUTH</c>: an authorizer refused the statement.</summary>
        private const int SqliteAuthCode = 23;

        /// <summary>The SQLite primary result code of a <c>SqliteException</c>, or null for any other error.</summary>
        private static int? SqlitePrimaryErrorCode(DbException db)
        {
            var type = db.GetType();
            if (type.FullName != SqliteExceptionTypeName)
                return null;
            return type.GetProperty("SqliteErrorCode")?.GetValue(db) as int?;
        }

        /// <summary>MySQL error 1265 <c>WARN_DATA_TRUNCATED</c>, an error under strict mode: a value
        /// the column cannot hold, such as a label its <c>ENUM</c> does not list.</summary>
        private const int MySqlDataTruncatedErrorCode = 1265;
        private const int MySqlWrongValueForColumnErrorCode = 1366;
        private const int MySqlWrongValueErrorCode = 1525;

        /// <summary>
        /// SQL Server's errors for a value it cannot convert to the type it is compared with or
        /// stored as: 241, 242, 295 and 296 (dates), 245 and 8114 (numbers), 235 and 293 (money),
        /// 8169 (uniqueidentifier), and 220, 232, 244, 248 and 8115 (out of range).
        /// </summary>
        private static readonly HashSet<string> SqlServerInvalidValueNumbers = new(StringComparer.Ordinal)
        {
            "220", "232", "235", "241", "242", "244", "245", "248", "293", "295", "296", "8114", "8115", "8169",
        };

        /// <summary>
        /// PostgreSQL's <c>query_canceled</c>: raised by <c>statement_timeout</c>, and also by a
        /// cancel the client sent, which is why <see cref="IsStatementTimeout"/> is asked only
        /// while the request's own token is live.
        /// </summary>
        private const string QueryCanceledSqlState = "57014";

        /// <summary>
        /// The Win32 error a SQL Server client command timeout carries as its inner exception
        /// (<c>WAIT_TIMEOUT</c>), the documented way to tell it from other <c>SqlException</c>s
        /// without referencing the driver.
        /// </summary>
        private const int WaitTimeoutNativeError = 258;

        /// <summary>
        /// True when the exception chain says the database, or the driver's command timeout, ended
        /// a statement at its time limit: SQLSTATE <c>57014</c> (PostgreSQL <c>statement_timeout</c>),
        /// a <see cref="TimeoutException"/> (Npgsql's and MySqlConnector's command timeouts) or a
        /// Win32 <c>WAIT_TIMEOUT</c> (SQL Server's). A query cancel also raises <c>57014</c>, so a
        /// caller asks this only when the request's own token is not cancelled. MySQL's server-side
        /// <c>max_execution_time</c> (error 3024, SQLSTATE <c>HY000</c>) is not recognised: its
        /// SQLSTATE is shared with unrelated errors.
        /// </summary>
        public static bool IsStatementTimeout(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                switch (current)
                {
                    case DbException { SqlState: QueryCanceledSqlState }:
                    case TimeoutException:
                    case System.ComponentModel.Win32Exception { NativeErrorCode: WaitTimeoutNativeError }:
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True when the exception chain holds a driver error saying the database chose this
        /// transaction as a deadlock victim and rolled it back. Read from the driver's code, never
        /// its text: PostgreSQL SQLSTATE <c>40P01</c> <c>deadlock_detected</c>, SQL Server error
        /// 1205, MySQL error 1213 <c>ER_LOCK_DEADLOCK</c>. A serialization failure (<c>40001</c>)
        /// or a lock-wait timeout is not a deadlock and is not matched.
        /// </summary>
        public static bool IsDeadlockVictim(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is not DbException db)
                    continue;
                if (db.SqlState == DeadlockDetectedSqlState
                    || db.Data[SqlServerErrorNumberKey] is SqlServerDeadlockVictimNumber
                    || db.Data[MySqlServerErrorCodeKey] is MySqlDeadlockErrorCode)
                    return true;
            }
            return false;
        }

        /// <summary>Whether <paramref name="code"/>, as a model names a database error, is one <see cref="IsDeadlockVictim"/> answers for.</summary>
        public static bool IsDeadlockCode(string code)
            => string.Equals(code, DeadlockDetectedSqlState, StringComparison.OrdinalIgnoreCase)
               || code == SqlServerDeadlockVictimNumber
               || code == MySqlDeadlockErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>PostgreSQL SQLSTATE <c>40P01</c> <c>deadlock_detected</c>.</summary>
        private const string DeadlockDetectedSqlState = "40P01";

        /// <summary>SQL Server error 1205: the transaction was chosen as the deadlock victim.</summary>
        private const string SqlServerDeadlockVictimNumber = "1205";

        /// <summary>MySQL error 1213 <c>ER_LOCK_DEADLOCK</c>.</summary>
        private const int MySqlDeadlockErrorCode = 1213;

        /// <summary>
        /// Wraps an exception raised while executing SQL for client return.
        /// Intentional <see cref="BifrostExecutionError"/>s (validation, tenant,
        /// policy) carry safe, authored messages and pass through unchanged.
        /// Raw driver/database exceptions can expose schema names, identifiers,
        /// and infrastructure detail, so their message is replaced with a generic
        /// one; the original exception is retained as <see cref="Exception.InnerException"/>
        /// for server-side logging. Set <see cref="ExposeDbErrorsEnvVar"/> to
        /// <c>1</c>/<c>true</c> to surface the raw text for local debugging.
        /// </summary>
        public static BifrostExecutionError FromDatabaseException(Exception ex)
        {
            if (ex is BifrostExecutionError bifrost)
                return bifrost;

            // A constraint violation is client-actionable, not an infrastructure leak —
            // surface a safe, stable message, a code per kind of constraint and the
            // constraint's name, so callers (e.g. workflow steps mapping to HTTP 409) can
            // classify it without string-matching raw driver text.
            if (FindIntegrityViolation(ex) is { } violation)
            {
                var (code, safeMessage) = violation.SqlState switch
                {
                    UniqueViolationSqlState => (ConflictCode, ConflictMessage),
                    ExclusionViolationSqlState => (ExclusionViolationCode, ExclusionViolationMessage),
                    _ => (ForeignKeyViolationCode, ForeignKeyViolationMessage),
                };
                var kind = violation.SqlState switch
                {
                    UniqueViolationSqlState => DatabaseConstraintKind.Unique,
                    ExclusionViolationSqlState => DatabaseConstraintKind.Exclusion,
                    _ => DatabaseConstraintKind.ForeignKey,
                };
                var classified = ViolationOf(kind, violation);
                if (kind == DatabaseConstraintKind.ForeignKey)
                    classified = classified with { RowStillReferenced = PostgresForeignKeySide(violation) };
                return new BifrostExecutionError(safeMessage, ex)
                {
                    ErrorCode = code,
                    ConstraintName = violation.Data[DriverConstraintNameKey] as string,
                    ConstraintViolation = classified,
                };
            }

            if (FindCheckViolation(ex) is { } check)
                return new BifrostExecutionError(CheckViolationMessage, ex)
                {
                    ErrorCode = CheckViolationCode,
                    ConstraintName = check.ConstraintName,
                    ConstraintViolation = check,
                };

            if (FindDialectForeignKeyViolation(ex) is { } foreignKey)
                return new BifrostExecutionError(ForeignKeyViolationMessage, ex)
                {
                    ErrorCode = ForeignKeyViolationCode,
                    ConstraintName = foreignKey.ConstraintName,
                    ConstraintViolation = foreignKey,
                };

            if (IsUniqueViolation(ex))
            {
                var unique = DialectUniqueViolation(ex);
                return new BifrostExecutionError(ConflictMessage, ex)
                {
                    ErrorCode = ConflictCode,
                    ConstraintName = unique.ConstraintName,
                    ConstraintViolation = unique,
                };
            }

            if (IsInvalidValue(ex))
                return new BifrostExecutionError(InvalidValueMessage, ex) { ErrorCode = InvalidValueCode };

            if (IsGeneratedValueRefused(ex))
                return new BifrostExecutionError(GeneratedIdMessage, ex) { ErrorCode = ColumnReadOnlyCode };

            if (IsPermissionDenied(ex))
                return new BifrostExecutionError(PermissionDeniedMessage, ex) { ErrorCode = PermissionDeniedCode };

            // A deadlock victim's transaction is already rolled back whole: the caller is told
            // nothing was saved and to try again, never the database's text.
            if (IsDeadlockVictim(ex))
                return new BifrostExecutionError(SaveConflictMessage, ex) { ErrorCode = SaveConflictCode };

            if (IsStatementTimeout(ex))
                return new BifrostExecutionError(StatementTimeoutMessage, ex) { ErrorCode = StatementTimeoutCode };

            var expose = Environment.GetEnvironmentVariable(ExposeDbErrorsEnvVar);
            var reveal = string.Equals(expose, "1", StringComparison.Ordinal)
                || string.Equals(expose, "true", StringComparison.OrdinalIgnoreCase);

            var message = reveal
                ? $"Database error: {ex.Message}"
                : IsMissingFullTextIndex(ex) ? MissingFullTextIndexMessage
                : "A database error occurred while processing the request.";

            return new BifrostExecutionError(message, ex) { ErrorCode = DatabaseErrorCode };
        }

        private const string MissingFullTextIndexMessage =
            "The database has no full-text index on the columns this search reads. An operator has to create one.";

        private const string SqlServerNotFullTextIndexedNumber = "7601";
        private const int MySqlNoMatchingFullTextIndexErrorCode = 1191;

        /// <summary>
        /// The engine refused a full-text predicate (<c>_search</c>) for want of an index: SQL Server
        /// error 7601, MySQL error 1191. PostgreSQL needs no index to answer, and SQLite reports a
        /// missing FTS5 table only under its general error code.
        /// </summary>
        private static bool IsMissingFullTextIndex(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DbException db
                    && (db.Data[SqlServerErrorNumberKey] is SqlServerNotFullTextIndexedNumber
                        || db.Data[MySqlServerErrorCodeKey] is MySqlNoMatchingFullTextIndexErrorCode))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The side of a PostgreSQL <c>23503</c>: its message text opens <c>update or delete on table</c>
        /// for a removed or re-keyed row still referenced and <c>insert or update on table</c> for
        /// a missing referenced row. Both report the referencing table, so only the text tells
        /// them apart; a server whose messages are not English gives null. The prefix carries
        /// identifiers only, never values.
        /// </summary>
        private static bool? PostgresForeignKeySide(DbException driver)
            => driver.Data[PostgresMessageTextKey] is not string text ? null
                : text.StartsWith("update or delete on table ", StringComparison.Ordinal) ? true
                : text.StartsWith("insert or update on table ", StringComparison.Ordinal) ? false
                : null;

        private static DatabaseConstraintViolation ViolationOf(DatabaseConstraintKind kind, DbException driver)
            => new(kind,
                driver.Data[DriverConstraintNameKey] as string,
                driver.Data[DriverSchemaNameKey] as string,
                driver.Data[DriverTableNameKey] as string);

        /// <summary>
        /// The <c>CHECK</c> violation the exception chain reports, read from each driver's code:
        /// <list type="bullet">
        /// <item>PostgreSQL: SQLSTATE <c>23514</c>; the constraint, schema and table come from the
        /// driver's fields.</item>
        /// <item>MySQL: server error 3819 <c>ER_CHECK_CONSTRAINT_VIOLATED</c> (its SQLSTATE
        /// <c>HY000</c> is shared with unrelated errors, so the number decides). MariaDB: server
        /// error 4025 <c>ER_CONSTRAINT_FAILED</c>, under the shared SQLSTATE <c>23000</c>.</item>
        /// <item>SQL Server: error 547, which a foreign-key conflict shares; only the engine's
        /// <c>CHECK constraint "name"</c> wording marks a check, so on a server whose messages are
        /// not English a check stays <c>DATABASE_ERROR</c>.</item>
        /// <item>SQLite: extended code 275 <c>SQLITE_CONSTRAINT_CHECK</c>.</item>
        /// </list>
        /// The name is parsed from the engine's message only once the code says it is the
        /// engine's check: those messages carry identifiers, never the refused values. SQL Server's
        /// names the table too; MySQL's and SQLite's name none. An unnamed SQLite check is named by its expression.
        /// </summary>
        private static DatabaseConstraintViolation? FindCheckViolation(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is not DbException db)
                    continue;
                if (db.SqlState == CheckViolationSqlState)
                    return ViolationOf(DatabaseConstraintKind.Check, db);
                string? name = null;
                string? schema = null, table = null;
                if (db.Data[MySqlServerErrorCodeKey] is MySqlCheckViolationErrorCode)
                    name = Capture(MySqlCheckName, db.Message) ?? string.Empty;
                else if (db.Data[MySqlServerErrorCodeKey] is MariaDbCheckViolationErrorCode)
                    name = Capture(MariaDbCheckName, db.Message) ?? string.Empty;
                else if (db.Data[SqlServerErrorNumberKey] is SqlServerConstraintConflictNumber)
                {
                    name = Capture(SqlServerCheckName, db.Message);
                    if (name is not null)
                        (schema, table) = SqlServerConflictTable(db.Message);
                }
                else if (SqliteExtendedErrorCode(db) is SqliteCheckExtendedCode)
                    name = Capture(SqliteCheckName, SqliteMessageText(db.Message)) ?? string.Empty;
                if (name is not null)
                    return new DatabaseConstraintViolation(
                        DatabaseConstraintKind.Check, name.Length > 0 ? name : null, schema, table);
            }
            return null;
        }

        /// <summary>
        /// The foreign-key violation the exception chain reports on an engine with no
        /// foreign-key SQLSTATE (PostgreSQL's <c>23503</c> is read by
        /// <see cref="FindIntegrityViolation"/>), read from each driver's code:
        /// <list type="bullet">
        /// <item>MySQL: server error 1451 <c>ER_ROW_IS_REFERENCED_2</c> or 1452
        /// <c>ER_NO_REFERENCED_ROW_2</c> (and their pre-5.1 forms 1217 and 1216); the SQLSTATE
        /// <c>23000</c> is shared with duplicate-key and not-null failures, so the number decides.</item>
        /// <item>SQL Server: error 547, which a <c>CHECK</c> conflict shares; the engine's
        /// <c>FOREIGN KEY constraint</c> / <c>REFERENCE constraint</c> wording (with <c>SAME TABLE</c>
        /// for a self-referencing key) marks a foreign key, so on a server whose messages are not English it stays <c>DATABASE_ERROR</c>.</item>
        /// <item>SQLite: extended code 787 <c>SQLITE_CONSTRAINT_FOREIGNKEY</c>, which names no
        /// constraint.</item>
        /// </list>
        /// SQL Server's message names one table: the child on a delete (the violation's table) or
        /// the referenced parent on a write (its referenced table). MySQL and SQLite name none.
        /// </summary>
        private static DatabaseConstraintViolation? FindDialectForeignKeyViolation(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is not DbException db)
                    continue;
                if (db.Data[MySqlServerErrorCodeKey] is MySqlRowIsReferencedErrorCode or MySqlNoReferencedRowErrorCode
                    or MySqlLegacyRowIsReferencedErrorCode or MySqlLegacyNoReferencedRowErrorCode)
                    return new DatabaseConstraintViolation(DatabaseConstraintKind.ForeignKey, Capture(MySqlForeignKeyName, db.Message), null, null)
                    {
                        RowStillReferenced = db.Data[MySqlServerErrorCodeKey] is MySqlRowIsReferencedErrorCode or MySqlLegacyRowIsReferencedErrorCode,
                    };
                if (db.Data[SqlServerErrorNumberKey] is SqlServerConstraintConflictNumber
                    && SqlServerForeignKeyName.Match(db.Message) is { Success: true } sqlServerKey)
                {
                    // The table the message names is the child for REFERENCE (a delete of a
                    // referenced row) and the referenced parent for FOREIGN KEY (a write naming
                    // a missing one).
                    var (schema, table) = SqlServerConflictTable(db.Message);
                    var name = sqlServerKey.Groups["name"].Value;
                    return sqlServerKey.Groups["kind"].Value.EndsWith("REFERENCE", StringComparison.Ordinal)
                        ? new DatabaseConstraintViolation(DatabaseConstraintKind.ForeignKey, name, schema, table) { RowStillReferenced = true }
                        : new DatabaseConstraintViolation(DatabaseConstraintKind.ForeignKey, name, null, null)
                        {
                            ReferencedTableSchema = schema,
                            ReferencedTableName = table,
                            RowStillReferenced = false,
                        };
                }
                if (SqliteExtendedErrorCode(db) is SqliteForeignKeyExtendedCode)
                    return new DatabaseConstraintViolation(DatabaseConstraintKind.ForeignKey, null, null, null);
            }
            return null;
        }

        /// <summary>MySQL 1451/1452: <c>… a foreign key constraint fails (`db`.`t`, CONSTRAINT `name` FOREIGN KEY …</c>.</summary>
        private static readonly Regex MySqlForeignKeyName =
            new(@"CONSTRAINT `(?<name>[^`]+)` FOREIGN KEY", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>
        /// SQL Server 547: <c>The DELETE statement conflicted with the REFERENCE constraint "name". …</c>
        /// A self-referencing key says <c>FOREIGN KEY SAME TABLE constraint</c> on a write naming a
        /// missing row and <c>SAME TABLE REFERENCE constraint</c> on a delete of a referenced one.
        /// </summary>
        private static readonly Regex SqlServerForeignKeyName =
            new(@"\b(?<kind>FOREIGN KEY(?: SAME TABLE)?|(?:SAME TABLE )?REFERENCE) constraint ""(?<name>[^""]+)""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>SQL Server 547: <c>… The conflict occurred in database "db", table "schema.table", column 'c'.</c></summary>
        private static readonly Regex SqlServerConflictTableName =
            new(@"The conflict occurred in database ""[^""]*"", table ""(?<schema>[^"".]+)\.(?<table>[^""]+)""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        private static (string? Schema, string? Table) SqlServerConflictTable(string message)
        {
            var match = SqlServerConflictTableName.Match(message);
            return match.Success ? (match.Groups["schema"].Value, match.Groups["table"].Value) : (null, null);
        }

        /// <summary>
        /// The names a SQL Server, MySQL or SQLite unique violation carries, parsed from the engine's
        /// message once its code said it is one (<see cref="IsUniqueViolationCode"/>). Only the
        /// identifier parts are kept; the duplicate value each message also quotes never is.
        /// <list type="bullet">
        /// <item>SQL Server 2627: <c>Violation of UNIQUE KEY constraint 'name'. Cannot insert duplicate
        /// key in object 'schema.table'. …</c>; 2601: <c>Cannot insert duplicate key row in object
        /// 'schema.table' with unique index 'name'. …</c></item>
        /// <item>MySQL 1062: <c>Duplicate entry '…' for key 'table.name'</c> (8.0.19 and later; earlier
        /// servers give the key name alone), read from the end so a value cannot forge it.</item>
        /// <item>SQLite 2067/1555: <c>UNIQUE constraint failed: table.a, table.b</c>, which names the
        /// columns, not the constraint.</item>
        /// </list>
        /// A message in another language, or a shape not listed, leaves the names null.
        /// </summary>
        private static DatabaseConstraintViolation DialectUniqueViolation(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is not DbException db || !IsUniqueViolationCode(db))
                    continue;
                if (db.Data[SqlServerErrorNumberKey] is SqlServerUniqueConstraintNumber or SqlServerUniqueIndexNumber)
                {
                    var match = SqlServerUniqueConstraint.Match(db.Message);
                    if (!match.Success)
                        match = SqlServerUniqueIndex.Match(db.Message);
                    if (match.Success)
                        return new DatabaseConstraintViolation(DatabaseConstraintKind.Unique,
                            match.Groups["name"].Value, match.Groups["schema"].Value, match.Groups["table"].Value);
                }
                else if (db.Data[MySqlServerErrorCodeKey] is MySqlDuplicateKeyErrorCode
                         && MySqlDuplicateKey.Match(db.Message) is { Success: true } key)
                {
                    var qualified = key.Groups["key"].Value;
                    var dot = qualified.LastIndexOf('.');
                    return dot > 0
                        ? new DatabaseConstraintViolation(DatabaseConstraintKind.Unique, qualified[(dot + 1)..], null, qualified[..dot])
                        : new DatabaseConstraintViolation(DatabaseConstraintKind.Unique, qualified, null, null);
                }
                else if (SqliteExtendedErrorCode(db) is SqliteUniqueExtendedCode or SqlitePrimaryKeyExtendedCode
                         && SqliteUniqueColumns.Match(SqliteMessageText(db.Message)) is { Success: true } failed)
                {
                    string? table = null;
                    var columns = new List<string>();
                    foreach (var part in failed.Groups["columns"].Value.Split(", "))
                    {
                        var dot = part.IndexOf('.');
                        if (dot <= 0)
                            return new DatabaseConstraintViolation(DatabaseConstraintKind.Unique, null, null, null);
                        table ??= part[..dot];
                        columns.Add(part[(dot + 1)..]);
                    }
                    return new DatabaseConstraintViolation(DatabaseConstraintKind.Unique, null, null, table) { ColumnNames = columns };
                }
                break;
            }
            return new DatabaseConstraintViolation(DatabaseConstraintKind.Unique, null, null, null);
        }

        private static readonly Regex SqlServerUniqueConstraint =
            new(@"^Violation of (?:UNIQUE KEY|PRIMARY KEY) constraint '(?<name>[^']+)'\. Cannot insert duplicate key in object '(?<schema>[^'.]+)\.(?<table>[^']+)'\.", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        private static readonly Regex SqlServerUniqueIndex =
            new(@"^Cannot insert duplicate key row in object '(?<schema>[^'.]+)\.(?<table>[^']+)' with unique index '(?<name>[^']+)'\.", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        private static readonly Regex MySqlDuplicateKey =
            new(@" for key '(?<key>[^']+)'$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        private static readonly Regex SqliteUniqueColumns =
            new(@"^UNIQUE constraint failed: (?<columns>[^']+)$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>MySQL 1451 <c>ER_ROW_IS_REFERENCED_2</c>: a delete or update of a referenced row.</summary>
        private const int MySqlRowIsReferencedErrorCode = 1451;

        /// <summary>MySQL 1452 <c>ER_NO_REFERENCED_ROW_2</c>: a reference to a row that does not exist.</summary>
        private const int MySqlNoReferencedRowErrorCode = 1452;

        /// <summary>MySQL 1217 <c>ER_ROW_IS_REFERENCED</c>, the pre-5.1 form of 1451.</summary>
        private const int MySqlLegacyRowIsReferencedErrorCode = 1217;

        /// <summary>MySQL 1216 <c>ER_NO_REFERENCED_ROW</c>, the pre-5.1 form of 1452.</summary>
        private const int MySqlLegacyNoReferencedRowErrorCode = 1216;

        /// <summary>SQLite <c>SQLITE_CONSTRAINT_FOREIGNKEY</c>.</summary>
        private const int SqliteForeignKeyExtendedCode = 787;

        private static string? Capture(Regex pattern, string text)
        {
            var match = pattern.Match(text);
            return match.Success ? match.Groups["name"].Value : null;
        }

        /// <summary>MySQL 3819: <c>Check constraint 'name' is violated.</c></summary>
        private static readonly Regex MySqlCheckName =
            new(@"^Check constraint '(?<name>[^']+)' is violated", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>MariaDB 4025: <c>CONSTRAINT `name` failed for `db`.`table`</c>.</summary>
        private static readonly Regex MariaDbCheckName =
            new(@"^CONSTRAINT `(?<name>[^`]+)` failed for", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>SQL Server 547: <c>The INSERT statement conflicted with the CHECK constraint "name". …</c></summary>
        private static readonly Regex SqlServerCheckName =
            new(@"\bCHECK constraint ""(?<name>[^""]+)""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>SQLite 275, unwrapped: <c>CHECK constraint failed: name</c>.</summary>
        private static readonly Regex SqliteCheckName =
            new(@"^CHECK constraint failed: (?<name>.+)$", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>Microsoft.Data.Sqlite's wrapper around the engine's text: <c>SQLite Error 19: 'text'.</c></summary>
        private static readonly Regex SqliteMessageWrapper =
            new(@"^SQLite Error \d+: '(?<text>.*)'\.$", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        /// <summary>The engine's own text inside Microsoft.Data.Sqlite's message wrapper, or the message unchanged.</summary>
        private static string SqliteMessageText(string message)
        {
            var match = SqliteMessageWrapper.Match(message);
            return match.Success ? match.Groups["text"].Value : message;
        }

        /// <summary>
        /// The answer for a database error whose code is in <paramref name="listedCodes"/> (the
        /// model's <c>db-error-passthrough</c> list), or null when the first driver error in the
        /// exception chain has no listed code. A listed code matches the driver error's SQLSTATE
        /// (PostgreSQL <c>P0001</c>, MySQL <c>45000</c>) or its dialect error number (SQL Server's
        /// error number, MySQL's server error code, SQLite's extended result code), compared
        /// case-insensitively. The answer is <see cref="ValidationFailedCode"/> with the message
        /// the SQL wrote, verbatim: PostgreSQL's message text without the SQLSTATE prefix or
        /// <c>DETAIL</c>, SQL Server's first error, SQLite's text without the driver's wrapper.
        /// PostgreSQL's <c>RAISE ... USING CONSTRAINT</c> name becomes
        /// <see cref="ConstraintName"/>. Only a listed code is ever answered this way, so a
        /// driver or engine message reaches the client only when the model opts its code in.
        /// A deadlock victim (<see cref="IsDeadlockVictim"/>) is never answered this way, listed or
        /// not: it stays <see cref="SaveConflictCode"/>, and no batch replays its rows to name one.
        /// </summary>
        public static BifrostExecutionError? FromListedDatabaseError(Exception ex, IReadOnlyCollection<string> listedCodes)
        {
            if (listedCodes.Count == 0 || IsDeadlockVictim(ex))
                return null;
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is not DbException db)
                    continue;
                var listed = (db.SqlState is { } sqlState && listedCodes.Contains(sqlState, StringComparer.OrdinalIgnoreCase))
                    || (DialectErrorNumber(db) is { } number && listedCodes.Contains(number, StringComparer.OrdinalIgnoreCase));
                if (!listed)
                    return null;
                return new BifrostExecutionError(VerbatimMessage(db), ex)
                {
                    ErrorCode = ValidationFailedCode,
                    ConstraintName = db.Data[DriverConstraintNameKey] is string { Length: > 0 } constraint ? constraint : null,
                };
            }
            return null;
        }

        /// <summary>The driver error's dialect error number as text: SQL Server's, MySQL's or SQLite's extended code.</summary>
        private static string? DialectErrorNumber(DbException db)
        {
            if (db.Data[SqlServerErrorNumberKey] is string sqlServer)
                return sqlServer;
            if (db.Data[MySqlServerErrorCodeKey] is int mySql)
                return mySql.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return SqliteExtendedErrorCode(db)?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>The message the SQL wrote, without the driver's decoration.</summary>
        private static string VerbatimMessage(DbException db)
        {
            // Npgsql: Message is "P0001: text" plus any DETAIL; MessageText is the text alone.
            if (db.Data[PostgresMessageTextKey] is string { Length: > 0 } postgres)
                return postgres;
            var type = db.GetType();
            if (type.FullName == SqliteExceptionTypeName)
                return SqliteMessageText(db.Message);
            // SqlClient joins every error of the batch ("…\nThe statement has been terminated.").
            if (type.GetProperty(SqlServerErrorsProperty)?.GetValue(db) is System.Collections.IEnumerable errors)
            {
                foreach (var first in errors)
                {
                    if (first?.GetType().GetProperty(SqlServerErrorMessageProperty)?.GetValue(first) is string text)
                        return text;
                    break;
                }
            }
            return db.Message;
        }

        /// <summary>The <see cref="Exception.Data"/> key under which Npgsql carries the message text alone.</summary>
        private const string PostgresMessageTextKey = "MessageText";

        private const string SqlServerErrorsProperty = "Errors";
        private const string SqlServerErrorMessageProperty = "Message";

        /// <summary>MySQL error 3819 <c>ER_CHECK_CONSTRAINT_VIOLATED</c>.</summary>
        private const int MySqlCheckViolationErrorCode = 3819;

        /// <summary>
        /// MariaDB error 4025 <c>ER_CONSTRAINT_FAILED</c>, its own number for a check (MariaDB
        /// never raises 3819), under the SQLSTATE <c>23000</c> it shares with other integrity errors.
        /// </summary>
        private const int MariaDbCheckViolationErrorCode = 4025;

        /// <summary>SQL Server error 547: a statement conflicted with a FOREIGN KEY or CHECK constraint.</summary>
        private const string SqlServerConstraintConflictNumber = "547";

        /// <summary>SQLite <c>SQLITE_CONSTRAINT_CHECK</c>.</summary>
        private const int SqliteCheckExtendedCode = 275;

        /// <summary>
        /// Creates a query validation error.
        /// </summary>
        public static BifrostExecutionError QueryError(string details, string? queryPath = null)
        {
            return new BifrostExecutionError($"Query error: {details}")
            {
                ErrorPath = queryPath != null ? new[] { queryPath } : null,
                ErrorCode = QueryErrorCode,
            };
        }
    }
}
