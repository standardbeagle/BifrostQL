using BifrostQL.Core.Modules;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The in-process <c>api</c> source of a recording (spec 2e): BifrostQL's own generated SQL at
/// <see cref="QueryPhase.AfterExecute"/>, registered as a DI <see cref="IQueryObserver"/>
/// singleton by the UI host. It reports the SQL batch, its duration, the rows it returned, the
/// table and the GraphQL path. While nothing records, it costs one volatile read.
/// </summary>
public sealed class DbaRecordingObserver : IQueryObserver
{
    public const string Source = "api";

    private static readonly QueryPhase[] AfterExecuteOnly = [QueryPhase.AfterExecute];
    private readonly IDbaWorkloadSink _sink;

    public DbaRecordingObserver(IDbaWorkloadSink sink) => _sink = sink;

    public QueryPhase[] Phases => AfterExecuteOnly;

    public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
    {
        if (!_sink.IsRecording || phase != QueryPhase.AfterExecute || string.IsNullOrEmpty(context.Sql))
            return ValueTask.CompletedTask;
        _sink.Report(new DbaWorkloadEvent(
            Source,
            context.Sql,
            context.Duration ?? TimeSpan.Zero,
            context.RowCount,
            GraphQlPath: context.Path,
            Table: context.Table?.DbName));
        return ValueTask.CompletedTask;
    }
}
