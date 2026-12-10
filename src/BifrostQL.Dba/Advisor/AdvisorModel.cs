using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Advisor;

// The index advisor's engine-neutral model (spec 2f). Each engine's AdvisorCatalog reads its
// catalog into these records; everything after that (access patterns, candidates, the covering
// consolidation, scoring, naming, limits) is pure and engine-independent, so it is unit-tested
// without a database. Names here are catalog-returned names only: the advisor never puts client
// text into SQL, and DDL re-reads them from the catalog at preview time.

/// <summary>A column of a table, as the catalog describes it.</summary>
/// <param name="AvgBytes">Typical stored width (PG <c>pg_stats.avg_width</c>, else estimated from the type).</param>
/// <param name="MaxBytes">The declared maximum width, for the engines' key-size limits; null = unbounded (LOB).</param>
/// <param name="Distinct">Estimated distinct values (statistics), null when unknown.</param>
/// <param name="KeyEligible">May be an index key column on this engine (no LOB / spatial / xml key).</param>
/// <param name="IndexEligible">May be in an index at all (SQL Server text/ntext/image, MySQL TEXT/BLOB without a prefix: no).</param>
public sealed record AdvisorColumn(
    string Name,
    int Ordinal,
    string TypeName,
    int AvgBytes,
    int? MaxBytes,
    double? Distinct,
    bool KeyEligible = true,
    bool IndexEligible = true);

/// <summary>An index that exists. <paramref name="Keys"/> in key order; includes are INCLUDE columns (SQL Server/PG).</summary>
public sealed record AdvisorIndex(
    DbaNodeRef Ref,
    string Name,
    IReadOnlyList<DbaIndexKeyColumn> Keys,
    IReadOnlyList<string> Includes,
    bool Unique,
    bool Primary,
    bool Clustered,
    bool HasFilter,
    bool Disabled = false,
    long? SizeBytes = null,
    bool Invalid = false,
    bool BacksConstraint = false);

/// <summary>
/// A table as the advisor sees it. <paramref name="ImplicitColumns"/> are the columns every
/// secondary index carries anyway (SQL Server's clustering key, InnoDB's primary key, SQLite's
/// rowid alias): they never need to be included, and MySQL/SQLite drop them from the key list.
/// </summary>
public sealed record AdvisorTable(
    DbaNodeRef Ref,
    string Schema,
    string Name,
    long Rows,
    long? TableBytes,
    IReadOnlyList<AdvisorColumn> Columns,
    IReadOnlyList<AdvisorIndex> Indexes,
    IReadOnlyList<string> ImplicitColumns)
{
    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : Schema + "." + Name;

    public AdvisorColumn? Column(string name) =>
        Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
        ?? Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Bytes of an average row (columns' typical widths plus a small header).</summary>
    public int RowBytes => Math.Max(16, Columns.Sum(c => c.AvgBytes) + 12);

    /// <summary>Data pages of 8 KiB the table occupies (catalog size when known).</summary>
    public double Pages => TableBytes is > 0 ? TableBytes.Value / 8192d : Math.Max(1, Rows * (double)RowBytes / 8192d);
}

/// <summary>
/// How one statement family reads one table (spec 2f level 2): the columns it filters with
/// equality (the key prefix), at most a few range columns, the columns it orders or groups by,
/// and every column it touches (what a covering index must hold). Writes counts the family's
/// executions that modify the table (they pay for every index on it).
/// </summary>
public sealed record AccessPattern(
    AdvisorTable Table,
    IReadOnlyList<string> Equality,
    IReadOnlyList<string> Range,
    IReadOnlyList<DbaIndexKeyColumn> Order,
    IReadOnlySet<string> Referenced,
    bool SelectsAll,
    double Executions,
    string Fingerprint,
    string Basis,
    double? CostBefore = null,
    bool IsWrite = false,
    double? RowsExaminedPerRun = null,
    bool NoIndexUsed = false);

/// <summary>
/// An index the advisor proposes, before it becomes a <see cref="DbaIndexSuggestion"/>. The first
/// <paramref name="EqualityCount"/> keys are equality columns (their order is free); the rest are
/// the range or sort columns, whose position matters. <paramref name="Patterns"/> are the statement
/// families it serves: benefit is always recomputed from them, so a merge never double counts.
/// </summary>
public sealed record IndexCandidate(
    AdvisorTable Table,
    IReadOnlyList<DbaIndexKeyColumn> Keys,
    int EqualityCount,
    IReadOnlyList<string> Includes,
    IReadOnlyList<AccessPattern> Patterns,
    string Basis,
    IReadOnlyList<string> Rationale,
    bool KeyOnly = false);
