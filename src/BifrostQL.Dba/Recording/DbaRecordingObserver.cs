using BifrostQL.Core.Modules;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The in-process <c>api</c> source of a recording (spec 2e): BifrostQL's own generated SQL at
/// <see cref="QueryPhase.AfterExecute"/>, registered as a DI <see cref="IQueryObserver"/>
/// singleton by the UI host. While nothing records, it costs one volatile read.
/// <para>Foundation stub: slice D fills the body (report Sql, Duration, RowCount, Table and Path
/// to the sink).</para>
/// </summary>
public sealed class DbaRecordingObserver : IQueryObserver
{
    private static readonly QueryPhase[] AfterExecuteOnly = [QueryPhase.AfterExecute];
    private readonly IDbaWorkloadSink _sink;

    public DbaRecordingObserver(IDbaWorkloadSink sink) => _sink = sink;

    public QueryPhase[] Phases => AfterExecuteOnly;

    public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
    {
        if (!_sink.IsRecording)
            return ValueTask.CompletedTask;
        // Slice D: _sink.Report(new DbaWorkloadEvent("api", context.Sql, context.Duration, ...)).
        return ValueTask.CompletedTask;
    }
}
