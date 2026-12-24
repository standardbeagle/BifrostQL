using BifrostQL.Core.Auth;
using BifrostQL.Core.Modules.ComputedColumns;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Per-row computed-column provider backing the read-only
/// <c>_availableTransitions</c> field emitted on state-machine tables. For each
/// row it reads the current state-column value, asks the table's
/// <see cref="StateMachineDefinition"/> for outgoing transitions, filters them
/// to the set the caller's grants permit (reusing <see cref="StateMachineRoleGate"/>,
/// the same rule the mutation enforcement path uses) and the set no
/// <c>transition-not-by</c> rule refuses the caller (<see cref="TransitionActors.Judge"/>,
/// the write's own comparison), and returns the distinct list of reachable target
/// state names.
/// </summary>
public sealed class StateMachineTransitionsProvider : IComputedColumnProvider
{
    /// <summary>Provider name referenced by the synthesized computed column.</summary>
    public const string ProviderName = "state-machine-transitions";

    /// <summary>GraphQL field name emitted on state-machine tables.</summary>
    public const string FieldName = "_availableTransitions";

    /// <summary>GraphQL type of the emitted field: a list of reachable state names.</summary>
    public const string FieldType = "[String!]";

    private readonly PolicyEvaluator _evaluator = new();

    public string Name => ProviderName;

    public ValueTask<object?> ComputeAsync(ComputedColumnContext context, CancellationToken cancellationToken = default)
    {
        if (context is null) throw new ArgumentNullException(nameof(context));

        var definition = StateMachineConfigCollector.FromTable(context.Table);
        if (definition is null)
            return new ValueTask<object?>((object?)null);

        var currentState = ReadCurrentState(context, definition.StateColumn);
        if (string.IsNullOrWhiteSpace(currentState))
            // Null (not an empty list) lets clients distinguish "row has no state" from
            // "no transitions permitted from the current state" (which is an empty list).
            return new ValueTask<object?>((object?)null);

        var identity = StateMachineRoleGate.BuildIdentity(context.UserContext);
        var adminRole = PolicyConfigCollector.AdminRoleOf(context.Table);
        var actor = new Lazy<string?>(() => ReadActor(context));

        var targets = definition.Transitions
            .Where(t => string.Equals(t.From, currentState.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(t => StateMachineRoleGate.CanUseTransition(t, identity, _evaluator, adminRole))
            .Where(t => t.DistinctActorColumns.Count == 0
                        || TransitionActors.Judge(definition, t, column => ReadColumn(context, column), actor.Value) == NotByVerdict.Clears)
            .Select(t => t.To)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ValueTask<object?>(targets);
    }

    private static string? ReadCurrentState(ComputedColumnContext context, string stateColumn)
        => ReadColumn(context, stateColumn)?.ToString();

    /// <summary>
    /// A dependency column's value. The synthesized definition declares the state column and
    /// every <c>transition-not-by</c> column (DB names) as dependencies, so the projected row is
    /// keyed by those names. Falls back to the GraphQL name lookup defensively.
    /// </summary>
    private static object? ReadColumn(ComputedColumnContext context, string column)
    {
        if (context.Row.TryGetValue(column, out var value) && value is not null and not DBNull)
            return value;

        if (context.Table.ColumnLookup.TryGetValue(column, out var byDb)
            && context.Row.TryGetValue(byDb.GraphQlName, out var graphQlValue)
            && graphQlValue is not null and not DBNull)
            return graphQlValue;

        return null;
    }

    /// <summary>
    /// The caller's audit actor, or null when it cannot be read (no claim, or a claim the write
    /// would refuse). A read never fails for it: the rule's transitions are left out instead.
    /// </summary>
    private static string? ReadActor(ComputedColumnContext context)
    {
        try
        {
            return TransitionActors.ActorText(context.Model, context.UserContext);
        }
        catch (Resolvers.BifrostExecutionError)
        {
            return null;
        }
    }
}
