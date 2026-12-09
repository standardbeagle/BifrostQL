using System.Text.Json.Serialization;

namespace BifrostQL.Dba.Contracts;

// The response of every dba-* bridge kind (spec 3.4). WireContractTests serializes one
// canonical instance of each to src/BifrostQL.UI/frontend/src/dba/__fixtures__/wire/, and
// dba/wire.test.ts decodes them with the TS decoders: a change on either side fails a test.
// Contracts are additive only while the slices run in parallel.

// ---- dba-capabilities -------------------------------------------------------------------

[JsonConverter(typeof(JsonStringEnumConverter<DbaWriteAbility>))]
public enum DbaWriteAbility
{
    [JsonStringEnumMemberName("yes")] Yes,
    [JsonStringEnumMemberName("no")] No,
    /// <summary>The probe itself failed: Apply stays enabled with a warning, and the database decides.</summary>
    [JsonStringEnumMemberName("unknown")] Unknown,
}

public sealed record DbaRecordingCapabilities(DbaSection<object> ServerCapture, bool? MysqlHistoryLongLeftOn);

public sealed record DbaCapabilitiesResponse(
    string Engine,
    string Version,
    string? Edition,
    IReadOnlyDictionary<string, DbaSection<object>> Features,
    DbaWriteAbility CanWriteDdl,
    string? ReadOnlyReason,
    DbaRecordingCapabilities Recording);

// ---- dba-tree-children / dba-node-detail / dba-exact-count / dba-space ------------------

/// <summary>Sizes and counts of a tree node. Every value is optional: an engine reports what it can.</summary>
public sealed record DbaNodeMetrics(
    long? Rows = null,
    bool RowsEstimated = false,
    long? ReservedBytes = null,
    long? UsedBytes = null,
    long? DataBytes = null,
    long? IndexBytes = null,
    long? LobBytes = null,
    long? FreeBytes = null,
    double? FragmentationPct = null,
    string? Compression = null,
    string? LastUsed = null);

/// <summary>
/// A tree node. <paramref name="DisabledReason"/> greys it ("Your login has no access to this
/// database."); <paramref name="Badges"/> are <c>unused</c>, <c>duplicate</c>, <c>disabled</c>,
/// <c>invalid</c>, <c>heap</c>, <c>columnstore</c>, <c>partitioned</c>, <c>stale-stats</c>, ...
/// </summary>
public sealed record DbaNode(
    DbaNodeRef Ref,
    string Name,
    bool HasChildren,
    DbaNodeMetrics Metrics,
    IReadOnlyList<string> Badges,
    string? DisabledReason = null);

public sealed record DbaTreePage(IReadOnlyList<DbaNode> Nodes, IReadOnlyList<DbaColumnSpec> Columns, bool Truncated, int? NextOffset);

public sealed record DbaNodeDetail(
    IReadOnlyList<DbaProperty> Properties,
    string? Ddl,
    DbaTableName? OpenTable,
    IReadOnlyList<DbaColumnSpec> Children);

public sealed record DbaExactCountResponse(long Rows, long ElapsedMs);

public sealed record DbaSpaceNode(
    DbaNodeRef? Ref,
    string Name,
    string Kind,
    long ReservedBytes,
    long UsedBytes,
    double? FragmentationPct,
    double? UnusedPct,
    IReadOnlyList<DbaSpaceNode> Children);

public sealed record DbaSpace(DbaSpaceNode Tree);

// ---- dba-index-health -------------------------------------------------------------------

/// <summary>Two or more indexes on one table that overlap (spec 2b). Kind: exact-duplicate, left-prefix, include-overlap.</summary>
public sealed record DbaOverlapGroup(
    string Kind,
    DbaNodeRef Table,
    IReadOnlyList<DbaNodeRef> Indexes,
    IReadOnlyList<string> IndexNames,
    string Suggestion);

public sealed record DbaRowSet(IReadOnlyList<DbaRow> Rows, bool Truncated);

