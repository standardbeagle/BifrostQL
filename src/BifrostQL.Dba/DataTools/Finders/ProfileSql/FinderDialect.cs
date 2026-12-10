using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Dba.DataTools.Finders.ProfileSql;

/// <summary>
/// The few SQL spellings the finders need that differ per engine. Everything else (quoting,
/// table references, the ORDER BY + window) is the engine's <see cref="ISqlDialect"/>. Every
/// member returns constant text around expressions the caller built from quoted model names.
/// </summary>
public abstract class FinderDialect
{
    protected FinderDialect(BifrostDbProvider engine, ISqlDialect sql)
    {
        Engine = engine;
        Sql = sql;
    }

    public BifrostDbProvider Engine { get; }

    public ISqlDialect Sql { get; }

    public virtual string CountAll => "COUNT(*)";

    public virtual string Count(string expr) => $"COUNT({expr})";

    public virtual string CountDistinct(string expr) => $"COUNT(DISTINCT {expr})";

    /// <summary>The expression as a double-precision float.</summary>
    public abstract string Float(string expr);

    /// <summary>The largest whole number not above a non-negative <paramref name="expr"/>.</summary>
    public virtual string Floor(string expr) => $"FLOOR({expr})";

    /// <summary>The length of a text value in characters.</summary>
    public abstract string TextLength(string expr);

    /// <summary>The length of a binary value in bytes.</summary>
    public abstract string ByteLength(string expr);

    public virtual string Trim(string expr) => $"TRIM({expr})";

    /// <summary>The database's current time, comparable to its date and time columns.</summary>
    public abstract string Now { get; }

    /// <summary>The first day after the Unix epoch (values before it read as epoch-zero sentinels).</summary>
    public virtual string AfterEpoch => "'1970-01-02'";

    /// <summary>
    /// A sampled source of about <paramref name="percent"/> percent of <paramref name="table"/>'s
    /// pages, aliased <paramref name="alias"/>; null when the engine samples by taking the first rows by key.
    /// </summary>
    public virtual string? TableSample(string table, int percent, string alias) => null;

    /// <summary>A boolean column's value as 0/1, so it can be grouped and counted on every engine.</summary>
    public virtual string BoolAsInt(string expr) => $"CASE WHEN {expr} THEN 1 WHEN NOT {expr} THEN 0 END";

    /// <summary>The trusted (enforced) foreign keys of the current database: schema, table, constraint name. Null: none are enforced.</summary>
    public abstract string? TrustedForeignKeys { get; }
}

public sealed class SqlServerFinderDialect(ISqlDialect sql) : FinderDialect(BifrostDbProvider.SqlServer, sql)
{
    public override string CountAll => "COUNT_BIG(*)";
    public override string Count(string expr) => $"COUNT_BIG({expr})";
    public override string CountDistinct(string expr) => $"COUNT_BIG(DISTINCT {expr})";
    public override string Float(string expr) => $"CAST({expr} AS float)";
    public override string TextLength(string expr) => $"LEN({expr})";
    public override string ByteLength(string expr) => $"DATALENGTH({expr})";
    public override string Trim(string expr) => $"LTRIM(RTRIM({expr}))";
    public override string Now => "SYSDATETIME()";
    public override string AfterEpoch => "'19700102'";
    public override string BoolAsInt(string expr) => $"CAST({expr} AS int)";

    public override string? TableSample(string table, int percent, string alias) =>
        $"(SELECT * FROM {table} TABLESAMPLE SYSTEM ({percent} PERCENT)) {alias}";

    public override string? TrustedForeignKeys => """
        SELECT SCHEMA_NAME(t.schema_id), t.name, fk.name
        FROM sys.foreign_keys fk JOIN sys.tables t ON t.object_id = fk.parent_object_id
        WHERE fk.is_not_trusted = 0 AND fk.is_disabled = 0
        """;
}

public sealed class PostgresFinderDialect(ISqlDialect sql) : FinderDialect(BifrostDbProvider.PostgreSql, sql)
{
    public override string Float(string expr) => $"CAST({expr} AS double precision)";
    public override string TextLength(string expr) => $"char_length(CAST({expr} AS text))";
    public override string ByteLength(string expr) => $"octet_length({expr})";
    public override string Now => "now()";
    public override string AfterEpoch => "DATE '1970-01-02'";
    public override string BoolAsInt(string expr) => $"CAST({expr} AS int)";

    public override string? TableSample(string table, int percent, string alias) =>
        $"(SELECT * FROM {table} TABLESAMPLE SYSTEM ({percent})) {alias}";

    public override string? TrustedForeignKeys => """
        SELECT n.nspname::text, c.relname::text, con.conname::text
        FROM pg_constraint con
        JOIN pg_class c ON c.oid = con.conrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE con.contype = 'f' AND con.convalidated
        """;
}

public sealed class MySqlFinderDialect(ISqlDialect sql) : FinderDialect(BifrostDbProvider.MySql, sql)
{
    public override string Float(string expr) => $"CAST({expr} AS DOUBLE)";
    public override string TextLength(string expr) => $"CHAR_LENGTH({expr})";
    public override string ByteLength(string expr) => $"LENGTH({expr})";
    public override string Now => "NOW()";
    public override string BoolAsInt(string expr) => $"CAST({expr} AS SIGNED)";

    // InnoDB checks every declared foreign key (unless a load turned foreign_key_checks off).
    public override string? TrustedForeignKeys => """
        SELECT CONSTRAINT_SCHEMA, TABLE_NAME, CONSTRAINT_NAME
        FROM information_schema.REFERENTIAL_CONSTRAINTS
        WHERE CONSTRAINT_SCHEMA = DATABASE()
        """;
}

public sealed class SqliteFinderDialect(ISqlDialect sql) : FinderDialect(BifrostDbProvider.Sqlite, sql)
{
    public override string Float(string expr) => $"CAST({expr} AS REAL)";
    public override string Floor(string expr) => $"CAST({expr} AS INTEGER)";
    public override string TextLength(string expr) => $"length({expr})";
    public override string ByteLength(string expr) => $"length(CAST({expr} AS BLOB))";
    public override string Now => "datetime('now')";
    public override string BoolAsInt(string expr) => $"CAST({expr} AS INTEGER)";

    // SQLite checks foreign keys only on connections that turn PRAGMA foreign_keys on, so a
    // declared key proves nothing about the rows already stored: every link is scanned.
    public override string? TrustedForeignKeys => null;
}
