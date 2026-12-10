namespace BifrostQL.Dba.Contracts;

// The typed request of every dba-* bridge kind (spec 3.4), as DbaBridgeHandlers parses it with
// DbaPayload: camelCase, strict (an unknown property, a wrong type or an out-of-range value is an
// ArgumentException, which the bridge answers as a client-caused 400).

public sealed record DbaCapabilitiesRequest(bool Refresh);

public sealed record DbaTreeChildrenRequest(DbaNodeRef? Parent, int Offset, int Limit)
{
    public const int DefaultLimit = 500;
    public const int MaxLimit = 2000;
}

public sealed record DbaNodeRequest(DbaNodeRef Node);

public sealed record DbaSpaceRequest(DbaNodeRef? Root, int Depth);

public enum DbaScanMode { Quick, Sampled, Detailed }

public sealed record DbaIndexHealthRequest(DbaNodeRef? Scope, DbaScanMode Mode, IReadOnlySet<string> Include)
{
    public static readonly IReadOnlyList<string> Parts = ["physical", "usage", "overlap"];
}

public sealed record DbaTopQueriesRequest(
    string Source,
    string OrderBy,
    bool PerExecution,
    string? Window,
    int Limit,
    string? RecordingId)
{
    public static readonly IReadOnlyList<string> Sources = ["cache", "querystore", "statements", "digest", "recording"];
    public static readonly IReadOnlyList<string> Orders = ["cpu", "duration", "reads", "physicalReads", "writes", "executions", "rows", "spills"];
    public static readonly IReadOnlyList<string> Windows = ["1h", "24h", "7d"];
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
}

public sealed record DbaQueryDetailRequest(string QueryRef);

/// <summary>Either <see cref="PlanRef"/> (a cached or stored plan) or <see cref="Statement"/> with a mode.</summary>
public sealed record DbaPlanRequest(string? PlanRef, string? Statement, bool Actual, bool ConfirmExecute);

public sealed record DbaRecordingStartRequest(
    int MinDurationMs,
    bool AllDatabases,
    bool IncludeServer,
    bool IncludeOwn,
    int SampleIntervalMs)
{
    public const int DefaultSampleIntervalMs = 250;
}

public sealed record DbaRecordingPollRequest(string RecordingId, long AfterSeq, int Max)
{
    public const int DefaultMax = 500;
    public const int MaxMax = 2000;
}

public sealed record DbaRecordingIdRequest(string RecordingId);

public sealed record DbaMonitorRequest(IReadOnlySet<string> Include)
{
    /// <summary>
    /// The tiles a snapshot can carry. <c>fkflow</c> (foreign-key edges with child row estimates,
    /// for the row-flow sankey) is sent only when asked for by name: an empty include means every
    /// live tile, not the flow.
    /// </summary>
    public static readonly IReadOnlyList<string> Parts = ["waits", "sessions", "blocking", "io", "cache", "throughput", "running", "fkflow"];
}

public sealed record DbaIndexSuggestionsRequest(int Level, DbaNodeRef? Scope, string? RecordingId, bool TopQueries, bool? ReadMostly);

/// <summary>Preview options; <paramref name="SessionId"/> names the session a session-cancel / session-kill acts on.</summary>
public sealed record DbaDdlOptions(bool? Online, int? FillFactor, string? Compression, bool? Concurrently, int? SessionId = null);

public sealed record DbaDdlPreviewRequest(
    string Action,
    IReadOnlyList<DbaNodeRef> Targets,
    string? SuggestionId,
    DbaDdlOptions Options)
{
    public static readonly IReadOnlyList<string> Actions =
    [
        "create-index", "drop-index", "rebuild", "reorganize", "update-statistics", "reindex",
        "vacuum", "analyze", "optimize", "mysql-history-long-on", "mysql-history-long-restore",
        "session-cancel", "session-kill",
    ];

    /// <summary>The actions slice B renders (maintenance half of the DDL renderer).</summary>
    public static readonly IReadOnlySet<string> MaintenanceActions = new HashSet<string>(StringComparer.Ordinal)
    {
        "rebuild", "reorganize", "update-statistics", "reindex", "vacuum", "analyze", "optimize",
    };
}

public sealed record DbaDdlApplyRequest(string PreviewToken);
