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
/// One term of a whole-database search clause. <paramref name="Field"/> says what it is matched
/// against: <c>any</c> (an object's name, definition, comment or detail, and row data),
/// <c>content</c> (row data only), or an object kind (<c>table</c>, <c>column</c>, <c>fk</c> …:
/// that kind's name or detail). <paramref name="Mode"/> is <c>contains</c>, <c>prefix</c> or <c>exact</c>.
/// </summary>
public sealed record DbaSearchAtom(string Field, string Text, string Mode);

/// <summary>Terms of which at least one must match (<c>a OR b</c>); a negated clause must match none of them.</summary>
public sealed record DbaSearchClause(bool Negated, IReadOnlyList<DbaSearchAtom> AnyOf);

/// <summary>
/// The whole-database search (the desktop UI's search box, parsed client-side into this form).
/// Every clause must hold (AND). <see cref="Kinds"/>, <see cref="Schemas"/>, <see cref="Tables"/>
/// (<c>in:</c>) and <see cref="Types"/> (data type family or type name) narrow the match set, and
/// their <c>Exclude*</c> twins take from it. <see cref="Content"/> false skips row data.
/// </summary>
public sealed record DbaSearchRequest(
    IReadOnlyList<DbaSearchClause> Clauses,
    IReadOnlySet<string> Kinds,
    IReadOnlySet<string> ExcludeKinds,
    IReadOnlyList<string> Schemas,
    IReadOnlyList<string> ExcludeSchemas,
    IReadOnlyList<string> Tables,
    IReadOnlyList<string> ExcludeTables,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> ExcludeTypes,
    bool Content,
    bool IncludeHidden,
    int Limit)
{
    /// <summary>The fields a term may target (see <see cref="DbaSearchAtom"/>).</summary>
    public static readonly IReadOnlyList<string> Fields =
        ["any", "content", "schema", "table", "view", "column", "index", "constraint", "fk", "procedure", "function", "trigger", "sequence"];

    /// <summary>The object kinds a hit may carry, plus <c>content</c> for row data.</summary>
    public static readonly IReadOnlyList<string> AllKinds =
        ["schema", "table", "view", "column", "index", "constraint", "procedure", "function", "trigger", "sequence", "type", "content"];

    public static readonly IReadOnlyList<string> Modes = ["contains", "prefix", "exact"];

    public const int MaxClauses = 16;
    public const int MaxAtoms = 8;
    public const int MaxTextLength = 128;
    public const int MaxScopes = 16;
    public const int DefaultLimit = 200;
    public const int MaxLimit = 500;

    /// <summary>
    /// The largest database (bytes in use, as the Performance pane's space view measures it) whose
    /// row data the search reads without being asked for a table: 500 MiB. Above it, content is
    /// searched only in the tables an <c>in:</c> names.
    /// </summary>
    public const long ContentSizeLimitBytes = 500L * 1024 * 1024;

    /// <summary>The most rows one table contributes (the statement reads one more, the "more" sentinel).</summary>
    public const int ContentRowsPerTable = 10;

    /// <summary>The most content hits one search returns; tables after it are not read.</summary>
    public const int ContentMaxHits = 200;

    /// <summary>The time all content statements of one search may take together.</summary>
    public static readonly TimeSpan ContentBudget = TimeSpan.FromSeconds(10);

    /// <summary>The command timeout of each content statement, in seconds.</summary>
    public const int ContentStatementTimeoutSeconds = 5;

    /// <summary>The most catalog rows one inventory query reads (the cap+1 row says the catalog was cut).</summary>
    public const int InventoryCeiling = 50_000;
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

// ---- dba-search ---------------------------------------------------------------------------

/// <summary>
/// One schema object the search matched. <paramref name="Kind"/> is one of
/// <see cref="DbaSearchRequest.AllKinds"/> (never <c>content</c>); <paramref name="SubKind"/> refines it
/// (<c>primary-key</c>, <c>foreign-key</c>, <c>materialized</c>, <c>enum</c> …). <paramref name="Table"/> is the
/// table a column, index, constraint or trigger belongs to. <paramref name="MatchedIn"/> says where the
/// terms matched (<c>name</c>, <c>definition</c>, <c>comment</c>, <c>detail</c>, or <c>scope</c> when only
/// operators selected it), and <paramref name="Snippet"/> is the text around a match outside the name.
/// <paramref name="Definition"/> is the body or DDL text the catalog gives, cut at 4,000 characters.
/// </summary>
public sealed record DbaSearchHit(
    string Kind,
    string? SubKind,
    string Schema,
    string? Table,
    string Name,
    string? DataType,
    string? Family,
    string? Detail,
    string MatchedIn,
    string? Snippet,
    string? Definition,
    bool HiddenInApi,
    string? GraphQlTable);

/// <summary>A key column of a content hit's row: its DB name, its GraphQL name, and the row's value (exact text past 2^53).</summary>
public sealed record DbaContentKey(string Column, string GraphQlColumn, object? Value);

/// <summary>
/// One row whose data matched. <paramref name="Column"/> is the first searched column that matched and
/// <paramref name="Snippet"/> its value around the match. <paramref name="Key"/> is every key column
/// (empty when the table has none, and then the row cannot be opened).
/// </summary>
public sealed record DbaContentHit(
    string Schema,
    string Table,
    string Column,
    string Family,
    string Snippet,
    string KeyText,
    IReadOnlyList<DbaContentKey> Key,
    string? GraphQlTable);

/// <summary>A table the content search read: its hits, whether more rows match, and a note when it could not be read.</summary>
public sealed record DbaContentTable(string Schema, string Table, int Hits, bool More, string? Note);

/// <summary>
/// What the content (row data) part of a search did. <paramref name="State"/>: <c>searched</c>,
/// <c>off</c> (turned off, or the kinds leave it out), <c>no-terms</c> (no term to look for),
/// <c>too-large</c> (the database is over <paramref name="LimitBytes"/>), <c>size-unknown</c>.
/// <paramref name="Reason"/> is the sentence to show when it did not run.
/// </summary>
public sealed record DbaSearchContent(
    string State,
    string? Reason,
    long? DatabaseBytes,
    long LimitBytes,
    int TablesSearched,
    int TablesTotal,
    bool TimedOut,
    bool Truncated,
    IReadOnlyList<DbaContentHit> Hits,
    IReadOnlyList<DbaContentTable> Tables);

/// <summary>One facet value and how many matches carry it.</summary>
public sealed record DbaSearchFacet(string Value, int Count);

/// <summary>Counts over the whole match set (not only the returned page): per kind (with <c>content</c>), schema, table and data-type family.</summary>
public sealed record DbaSearchFacets(
    IReadOnlyList<DbaSearchFacet> Kinds,
    IReadOnlyList<DbaSearchFacet> Schemas,
    IReadOnlyList<DbaSearchFacet> Tables,
    IReadOnlyList<DbaSearchFacet> Families);

/// <summary>The search's answer: the first <c>limit</c> object hits of <paramref name="Total"/>, the facets, and the content part.</summary>
public sealed record DbaSearchResult(
    IReadOnlyList<DbaSearchHit> Hits,
    int Total,
    bool Truncated,
    DbaSearchFacets Facets,
    DbaSearchContent Content);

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