public sealed record DbaIndexHealthResponse(
    DbaSection<DbaRowSet> Physical,
    DbaSection<DbaRowSet> Usage,
    DbaSection<IReadOnlyList<DbaOverlapGroup>> Overlap,
    string? CountersSince,
    IReadOnlyList<DbaColumnSpec> Columns);

// ---- dba-top-queries / dba-query-detail / dba-plan --------------------------------------

/// <summary>One top-query row. <paramref name="QueryRef"/> is opaque and server-issued.</summary>
public sealed record DbaQueryStat(string QueryRef, string TextPreview, string? Database, IReadOnlyDictionary<string, object?> Values);

/// <summary>A choice the server offers (a top-query source or sort order), with this engine's own label.</summary>
public sealed record DbaChoice(string Key, string Label);

/// <summary>
/// Top queries. <paramref name="Source"/> is the source that answered (an engine without the
/// requested one answers from its own statement statistics); <paramref name="Sources"/> and
/// <paramref name="Orders"/> are what this engine offers, so the UI never branches on engine.
/// </summary>
public sealed record DbaTopQueries(
    IReadOnlyList<DbaQueryStat> Rows,
    IReadOnlyList<DbaColumnSpec> Columns,
    string? Since,
    bool Truncated,
    string Source,
    IReadOnlyList<DbaChoice> Sources,
    IReadOnlyList<DbaChoice> Orders);

public sealed record DbaPlanListItem(string PlanRef, string Label, bool? Forced);

public sealed record DbaSeriesPoint(string At, double Value);

public sealed record DbaRuntimeSeries(string PlanRef, string Metric, IReadOnlyList<DbaSeriesPoint> Points);

/// <summary>One query's detail. <paramref name="StatColumns"/> labels and units the <paramref name="Stats"/> keys.</summary>
public sealed record DbaQueryDetail(
    string Text,
    IReadOnlyDictionary<string, object?> Stats,
    IReadOnlyList<DbaColumnSpec> StatColumns,
    IReadOnlyList<DbaPlanListItem> Plans,
    IReadOnlyList<DbaRuntimeSeries>? RuntimeSeries);

/// <summary>The catalog object a plan operator reads.</summary>
public sealed record DbaPlanObject(string? Database, string? Schema, string? Table, string? Index);

/// <summary>A predicate on a plan operator. Kind: seek, filter, join, index-cond, ...</summary>
public sealed record DbaPlanPredicate(string Kind, string Text);

/// <summary>
/// One operator of a normalized plan (spec 2c). Costs are the engine's own units; a plan from an
/// engine without a cost model (SQLite) leaves them null and sets <see cref="DbaPlan.HasCostModel"/> false.
/// </summary>
public sealed record DbaPlanNode(
    string Id,
    string Operator,
    string? LogicalOperator,
    DbaPlanObject? Object,
    double? EstimatedRows,
    double? ActualRows,
    double? ActualExecutions,
    double? EstimatedSubtreeCost,
    double? SelfCostPct,
    double? ActualTimeMs,
    IReadOnlyList<DbaPlanPredicate> Predicates,
    IReadOnlyList<string> OutputColumns,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<DbaPlanNode> Children);

/// <summary>An index the engine says the plan wanted (SQL Server showplan MissingIndexes).</summary>
public sealed record DbaMissingIndexHint(
    DbaPlanObject Table,
    IReadOnlyList<string> EqualityColumns,
    IReadOnlyList<string> InequalityColumns,
    IReadOnlyList<string> IncludeColumns,
    double? Impact);

public sealed record DbaPlan(DbaPlanNode Root, bool HasCostModel, bool IsActual, IReadOnlyList<string> Warnings, IReadOnlyList<DbaMissingIndexHint> MissingIndexes);

/// <summary>RawFormat: showplan-xml, pg-json, mysql-json, mysql-tree, sqlite-eqp.</summary>
public sealed record DbaPlanResult(DbaPlan Plan, string Raw, string RawFormat);

// ---- dba-recording-* --------------------------------------------------------------------

