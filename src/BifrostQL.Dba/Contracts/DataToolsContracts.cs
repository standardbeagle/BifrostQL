namespace BifrostQL.Dba.Contracts;

// The data-tools kinds of the Performance pane (spec slice G): column search, the raw-vs-API
// view diff and the data-issue finders (orphans, duplicates, column profile). Same rules as the
// rest of the contract: camelCase, every field present (null, never absent), additive only.
// Cell values are strings, numbers, booleans or null; binary values travel as a length text.

// ---- requests ---------------------------------------------------------------------------

/// <summary>A column-name search over the current database's catalog (G1).</summary>
public sealed record DbaColumnSearchRequest(
    string Term,
    string Match,
    IReadOnlySet<string> TypeFamilies,
    string? Schema,
    bool IncludeHidden,
    int Limit)
{
    public static readonly IReadOnlyList<string> Matches = ["contains", "prefix", "exact"];
    public static readonly IReadOnlyList<string> Families = ["text", "number", "date", "binary", "bool", "json", "uuid", "other"];
    public const int MaxTermLength = 128;
    public const int DefaultLimit = 200;
    public const int MaxLimit = 500;
}

/// <summary>
/// One table's rows as the database holds them beside the same window as the API serves it
/// (G2). <see cref="Profile"/> null is the profile the Data pane runs under (the default).
/// </summary>
public sealed record DbaViewDiffRequest(string Schema, string Table, string? Profile, int Limit, int Offset)
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;
}

/// <summary>Values of a link's child key that no parent row has (G4).</summary>
public sealed record DbaFindOrphansRequest(string Schema, string? Table, string Include, bool IncludeEnforced, int Limit)
{
    public static readonly IReadOnlyList<string> Includes = ["constraints", "inferred", "both"];
    public const int DefaultLimit = 50;
    public const int MaxLimit = 500;
}

/// <summary>Groups of rows sharing the same values in 1 to 8 columns (G4).</summary>
public sealed record DbaFindDuplicatesRequest(string Schema, string Table, IReadOnlyList<string> Columns, bool NullsEqual, int Limit)
{
    public const int MaxColumns = 8;
    public const int DefaultLimit = 50;
    public const int MaxLimit = 500;
    /// <summary>Sample keys listed per group.</summary>
    public const int SampleKeys = 5;
}

/// <summary>Per-column statistics of one table (G4). <see cref="Columns"/> null profiles every column.</summary>
public sealed record DbaProfileColumnsRequest(string Schema, string Table, IReadOnlyList<string>? Columns, string Sample, int Limit)
{
    public static readonly IReadOnlyList<string> Samples = ["auto", "full"];
    /// <summary>The most columns one call profiles.</summary>
    public const int DefaultLimit = 40;
    public const int MaxLimit = 200;
    /// <summary>Above this many rows, <c>auto</c> profiles a sample.</summary>
    public const long SampleAbove = 1_000_000;
    /// <summary>The rows a MySQL/SQLite sample reads (the first ones by key).</summary>
    public const int SampleRows = 100_000;
    public const int TopValues = 10;
    public const int HistogramBins = 20;
}

// ---- dba-column-search ------------------------------------------------------------------

/// <summary>A column of another table, as a foreign key points at it.</summary>
public sealed record DbaColumnRef(string Schema, string Table, string Column);

/// <summary>
/// One column whose name matched. <paramref name="InModel"/>: the loaded API model has the
/// table; <paramref name="HiddenInApi"/>: the API hides the table or the column;
/// <paramref name="Label"/>: the column's <c>label</c> metadata.
/// </summary>
public sealed record DbaColumnHit(
    string Schema,
    string Table,
    string Column,
    string DataType,
    string Family,
    bool Nullable,
    bool IsPk,
    DbaColumnRef? FkTo,
    bool InModel,
    bool HiddenInApi,
    string? Label,
    string? GraphQlTable,
    bool IsView);

public sealed record DbaColumnSearchResult(IReadOnlyList<DbaColumnHit> Rows, bool Truncated);

// ---- dba-view-diff ----------------------------------------------------------------------

/// <summary>How the API names a raw column (null when the API does not serve it).</summary>
public sealed record DbaViewDiffApiColumn(string GraphQlName, string? Label);

/// <summary>
/// A raw column. <paramref name="Reason"/>: <c>hidden</c> (the API does not serve it),
/// <c>renamed</c> (served under another name), <c>label</c> (shown under a label), or null.
/// </summary>
public sealed record DbaViewDiffColumn(string Name, string DataType, bool IsKey, DbaViewDiffApiColumn? Api, string? Reason);

