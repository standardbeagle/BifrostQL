namespace BifrostQL.Core.Resolvers
{
    /// <summary>The kind of database constraint a write broke, read from the driver's SQLSTATE.</summary>
    public enum DatabaseConstraintKind
    {
        /// <summary>A unique or primary-key constraint (SQLSTATE <c>23505</c>, or a driver's duplicate-key code).</summary>
        Unique,

        /// <summary>A foreign-key constraint (SQLSTATE <c>23503</c>).</summary>
        ForeignKey,

        /// <summary>A <c>CHECK</c> constraint (SQLSTATE <c>23514</c>, SQL Server 547 on a check, MySQL 3819, MariaDB 4025, SQLite <c>SQLITE_CONSTRAINT_CHECK</c>).</summary>
        Check,

        /// <summary>An exclusion constraint (SQLSTATE <c>23P01</c>).</summary>
        Exclusion,
    }

    /// <summary>
    /// A constraint violation as an <see cref="IDatabaseErrorMapper"/> sees it: the kind, and the
    /// constraint's and table's names where the driver reports them. PostgreSQL reports every kind
    /// with both names. SQL Server reports a check and a unique violation with both, and a foreign
    /// key with the constraint's name and one table (see <see cref="ReferencedTableName"/>). MySQL
    /// reports a unique violation with the key's and table's names (8.0.19 and later) and a check
    /// violation with the constraint's name only. SQLite reports a unique violation with the table
    /// and its columns (<see cref="ColumnNames"/>) and a check violation with the constraint's
    /// name only. Never the statement or the refused values.
    /// </summary>
    public sealed record DatabaseConstraintViolation(
        DatabaseConstraintKind Kind,
        string? ConstraintName,
        string? TableSchema,
        string? TableName)
    {
        /// <summary>
        /// The schema of <see cref="ReferencedTableName"/>, where the driver names it.
        /// </summary>
        public string? ReferencedTableSchema { get; init; }

        /// <summary>
        /// For a foreign key, the referenced (parent) table when the driver names it in place of
        /// the constrained table: SQL Server's message for a write naming a missing parent names
        /// only the parent, so <see cref="TableName"/> is null there. Null otherwise.
        /// </summary>
        public string? ReferencedTableName { get; init; }

        /// <summary>
        /// The constrained columns' database names, where the driver names the columns instead of
        /// the constraint: SQLite's unique violation (<c>UNIQUE constraint failed: t.a, t.b</c>).
        /// Null otherwise.
        /// </summary>
        public IReadOnlyList<string>? ColumnNames { get; init; }

        /// <summary>
        /// For a foreign key, which side the refused write was on, where the driver says: true when
        /// it deleted or re-keyed a row other rows still reference (PostgreSQL's
        /// <c>update or delete on table</c>, MySQL 1451/1217, SQL Server's <c>REFERENCE</c>
        /// conflict), false when it named a referenced row that does not exist (PostgreSQL's
        /// <c>insert or update on table</c>, MySQL 1452/1216, SQL Server's <c>FOREIGN KEY</c>
        /// conflict). Null for SQLite, a PostgreSQL server whose messages are not English, and
        /// every other kind.
        /// </summary>
        public bool? RowStillReferenced { get; init; }
    }

    /// <summary>
    /// A host's answer to a constraint violation, registered with
    /// <c>AddBifrostDatabaseErrorMapper&lt;T&gt;</c>. BifrostQL asks it when a GraphQL field (a
    /// generated write, a <c>_batch</c>, a tree write or a server operation) fails on a constraint,
    /// and raises the error it returns in place of its own answer (<c>CONFLICT</c>,
    /// <c>FOREIGN_KEY_VIOLATION</c>, <c>EXCLUSION_VIOLATION</c> or <c>CHECK_VIOLATION</c>). A
    /// mapper is asked before the model's <c>db-error-passthrough</c> list. Return null to keep BifrostQL's answer. Mappers are asked in registration order and
    /// the first non-null answer wins. The returned error's message and code reach the client
    /// verbatim, so they must carry no value the caller sent.
    /// </summary>
    public interface IDatabaseErrorMapper
    {
        BifrostExecutionError? Map(DatabaseConstraintViolation violation);
    }
}
