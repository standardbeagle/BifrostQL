using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>One key column of an index, as the catalog spells it (a column name, or an expression).</summary>
public sealed record IndexKeyColumn(string Name, bool Descending = false)
{
    public override string ToString() => Descending ? Name + " DESC" : Name;
}

/// <summary>
/// One index as the catalog describes it: the input to <see cref="IndexOverlap"/> and the
/// identity of every index-health row. Every engine fills it from its own catalog; the rules
/// that compare indexes live in one place and never see an engine.
/// </summary>
/// <param name="Ref">The index's node ref (server-issued).</param>
/// <param name="TableRef">Its table's node ref.</param>
/// <param name="Type">The engine's index type (CLUSTERED, NONCLUSTERED, btree, BTREE, TABLE ...).</param>
/// <param name="Keys">Declared key columns in order.</param>
/// <param name="Includes">Included (non-key) columns, order-free.</param>
/// <param name="ImplicitSuffix">
/// Columns the engine appends to every entry without being asked: the primary key on InnoDB
/// secondaries, the rowid on SQLite. They count for exact duplicates (spec 2b).
/// </param>
/// <param name="Filter">The partial/filtered-index predicate, normalized, or null.</param>
/// <param name="ConstraintBacking">Backs a primary key or unique constraint: never "unused", never redundant.</param>
/// <param name="CoversAllColumns">Its leaf carries every column (a clustered index, an InnoDB primary key, a table b-tree).</param>
/// <param name="Comparable">A b-tree the overlap rules can reason about (not hash, GIN, full-text, columnstore ...).</param>
/// <param name="IsTable">The row is the table's own storage (heap, clustered index, rowid b-tree) rather than a secondary index.</param>
public sealed record IndexInfo(
    DbaNodeRef Ref,
    DbaNodeRef TableRef,
    string Schema,
    string Table,
    string Name,
    string Type,
    IReadOnlyList<IndexKeyColumn> Keys,
    IReadOnlyList<string> Includes,
    IReadOnlyList<string> ImplicitSuffix,
    string? Filter,
    bool Unique,
    bool Primary,
    bool ConstraintBacking,
    bool CoversAllColumns,
    bool Comparable,
    bool IsTable = false,
    bool Disabled = false,
    bool Invalid = false)
{
    /// <summary>The schema-qualified table name shown in the table column.</summary>
    public string QualifiedTable => string.IsNullOrEmpty(Schema) ? Table : Schema + "." + Table;

    /// <summary>The keys the engine actually sorts on: the declared keys, then the implicit suffix columns not already in them.</summary>
    public IReadOnlyList<IndexKeyColumn> EffectiveKeys
    {
        get
        {
            if (ImplicitSuffix.Count == 0)
                return Keys;
            var keys = new List<IndexKeyColumn>(Keys);
            foreach (var column in ImplicitSuffix)
            {
                if (!keys.Any(k => string.Equals(k.Name, column, StringComparison.OrdinalIgnoreCase)))
                    keys.Add(new IndexKeyColumn(column));
            }
            return keys;
        }
    }
}

/// <summary>
/// The physical state of one index (or one partition of it). Every value is optional: an engine
/// reports what it can measure. <paramref name="Basis"/> is <c>measured</c> or <c>estimated</c>.
/// </summary>
public sealed record IndexPhysical(
    IndexInfo Index,
    DbaNodeRef RowRef,
    int? Partition,
    long? SizeBytes,
    long? Pages,
    double? FragmentationPct,
    double? DensityPct,
    double? GhostPct,
    string Basis);

/// <summary>
/// Usage counters of one index since <see cref="DbaIndexHealthResponse.CountersSince"/>. A null
/// counter is one the engine does not keep (Postgres has no seek/scan split).
/// </summary>
public sealed record IndexUsage(
    IndexInfo Index,
    long? Seeks,
    long? Scans,
    long? Lookups,
    long? Writes,
    string? LastRead)
{
    /// <summary>Seeks + scans + lookups, the counters the engine keeps.</summary>
    public long Reads => (Seeks ?? 0) + (Scans ?? 0) + (Lookups ?? 0);
}

/// <summary>
/// What an engine's index-health implementation tells the shared assembler about itself: the
/// maintenance verbs it offers and the labels of its counters. Data, not a switch.
/// </summary>
/// <param name="LightAction">The action for moderate fragmentation (SQL Server reorganize), or null.</param>
/// <param name="HeavyAction">The action for heavy fragmentation or low density on an index.</param>
/// <param name="TableAction">The action for the table's own storage, or null when none applies.</param>
/// <param name="IndexActions">Every maintenance action offered on a secondary index.</param>
/// <param name="TableActions">Every maintenance action offered on the table's own storage row.</param>
/// <param name="FragmentationEstimated">Fragmentation is a heuristic (MySQL free space), labelled ≈.</param>
/// <param name="WritesEstimated">Writes are the table's writes, not the index's own (Postgres, MySQL).</param>
/// <param name="HasSeeks">The engine splits seeks from scans (SQL Server).</param>
/// <param name="HasLookups">The engine counts lookups (SQL Server).</param>
/// <param name="SupportsInclude">The engine has INCLUDE columns; without it, include overlap is a key-suffix overlap.</param>
public sealed record IndexHealthStyle(
    string? LightAction,
    string HeavyAction,
    string? TableAction,
    IReadOnlyList<string> IndexActions,
    IReadOnlyList<string> TableActions,
    bool FragmentationEstimated,
    bool WritesEstimated,
    bool HasSeeks,
    bool HasLookups,
    bool SupportsInclude,
    string ScansLabel = "Scans",
    string GhostLabel = "Ghost rows");
