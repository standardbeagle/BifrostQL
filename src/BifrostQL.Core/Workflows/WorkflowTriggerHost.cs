using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

namespace BifrostQL.Core.Workflows;

public sealed class WorkflowTriggerHost : IStateTransitionObserver, IMutationObserver
{
    public const string SuppressTriggersKey = "_bifrostSuppressWorkflowTriggers";

    /// <summary>
    /// The user-context entries that speak of the write that set a workflow off, not of its caller:
    /// the reason given for it, and what the engine says about a write of its own (its identity, the
    /// values a re-encryption read, a retention purge). The workflow's writes are the caller's.
    /// A new entry of this kind belongs here.
    /// </summary>
    private static readonly string[] TriggeringWriteKeys =
    {
        Modules.StateAudit.TransitionReason.UserContextKey,
        PolicyIdentity.EngineContextKey,
        Modules.Crypto.EncryptOnWriteMutationTransformer.ReEncryptionGuardKey,
        Modules.History.HistoryErasure.ContextKey,
    };

    private readonly IReadOnlyDictionary<string, WorkflowDefinition> _workflows;
    private readonly IWorkflowRunner _runner;

    // Workflows already reported as having an ambiguous trigger table, per model. The trigger is
    // checked on every write, so without this the same warning floods the log. Keyed weakly on the
    // model: a reloaded model is a new entry and reports afresh, and a retired one is collected.
    private readonly ConditionalWeakTable<IDbModel, ConcurrentDictionary<string, byte>> _ambiguityReported = new();

    public WorkflowTriggerHost(
        IReadOnlyDictionary<string, WorkflowDefinition> workflows,
        IWorkflowRunner runner)
    {
        _workflows = workflows;
        _runner = runner;
    }

    public async ValueTask OnTransitionAsync(
        StateTransitionInfo transition,
        IDictionary<string, object?> userContext)
    {
        // Checked here and not in the notifier, as mutation observers have it: the audit observer
        // records a triggered workflow's transitions too.
        if (Resolvers.MutationNotifier.IsWorkflowTriggerSuppressed(userContext))
            return;

        using var write = WriteEndpoint.Enter(transition.Model);
        foreach (var workflow in Matching("on-state-transition", (candidate, payload) =>
                 MatchesTable(candidate, payload, transition.Model, transition.Table)
                 && Matches(payload, "from", transition.From)
                 && Matches(payload, "to", transition.To)))
        {
            await RunTriggeredAsync(workflow, new Dictionary<string, object?>
            {
                ["entity"] = transition.Entity,
                ["entityKey"] = new Dictionary<string, object?>(transition.EntityKey, StringComparer.OrdinalIgnoreCase),
                ["from"] = transition.From,
                ["to"] = transition.To,
                ["actor"] = transition.Actor,
                ["eventName"] = transition.EventName,
            }, userContext, CancellationToken.None);
        }
    }

    public async ValueTask OnMutationAsync(MutationObserverContext context)
    {
        var action = context.MutationType.ToString().ToLowerInvariant();
        var model = context.Model
            ?? throw new InvalidOperationException("A mutation observer context carries no model; workflow trigger tables cannot be resolved.");
        using var write = WriteEndpoint.Enter(model);
        foreach (var workflow in Matching("on-mutation", (candidate, payload) =>
                 MatchesTable(candidate, payload, model, context.Table)
                 && Matches(payload, "action", action)))
        {
            await RunTriggeredAsync(workflow, new Dictionary<string, object?>
            {
                ["table"] = $"{context.Table.TableSchema}.{context.Table.DbName}",
                ["action"] = action,
                ["result"] = context.Result,
                ["data"] = new Dictionary<string, object?>(context.Data, StringComparer.OrdinalIgnoreCase),
            }, context.UserContext, CancellationToken.None);
        }
    }

    internal IEnumerable<WorkflowDefinition> ScheduledWorkflows(DateTimeOffset now)
        => Matching("scheduled", (_, payload) =>
        {
            if (payload.TryGetProperty("runOnTick", out var runOnTick)
                && runOnTick.ValueKind == JsonValueKind.True)
                return true;

            return payload.TryGetProperty("intervalSeconds", out var interval)
                   && interval.TryGetInt32(out var seconds)
                   && seconds > 0;
        });

    internal Task RunScheduledAsync(
        WorkflowDefinition workflow, DateTimeOffset now, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
        => RunTriggeredAsync(workflow, new Dictionary<string, object?>
        {
            ["scheduledAt"] = now.ToString("o"),
        }, userContext, cancellationToken);

    // The transition and mutation observer hooks carry no CancellationToken, so a run they
    // trigger passes CancellationToken.None; a scheduled run takes the scheduler's token.
    private async Task RunTriggeredAsync(
        WorkflowDefinition workflow,
        IDictionary<string, object?> inputs,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken)
    {
        var scopedContext = UserContexts.Copy(userContext);
        foreach (var key in TriggeringWriteKeys)
            scopedContext.Remove(key);
        scopedContext[SuppressTriggersKey] = WorkflowTriggerSuppression.Instance;
        await _runner.RunAsync(workflow, inputs, scopedContext, cancellationToken);
    }

    private IEnumerable<WorkflowDefinition> Matching(
        string triggerType,
        Func<WorkflowDefinition, JsonElement, bool> payloadPredicate)
    {
        foreach (var workflow in _workflows.Values)
        {
            if (!string.Equals(workflow.Trigger.Type, triggerType, StringComparison.OrdinalIgnoreCase))
                continue;

            var payload = workflow.Trigger.Payload;
            if (payload is null || payload.Value.ValueKind != JsonValueKind.Object)
                continue;

            if (payloadPredicate(workflow, payload.Value))
                yield return workflow;
        }
    }

    /// <summary>
    /// Whether the trigger's <c>table</c> names <paramref name="table"/>. A qualified
    /// <c>schema.name</c> (split on the first dot) names exactly one table. A bare name is
    /// accepted only when it is unique in the model. An ambiguous one matches nothing rather
    /// than firing for every schema that defines it, and is logged as that workflow's fault:
    /// throwing here would end the caller's loop and stop every other workflow the write
    /// matches. It is logged once per workflow per model, not on every write. Identity is the
    /// resolved <see cref="IDbTable"/>, never a name compare.
    /// </summary>
    private bool MatchesTable(WorkflowDefinition workflow, JsonElement payload, IDbModel model, IDbTable table)
    {
        if (!payload.TryGetProperty("table", out var configured) || configured.GetString() is not { } name)
            return false;

        var dot = name.IndexOf('.');
        if (dot > 0)
            return model.TryGetTableFromDbName(name[..dot], name[(dot + 1)..], out var qualified)
                && ReferenceEquals(qualified, table);

        if (!string.Equals(name, table.DbName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (model.TryGetTableFromDbName(name, out var bare))
            return ReferenceEquals(bare, table);

        // The written table carries this name, so the miss is an ambiguous bare name.
        if (!_ambiguityReported.GetOrCreateValue(model).TryAdd(workflow.Name, 0))
            return false;
        Resolvers.BifrostErrorSink.Handled(
            nameof(WorkflowTriggerHost),
            $"Workflow '{workflow.Name}' was skipped: its trigger table '{name}' is ambiguous, more than one " +
            "schema defines it. Qualify it as schema.name.");
        return false;
    }

    private static bool Matches(JsonElement payload, string property, string value)
        => payload.TryGetProperty(property, out var configured)
           && string.Equals(configured.GetString(), value, StringComparison.OrdinalIgnoreCase);
}