/// <summary>
/// One row of the window. <paramref name="Reason"/> says why a raw row is missing from the API
/// (<c>soft-deleted</c>, <c>tenant-filter</c>, <c>policy-filter</c>, <c>unknown</c>);
/// <paramref name="DiffCells"/> names the raw columns whose API value differs.
/// </summary>
public sealed record DbaViewDiffRow(
    string Key,
    bool InRaw,
    bool InApi,
    string? Reason,
    IReadOnlyList<string> DiffCells,
    IReadOnlyDictionary<string, object?> Raw,
    IReadOnlyDictionary<string, object?>? Api);

/// <summary>The two sides' texts.</summary>
public sealed record DbaViewDiffTexts(string Raw, string Api);

/// <summary>A metadata rule on the table and what it does to the API's view (<paramref name="Key"/> is a <c>MetadataKeys</c> constant).</summary>
public sealed record DbaAppliedRule(string Key, string Value, string Effect);

public sealed record DbaViewDiff(
    DbaTableName Table,
    string Profile,
    IReadOnlyList<DbaViewDiffColumn> Columns,
    IReadOnlyList<DbaViewDiffRow> Rows,
    DbaViewDiffTexts GraphQl,
    DbaViewDiffTexts Sql,
    IReadOnlyList<DbaAppliedRule> AppliedRules,
    string? ApiRefusal,
    bool Truncated);

// ---- dba-find-orphans -------------------------------------------------------------------

/// <summary>One child key value no parent row has, and how many child rows carry it. Composite keys list every part.</summary>
public sealed record DbaOrphanValue(IReadOnlyList<object?> Values, long Count);

/// <summary>
/// One link and its orphans. <paramref name="Source"/>: <c>constraint</c> (a declared foreign
/// key) or <c>inferred</c> (a naming-convention link). <paramref name="Skipped"/> says why the
/// link was not scanned (an enforced constraint), with no values.
/// </summary>
public sealed record DbaOrphanLink(
    DbaTableName Child,
    DbaTableName Parent,
    IReadOnlyList<string> ChildColumns,
    IReadOnlyList<string> ParentColumns,
    string Source,
    bool Enforced,
    string? Skipped,
    IReadOnlyList<DbaOrphanValue> OrphanValues,
    long OrphanRows,
    long DistinctValues,
    bool Truncated);

public sealed record DbaOrphans(IReadOnlyList<DbaOrphanLink> Links, int LinksChecked);

// ---- dba-find-duplicates ----------------------------------------------------------------

/// <summary>One group of rows sharing values: the values, the rows, and up to five of their keys.</summary>
public sealed record DbaDuplicateGroup(IReadOnlyList<object?> Values, long Count, IReadOnlyList<string> SampleKeys);

public sealed record DbaDuplicates(
    DbaTableName Table,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<DbaDuplicateGroup> Groups,
    long TotalGroups,
    long TotalRows,
    bool Truncated);

// ---- dba-profile-columns ----------------------------------------------------------------

public sealed record DbaTopValue(object? Value, long Count);

/// <summary>
/// One column's statistics. Every value an engine or a type cannot give is null:
/// numeric columns carry mean to outliers and the histogram, text columns lengths, blanks and
/// top values, date columns future and placeholder counts (EpochZeroCount: dates on or before
/// 1970-01-01, so 0001-01-01 and 1900-01-01 sentinels count too), binary columns lengths.
/// </summary>
public sealed record DbaColumnProfile(
    string Column,
    string DataType,
    string Family,
    long Rows,
    long Nulls,
    long? Distinct,
    bool DistinctApprox,
    object? Min,
    object? Max,
    double? Mean,
    double? Stddev,
    double? P25,
    double? P50,
    double? P75,
    long? Outliers,
    double? MinLength,
    double? AvgLength,
    double? MaxLength,
    long? Blanks,
    long? FutureCount,
    long? EpochZeroCount,
    IReadOnlyList<DbaTopValue> TopValues,
    IReadOnlyList<long> Histogram,
    string? Note);

/// <summary>A table's profile; <paramref name="Sampled"/> labels every figure as drawn from a sample.</summary>
public sealed record DbaTableProfile(
    DbaTableName Table,
    long Rows,
    bool Sampled,
    string? SampleNote,
    IReadOnlyList<DbaColumnProfile> Columns,
    bool Truncated);
