using System.Diagnostics;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Observers
{
    /// <summary>
    /// One write request's engine self-metrics, from the two places every client write enters:
    /// a GraphQL mutation root field (<see cref="BifrostDispatcher"/>) and a mutation intent
    /// (<see cref="MutationIntentExecutor"/>). The request is counted once with its outcome, by the
    /// read path's rules, whatever it contains (a batch, a tree, an operation's writes); the chain
    /// and statement times of everything it runs are summed into one observation each.
    ///
    /// <para>The pipeline reports to <see cref="Current"/>. It is null when metrics are off, so
    /// nothing is timed or allocated then.</para>
    /// </summary>
    internal sealed class EngineWriteMeasurement : IDisposable
    {
        private static readonly AsyncLocal<EngineWriteMeasurement?> Ambient = new();

        private readonly EngineMetrics _metrics;
        private readonly EngineWriteMeasurement? _outer;
        private long _transformerTicks;
        private long _sqlTicks;
        private bool _replayed;

        private EngineWriteMeasurement(EngineMetrics metrics)
        {
            _metrics = metrics;
            _outer = Ambient.Value;
            Ambient.Value = this;
        }

        public static EngineWriteMeasurement? Current => Ambient.Value;

        /// <summary>Starts measuring a write request; null when there is nothing to record into.</summary>
        public static EngineWriteMeasurement? Start(EngineMetrics? metrics, bool ownsIntents = false)
            => metrics is { Enabled: true } ? new EngineWriteMeasurement(metrics) { OwnsIntents = ownsIntents } : null;

        /// <summary>Runs <paramref name="write"/> as one measured write request.</summary>
        public static async Task<T> MeasureAsync<T>(EngineMetrics metrics, Func<Task<T>> write)
        {
            using var measurement = Start(metrics);
            try
            {
                var result = await write();
                measurement?.Succeeded();
                return result;
            }
            catch (Exception ex)
            {
                measurement?.Failed(ex);
                throw;
            }
        }

        /// <summary>
        /// Set for a request whose own writes go through the intent executor (an approval decision,
        /// an undo): those intents are part of this request, not requests of their own.
        /// </summary>
        public bool OwnsIntents { get; init; }

        /// <summary>
        /// The request was answered from its operation id's record: no write ran, so it is not
        /// counted as one.
        /// </summary>
        public void Replayed() => _replayed = true;

        /// <summary>A timestamp to hand back to an <c>Add</c> method, or 0 when nothing is measured.</summary>
        public static long Timestamp() => Ambient.Value is null ? 0 : Stopwatch.GetTimestamp();

        public static void AddTransformerTime(long start)
        {
            if (start != 0 && Ambient.Value is { } write)
                write._transformerTicks += Stopwatch.GetTimestamp() - start;
        }

        /// <summary>Times one statement: <c>using var _ = EngineWriteMeasurement.TimeSql();</c>.</summary>
        public static SqlTimer TimeSql() => new(Timestamp());

        public readonly struct SqlTimer(long start) : IDisposable
        {
            public void Dispose()
            {
                if (start != 0 && Ambient.Value is { } write)
                    write._sqlTicks += Stopwatch.GetTimestamp() - start;
            }
        }

        /// <summary>A write that returned, including one that matched no row (as an empty read).</summary>
        public void Succeeded() => Record(EngineRequestOutcome.Success);

        /// <summary>
        /// A write that threw. A cancelled request is not counted. A write the approval gate queued
        /// for a decision is a success: it was deferred, not failed.
        /// </summary>
        public void Failed(Exception error)
        {
            if (error is OperationCanceledException)
                return;
            Record((error as BifrostExecutionError)?.ErrorCode switch
            {
                BifrostExecutionError.AccessDeniedCode => EngineRequestOutcome.Denied,
                Modules.Approval.ApprovalInterceptMutationHook.PendingApprovalCode => EngineRequestOutcome.Success,
                _ => EngineRequestOutcome.Error,
            });
        }

        private void Record(EngineRequestOutcome outcome)
        {
            if (_replayed && outcome == EngineRequestOutcome.Success)
                return;
            _metrics.RecordRequest(EngineOperation.Write, outcome);
            if (_transformerTicks > 0)
                _metrics.RecordTransformerDuration(EngineOperation.Write, Seconds(_transformerTicks));
            // As on the read path, only a request that succeeded has a SQL duration.
            if (_sqlTicks > 0 && outcome == EngineRequestOutcome.Success)
                _metrics.RecordSqlDuration(EngineOperation.Write, Seconds(_sqlTicks));
        }

        private static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;

        public void Dispose() => Ambient.Value = _outer;
    }
}
