using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba;

// The per-engine feature seams (spec 3.2). Each method takes the call's DbaSession, its typed
// request and the bridge's CancellationToken, and returns DbaSection data: a missing permission,
// extension or version is a section with a reason (DbaErrorClassifier), never an exception.
// Implementations read session.Capabilities and never re-probe. The foundation ships a stub per
// engine x feature that returns DbaUnavailable.NotImplemented; each slice replaces its own stubs.

/// <summary>Version, edition, permission/feature probe and the DB-level DDL-permission answer. Foundation-owned.</summary>
public interface IDbaProbe
{
    Task<DbaCapabilities> ProbeAsync(DbaSession session, CancellationToken ct);
}

/// <summary>Object tree, node detail, exact count, space tree. Slice A.</summary>
public interface IDbaCatalog
{
    Task<DbaSection<DbaTreePage>> TreeChildrenAsync(DbaSession session, DbaTreeChildrenRequest request, CancellationToken ct);
    Task<DbaSection<DbaNodeDetail>> NodeDetailAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct);
    Task<DbaSection<DbaExactCountResponse>> ExactCountAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct);
    Task<DbaSection<DbaSpace>> SpaceAsync(DbaSession session, DbaSpaceRequest request, CancellationToken ct);
}

/// <summary>Physical stats, usage, overlap. Slice B.</summary>
public interface IDbaIndexHealth
{
    Task<DbaIndexHealthResponse> AnalyzeAsync(DbaSession session, DbaIndexHealthRequest request, CancellationToken ct);
}

/// <summary>Top queries, query detail, cached/stored plans. Slice C.</summary>
public interface IDbaQueryStats
{
    Task<DbaSection<DbaTopQueries>> TopQueriesAsync(DbaSession session, DbaTopQueriesRequest request, CancellationToken ct);
    Task<DbaSection<DbaQueryDetail>> QueryDetailAsync(DbaSession session, DbaQueryDetailRequest request, CancellationToken ct);
    Task<DbaSection<DbaPlanResult>> StoredPlanAsync(DbaSession session, string planRef, CancellationToken ct);
}

/// <summary>
/// Estimated/actual plans of one statement. Slice C. The handler has already run
/// <c>DbaStatementGuard.RequireSingle</c> and the execute confirmation before this is called;
/// <paramref name="statement"/> is that single statement.
/// </summary>
public interface IDbaPlanner
{
    Task<DbaSection<DbaPlanResult>> ExplainAsync(DbaSession session, string statement, bool actual, CancellationToken ct);
}

/// <summary>The engine's server-side recorder (slice D); <see cref="DbaRecorderRegistry"/> owns lifetime and buffer.</summary>
public interface IDbaRecorderFactory
{
    /// <summary>Whether server capture works on this connection (from the cached capabilities).</summary>
    DbaSection<object> Availability(DbaSession session);

    /// <summary>A recorder for this connection, or null when server capture is unavailable (in-process capture still runs).</summary>
    IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId);

    /// <summary>
    /// The capability probe's cleanup hook: drops leaked server sessions this host does not own
    /// (SQL Server XE) and reports a MySQL history_long consumer left on.
    /// </summary>
    Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct);
}

/// <summary>Raw cumulative counters per monitor section. Slice F.</summary>
public interface IDbaMonitor
{
    Task<IReadOnlyDictionary<string, DbaSection<DbaMonitorData>>> SnapshotAsync(DbaSession session, DbaMonitorRequest request, CancellationToken ct);
}

/// <summary>Index suggestions at levels 1 to 3. Slice E.</summary>
public interface IDbaIndexAdvisorSource
{
    Task<DbaSection<DbaIndexSuggestions>> SuggestAsync(DbaSession session, DbaIndexSuggestionsRequest request, CancellationToken ct);
}

/// <summary>
/// Pure DDL rendering from catalog-resolved objects (spec 2f, 3.3). Foundation's
/// <c>&lt;Engine&gt;DdlRenderer</c> routes maintenance actions to slice B's
/// <c>Maintenance/&lt;Engine&gt;MaintenanceDdl</c>, create/drop-index to slice E's
/// <c>Ddl/&lt;Engine&gt;IndexDdl</c>, and the MySQL history_long toggle to slice D.
/// </summary>
public interface IDbaDdlRenderer
{
    Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct);
}