/// <summary>
/// One captured statement. Source: <c>api</c> (BifrostQL's own generated SQL), <c>console</c>,
/// <c>builder</c>, <c>server</c>. Durations are microseconds. Captured text is never logged.
/// <para><paramref name="CorrelatedSeq"/> is the <see cref="Seq"/> of the event this one is the
/// other half of: a <c>server</c> event and the <c>api</c>/<c>console</c>/<c>builder</c> event that
/// sent the same statement (same fingerprint, same database, within 2 s). The UI merges the
/// pair into one row. <paramref name="RowsExamined"/> and <paramref name="NoIndexUsed"/> come
/// from MySQL's statement history.</para>
/// </summary>
public sealed record DbaCapturedStatement(
    long Seq,
    string At,
    string Source,
    long DurationUs,
    string Text,
    bool TextTruncated,
    long? CpuUs = null,
    long? LogicalReads = null,
    long? PhysicalReads = null,
    long? Writes = null,
    long? Rows = null,
    string? Database = null,
    string? User = null,
    string? App = null,
    string? SessionId = null,
    string? Fingerprint = null,
    string? GraphQlPath = null,
    string? Error = null,
    bool? Sampled = null,
    long? CorrelatedSeq = null,
    long? RowsExamined = null,
    bool? NoIndexUsed = null);

/// <summary>A per-normalized-statement counter delta (pg_stat_statements, MySQL digest summary).</summary>
public sealed record DbaAggregateDelta(
    string At,
    string Fingerprint,
    string Text,
    long Calls,
    long TotalTimeUs,
    long? Rows = null,
    long? BlocksHit = null,
    long? BlocksRead = null,
    string? Database = null);

public sealed record DbaRecordingStartResponse(string RecordingId, DbaSection<object> ServerCapture, string StartedAt);

public sealed record DbaRecordingPollResponse(
    IReadOnlyList<DbaCapturedStatement> Events,
    IReadOnlyList<DbaAggregateDelta> Aggregates,
    long NextSeq,
    DbaRecordingState State,
    DbaStopReason? StopReason,
    long Dropped,
    IReadOnlyList<DbaUnavailable> Warnings);

[JsonConverter(typeof(JsonStringEnumConverter<DbaRecordingState>))]
public enum DbaRecordingState
{
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("stopped")] Stopped,
}

[JsonConverter(typeof(JsonStringEnumConverter<DbaStopReason>))]
public enum DbaStopReason
{
    [JsonStringEnumMemberName("user")] User,
    [JsonStringEnumMemberName("lease")] Lease,
    [JsonStringEnumMemberName("connection-changed")] ConnectionChanged,
    [JsonStringEnumMemberName("max-duration")] MaxDuration,
    [JsonStringEnumMemberName("shutdown")] Shutdown,
    [JsonStringEnumMemberName("error")] Error,
}

[JsonConverter(typeof(JsonStringEnumConverter<DbaCleanupOutcome>))]
public enum DbaCleanupOutcome
{
    [JsonStringEnumMemberName("dropped")] Dropped,
    [JsonStringEnumMemberName("nothing-to-drop")] NothingToDrop,
    [JsonStringEnumMemberName("failed")] Failed,
}

public sealed record DbaRecordingStopResponse(bool Stopped, DbaCleanupOutcome Cleanup, string? CleanupDetail);

public sealed record DbaRecordingSummary(string RecordingId, DbaRecordingState State, string StartedAt, long EventCount);

public sealed record DbaRecordingListResponse(IReadOnlyList<DbaRecordingSummary> Recordings);

// ---- dba-monitor-snapshot ---------------------------------------------------------------

/// <summary>
/// One monitor tile's raw data: cumulative <paramref name="Counters"/> (the client computes
/// deltas and rates) and row sets (sessions, waits, files, blocking pairs, running requests).
/// </summary>
public sealed record DbaMonitorData(
    IReadOnlyList<DbaColumnSpec> Columns,
    IReadOnlyList<DbaRow> Rows,
    IReadOnlyDictionary<string, double> Counters);

