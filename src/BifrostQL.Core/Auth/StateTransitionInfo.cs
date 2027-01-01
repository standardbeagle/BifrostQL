using BifrostQL.Core.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BifrostQL.Core.Auth;

/// <summary>
/// A committed state-machine transition. <see cref="Table"/> is the resolved table (one name can
/// exist in two schemas) and <see cref="EntityKey"/> its full primary key, column name to value,
/// so a composite-key row is identified. <see cref="Model"/> is the model the write ran against,
/// for observers that resolve configured table names.
/// </summary>
public sealed record StateTransitionInfo(
    IDbModel Model,
    IDbTable Table,
    IReadOnlyDictionary<string, object?> EntityKey,
    string From,
    string To,
    string? Actor,
    string? EventName)
{
    /// <summary>
    /// The key a write's transition is parked under in its <c>MutationState</c> bag, for the
    /// in-transaction hook that writes its audit row (<c>state-audit: in-transaction</c>).
    /// </summary>
    internal const string MutationStateKey = "_bifrost_state_transition";

    /// <summary>
    /// The reason the caller gave, when the table's <c>state-audit-columns</c> store one; else
    /// null. Caller text: do not put it in an error.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>The audit row's action, <c>schema.name.from-&gt;to</c>.</summary>
    internal string AuditAction => $"{Entity}.{From}->{To}";

    /// <summary>The schema-qualified table name, <c>schema.name</c>.</summary>
    public string Entity => $"{Table.TableSchema}.{Table.DbName}";
}

public interface IStateTransitionObserver
{
    ValueTask OnTransitionAsync(StateTransitionInfo transition, IDictionary<string, object?> userContext);
}

public sealed class StateTransitionObservers
{
    private readonly IReadOnlyCollection<IStateTransitionObserver> _observers;
    private readonly ILogger<StateTransitionObservers> _logger;

    public StateTransitionObservers(
        IReadOnlyCollection<IStateTransitionObserver> observers,
        ILogger<StateTransitionObservers>? logger = null)
    {
        _observers = observers;
        _logger = logger ?? NullLogger<StateTransitionObservers>.Instance;
    }

    // Observers fire after the state-changing SQL has committed, so a throw
    // here cannot undo the transition — surfacing it would just mask the
    // committed change. Log per-observer failures and continue. They act for the
    // caller, so they get the context without the engine's marks; taking those out
    // stays inside the try, because it can throw too.
    public async ValueTask NotifyAsync(StateTransitionInfo transition, IDictionary<string, object?> userContext)
    {
        foreach (var observer in _observers)
        {
            try
            {
                userContext = EngineWriteMarks.Without(userContext);
                await observer.OnTransitionAsync(transition, userContext);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "State-transition observer {Observer} threw on {Entity} {From}->{To}.",
                    observer.GetType().FullName,
                    transition.Entity,
                    transition.From,
                    transition.To);
            }
        }
    }
}
