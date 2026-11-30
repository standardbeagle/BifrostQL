using System.Collections.Concurrent;
using System.Text.Json;

namespace BifrostQL.Core.Workflows;

/// <summary>
/// Runs <c>scheduled</c> workflows when the host calls <see cref="TickAsync"/>. BifrostQL does
/// not drive it on a timer. A workflow with <c>runOnTick: true</c> runs on every tick. A
/// workflow with <c>intervalSeconds: N</c> runs on its first tick and then on the first tick at
/// least N seconds after its previous run, so a host may tick more often than any interval.
/// <para>The last-run time is kept in memory per scheduler instance (one per host process): a
/// restart runs every interval workflow on its first tick again.</para>
/// </summary>
public sealed class WorkflowScheduler
{
    private readonly WorkflowTriggerHost _triggerHost;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRun = new(StringComparer.OrdinalIgnoreCase);

    public WorkflowScheduler(WorkflowTriggerHost triggerHost)
    {
        _triggerHost = triggerHost;
    }

    public async Task TickAsync(
        DateTimeOffset now, IDictionary<string, object?>? userContext = null, CancellationToken cancellationToken = default)
    {
        var context = userContext ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var workflow in _triggerHost.ScheduledWorkflows(now))
        {
            if (!IsDue(workflow, now))
                continue;
            await _triggerHost.RunScheduledAsync(workflow, now, context, cancellationToken);
        }
    }

    // runOnTick wins over intervalSeconds. The run is stamped before it starts, so a failing
    // workflow waits its interval like a successful one instead of retrying on every tick.
    private bool IsDue(WorkflowDefinition workflow, DateTimeOffset now)
    {
        var payload = workflow.Trigger.Payload!.Value;
        if (payload.TryGetProperty("runOnTick", out var runOnTick) && runOnTick.ValueKind == JsonValueKind.True)
            return true;
        if (!payload.TryGetProperty("intervalSeconds", out var interval) || !interval.TryGetInt32(out var seconds) || seconds <= 0)
            return false;

        var period = TimeSpan.FromSeconds(seconds);
        while (true)
        {
            if (!_lastRun.TryGetValue(workflow.Name, out var last))
            {
                if (_lastRun.TryAdd(workflow.Name, now))
                    return true;
                continue;
            }
            if (now - last < period)
                return false;
            if (_lastRun.TryUpdate(workflow.Name, now, last))
                return true;
        }
    }
}