public sealed record DbaMonitorSnapshot(string SampledAt, IReadOnlyDictionary<string, DbaSection<DbaMonitorData>> Sections);

// ---- dba-index-suggestions --------------------------------------------------------------

public sealed record DbaIndexKeyColumn(string Column, bool Desc);

/// <summary>Partial-index predicate: <c>IS NOT NULL</c> only in v1 (open decision 4).</summary>
public sealed record DbaIndexFilter(string Column, bool IsNotNull);

public sealed record DbaSuggestionBenefit(
    double Score,
    double? ReadsSavedPerHour,
    double? CostBefore,
    double? CostAfter,
    IReadOnlyList<string> Queries);

/// <summary>BuildClass: seconds, minutes, hours.</summary>
public sealed record DbaSuggestionCost(long EstSizeBytes, double? WriteAmplificationPerHour, string BuildClass);

/// <summary>
/// An index suggestion (spec 2f). Level 1 engine, 2 workload, 3 covering consolidation. Basis:
/// engine, whatif, workload (a plan confirmed the access), heuristic (statement text only).
/// <paramref name="IndexName"/> is the generated name the DDL will use; <paramref name="Rationale"/>
/// says why, in sentences; <paramref name="KeyOnly"/> marks an index that is deliberately not
/// covering; <paramref name="ReadsSaved"/> and <paramref name="ExtraWrites"/> are the trade-off in
/// estimated page reads saved and page writes added per run of the analysed workload.
/// </summary>
public sealed record DbaIndexSuggestion(
    string Id,
    int Level,
    DbaNodeRef Table,
    string TableName,
    IReadOnlyList<DbaIndexKeyColumn> KeyColumns,
    IReadOnlyList<string> IncludeColumns,
    DbaIndexFilter? Filter,
    bool Unique,
    string Basis,
    DbaSuggestionBenefit Benefit,
    DbaSuggestionCost Cost,
    IReadOnlyList<DbaNodeRef> Supersedes,
    bool DdlPreviewable,
    string IndexName = "",
    IReadOnlyList<string>? Rationale = null,
    bool KeyOnly = false,
    double ReadsSaved = 0,
    double ExtraWrites = 0);

public sealed record DbaDropCandidate(DbaNodeRef Index, string IndexName, string Reason, string? SupersededBy);

/// <summary>
/// The whole set's trade-off (spec 2f level 3): whether read-mostly weighting applied and why, how
/// many statement families the workload had, how many the suggestions serve and how many existing
/// indexes already serve, the write share, the total estimated size against the tables' size, and
/// page reads saved against page writes added per run of the workload.
/// </summary>
public sealed record DbaAdvisorSummary(
    bool ReadMostly,
    string ReadMostlyReason,
    int StatementsAnalyzed,
    int StatementsServed,
    int StatementsAlreadyServed,
    double? WriteShare,
    long TotalSizeBytes,
    long? TablesBytes,
    double ReadsSaved,
    double ExtraWrites);

public sealed record DbaIndexSuggestions(
    IReadOnlyList<DbaIndexSuggestion> Suggestions,
    IReadOnlyList<DbaDropCandidate> DropCandidates,
    IReadOnlyList<string> Notes,
    DbaAdvisorSummary? Summary = null);

// ---- dba-ddl-preview / dba-ddl-apply ----------------------------------------------------

/// <summary>BuildClass: seconds, minutes, hours.</summary>
public sealed record DbaDdlEstimate(long? SizeBytes, string BuildClass);

public sealed record DbaDdlPreviewResponse(
    string PreviewToken,
    IReadOnlyList<string> Statements,
    bool RunsInTransaction,
    IReadOnlyList<string> Warnings,
    bool CanApply,
    string? CannotApplyReason,
    DbaDdlEstimate Estimate);

public sealed record DbaDdlApplyResponse(long ElapsedMs, IReadOnlyList<string> Messages, DbaNodeRef? LeftInvalid);