/// <summary>One half of the DDL renderer: the actions a slice owns.</summary>
public interface IDbaDdlActions
{
    Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct);
}

/// <summary>Where in-process sources (api, console, builder) report statements while a recording runs. Foundation (registry).</summary>
public interface IDbaWorkloadSink
{
    /// <summary>One volatile read: true while some recording is running.</summary>
    bool IsRecording { get; }

    /// <summary>Reports a statement; a no-op when nothing is recording. Never throws, never logs the text.</summary>
    void Report(DbaWorkloadEvent statement);
}

/// <summary>A statement bifrostui itself ran. Source: api, console, builder.</summary>
public sealed record DbaWorkloadEvent(
    string Source,
    string Sql,
    TimeSpan Duration,
    long? Rows,
    string? Error = null,
    string? GraphQlPath = null,
    string? Table = null);

/// <summary>
/// A normalized statement family from a recording or top queries (the advisor's input).
/// <para><paramref name="RowsExamined"/> totals the rows the engine read over the family's
/// <paramref name="SampledExecutions"/> captured runs (MySQL's statement history), and
/// <paramref name="NoIndexUsed"/> says the engine ran at least one of them with no index; both are
/// null when the engine does not report them.</para>
/// </summary>
public sealed record DbaWorkloadStatement(
    string Fingerprint,
    string Text,
    long Executions,
    long TotalDurationUs,
    long? LogicalReads,
    string? Database,
    long? RowsExamined = null,
    bool? NoIndexUsed = null,
    long SampledExecutions = 0);

/// <summary>Recorded workload for the advisor (slice D implements, slice E consumes).</summary>
public interface IDbaWorkloadSource
{
    Task<DbaSection<IReadOnlyList<DbaWorkloadStatement>>> GetWorkloadAsync(DbaSession session, string? recordingId, bool topQueries, CancellationToken ct);
}

/// <summary>Normalized plans of statements (slice C implements, slice E consumes).</summary>
public interface IDbaPlanSource
{
    Task<DbaSection<DbaPlan>> GetPlanAsync(DbaSession session, string statement, CancellationToken ct);
}

/// <summary>
/// Column-name search over the current database's catalog (slice G1). The term is only ever a
/// parameter; the loaded model (<paramref name="model"/> in the call) adds whether the API
/// serves or hides each hit, its label and its foreign-key target.
/// </summary>
public interface IDbaColumnSearch
{
    Task<DbaSection<DbaColumnSearchResult>> SearchAsync(DbaSession session, BifrostQL.Core.Model.IDbModel model, DbaColumnSearchRequest request, CancellationToken ct);
}

/// <summary>
/// The whole-database search: every kind of schema object by name, definition and comment, and
/// row data behind the size gate (<see cref="DataTools.Search.DbaSearchGate"/>). Terms are only
/// ever parameters or matched in memory; only the model's DB names reach SQL text, quoted by the
/// dialect.
/// </summary>
public interface IDbaSearch
{
    Task<DbaSection<DbaSearchResult>> SearchAsync(DbaSession session, BifrostQL.Core.Model.IDbModel model, DbaSearchRequest request,
        DataTools.Search.DbaSearchGate gate, CancellationToken ct);
}

/// <summary>
/// The data-issue finders (slice G4) over model tables. The handler has resolved the table
/// schema-qualified and validated every named column against its <c>Columns</c>; only the
/// model's DB names reach SQL text, quoted by the dialect.
/// </summary>
public interface IDbaDataFinders
{
    Task<DbaSection<DbaOrphans>> FindOrphansAsync(DbaSession session, IReadOnlyList<BifrostQL.Core.Model.TableLinkDto> links, DbaFindOrphansRequest request, CancellationToken ct);

    Task<DbaSection<DbaDuplicates>> FindDuplicatesAsync(DbaSession session, BifrostQL.Core.Model.IDbTable table, IReadOnlyList<BifrostQL.Core.Model.ColumnDto> columns, DbaFindDuplicatesRequest request, CancellationToken ct);

    Task<DbaSection<DbaTableProfile>> ProfileAsync(DbaSession session, BifrostQL.Core.Model.IDbTable table, IReadOnlyList<BifrostQL.Core.Model.ColumnDto> columns, DbaProfileColumnsRequest request, CancellationToken ct);
}
