using BifrostQL.Core.Model;

namespace BifrostQL.Core.Auth;

/// <summary>
/// Parses table-local state-machine metadata into a pure data definition.
/// Transition format: <c>from-&gt;to[role1,role2]@event</c>, separated by
/// semicolons or pipes. Roles and event are optional.
/// </summary>
public static class StateMachineConfigCollector
{
    public static StateMachineDefinition? FromTable(IDbTable table)
    {
        if (table is null)
            throw new ArgumentNullException(nameof(table));

        var stateColumnRaw = table.GetMetadataValue(MetadataKeys.StateMachine.StateColumn);
        var initialStateRaw = table.GetMetadataValue(MetadataKeys.StateMachine.InitialState);
        var statesRaw = table.GetMetadataValue(MetadataKeys.StateMachine.States);
        var transitionsRaw = table.GetMetadataValue(MetadataKeys.StateMachine.Transitions);
        var notByRaw = table.GetMetadataValue(MetadataKeys.StateMachine.TransitionNotBy);
        var notByMessagesRaw = table.GetMetadataValue(MetadataKeys.StateMachine.TransitionNotByMessages);
        var actorsRaw = table.GetMetadataValue(MetadataKeys.StateMachine.TransitionActors);

        var hasAny =
            !string.IsNullOrWhiteSpace(stateColumnRaw) ||
            !string.IsNullOrWhiteSpace(initialStateRaw) ||
            !string.IsNullOrWhiteSpace(statesRaw) ||
            !string.IsNullOrWhiteSpace(transitionsRaw) ||
            !string.IsNullOrWhiteSpace(notByRaw) ||
            !string.IsNullOrWhiteSpace(notByMessagesRaw) ||
            !string.IsNullOrWhiteSpace(actorsRaw);

        if (!hasAny)
            return null;

        var missing = new[]
            {
                (Key: MetadataKeys.StateMachine.StateColumn, Value: stateColumnRaw),
                (Key: MetadataKeys.StateMachine.InitialState, Value: initialStateRaw),
                (Key: MetadataKeys.StateMachine.States, Value: statesRaw),
                (Key: MetadataKeys.StateMachine.Transitions, Value: transitionsRaw),
            }
            .Where(required => string.IsNullOrWhiteSpace(required.Value))
            .Select(required => required.Key)
            .ToArray();
        if (missing.Length > 0)
        {
            var others = missing.Length == 1
                ? string.Empty
                : $" (also missing: {string.Join(", ", missing.Skip(1).Select(key => $"'{key}'"))})";
            throw new StateMachineConfigException(missing[0], string.Empty, "required key is missing" + others);
        }

        var states = SplitList(statesRaw).ToArray();
        if (states.Length == 0)
            throw new StateMachineConfigException(MetadataKeys.StateMachine.States, statesRaw, "lists no state");
        var stateSet = new HashSet<string>(states, StringComparer.OrdinalIgnoreCase);
        var initialState = initialStateRaw!.Trim();
        if (!stateSet.Contains(initialState))
            throw new StateMachineConfigException(
                MetadataKeys.StateMachine.InitialState, initialState, NotAState(initialState));

        var transitions = ParseTransitions(transitionsRaw!, stateSet).ToArray();
        if (transitions.Length == 0)
            throw new StateMachineConfigException(
                MetadataKeys.StateMachine.Transitions, transitionsRaw, "lists no transition");
        transitions = ApplyNotByMessages(ApplyNotBy(transitions, notByRaw), notByMessagesRaw);
        return new StateMachineDefinition(
            stateColumnRaw!,
            initialState,
            states,
            transitions)
        {
            ActorRecords = ParseActorRecords(actorsRaw, stateSet),
        };
    }

    private static string NotAState(string state) => $"'{state}' is not in '{MetadataKeys.StateMachine.States}'";

    private static IEnumerable<StateMachineTransition> ParseTransitions(string raw, IReadOnlySet<string> states)
    {
        foreach (var token in raw.Split(new[] { ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            StateMachineConfigException Wrong(string reason)
                => new(MetadataKeys.StateMachine.Transitions, token, reason);

            var at = token.IndexOf('@');
            var onEvent = at < 0 ? null : token[(at + 1)..].Trim();
            if (onEvent is { Length: 0 })
                throw Wrong("'@' is not followed by an event name");
            if (onEvent is not null && onEvent.Contains('@'))
                throw Wrong("names more than one '@event'");

            var (routePart, rolesPart) = BracketGrammar.SplitOptionalBracket(
                at < 0 ? token : token[..at].Trim(),
                () => Wrong("grants must be one '[...]' closing the transition, before any '@event'"));
            var route = routePart.Split("->", StringSplitOptions.TrimEntries);

            if (route.Length != 2 || route[0].Length == 0 || route[1].Length == 0)
                throw Wrong("must be 'from->to'");
            if (route.FirstOrDefault(state => !states.Contains(state)) is { } unknown)
                throw Wrong(NotAState(unknown));

            yield return new StateMachineTransition(
                route[0],
                route[1],
                SplitList(rolesPart),
                onEvent);
        }
    }

    /// <summary>
    /// Attaches each <c>from-&gt;to:column</c> rule of <c>transition-not-by</c> to its declared
    /// transition. A transition may carry one rule per column. A rule for an undeclared
    /// transition, a repeated rule, or a rule without a column is invalid metadata: a
    /// separation-of-duties rule that silently matched nothing would leave the transition open
    /// to its author.
    /// </summary>
    private static StateMachineTransition[] ApplyNotBy(StateMachineTransition[] transitions, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return transitions;

        foreach (var token in SplitList(raw))
        {
            StateMachineConfigException Wrong(string reason)
                => new(MetadataKeys.StateMachine.TransitionNotBy, token, reason);

            var colon = token.LastIndexOf(':');
            if (colon <= 0 || colon == token.Length - 1)
                throw Wrong("must be 'from->to:column'");
            var column = token[(colon + 1)..].Trim();
            var route = token[..colon].Trim();
            var index = FindTransition(transitions, route);
            if (index < 0)
                throw Wrong($"'{route}' is not a transition in '{MetadataKeys.StateMachine.Transitions}'");
            if (transitions[index].DistinctActorColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
                throw Wrong($"lists column '{column}' for '{route}' twice");
            transitions[index] = transitions[index] with
            {
                DistinctActorColumns = transitions[index].DistinctActorColumns.Append(column).ToArray(),
            };
        }
        return transitions;
    }

    /// <summary>
    /// Attaches each <c>from-&gt;to = Sentence</c> entry of <c>transition-not-by-messages</c>
    /// (separated by <c>|</c>, since a sentence may hold commas) to its transition. The
    /// transition must carry a <c>transition-not-by</c> rule, and appear once.
    /// </summary>
    private static StateMachineTransition[] ApplyNotByMessages(StateMachineTransition[] transitions, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return transitions;

        foreach (var entry in raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            StateMachineConfigException Wrong(string reason)
                => new(MetadataKeys.StateMachine.TransitionNotByMessages, entry, reason);

            var equals = entry.IndexOf('=');
            var sentence = equals < 0 ? string.Empty : entry[(equals + 1)..].Trim();
            if (equals <= 0 || sentence.Length == 0)
                throw Wrong("must be 'from->to = Sentence.'");
            var route = entry[..equals].Trim();
            var index = FindTransition(transitions, route);
            if (index < 0 || transitions[index].DistinctActorColumns.Count == 0)
                throw Wrong($"'{route}' has no '{MetadataKeys.StateMachine.TransitionNotBy}' rule");
            if (transitions[index].NotByMessage is not null)
                throw Wrong($"lists '{route}' twice");
            transitions[index] = transitions[index] with { NotByMessage = sentence };
        }
        return transitions;
    }

    /// <summary>
    /// Parses <c>transition-actors</c>: comma-separated <c>state:column</c> entries naming a
    /// declared state and the column that records who moved the row into it.
    /// </summary>
    private static IReadOnlyList<TransitionActorRecord> ParseActorRecords(string? raw, IReadOnlySet<string> states)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<TransitionActorRecord>();

        var records = new List<TransitionActorRecord>();
        foreach (var token in SplitList(raw))
        {
            StateMachineConfigException Wrong(string reason)
                => new(MetadataKeys.StateMachine.TransitionActors, token, reason);

            var colon = token.IndexOf(':');
            var state = colon < 0 ? string.Empty : token[..colon].Trim();
            var column = colon < 0 ? string.Empty : token[(colon + 1)..].Trim();
            if (state.Length == 0 || column.Length == 0)
                throw Wrong("must be 'state:column'");
            if (!states.Contains(state))
                throw Wrong(NotAState(state));
            if (records.Any(r => string.Equals(r.Column, column, StringComparison.OrdinalIgnoreCase)))
                throw Wrong($"names column '{column}' twice");
            records.Add(new TransitionActorRecord(states.First(s => string.Equals(s, state, StringComparison.OrdinalIgnoreCase)), column));
        }
        return records;
    }

    private static int FindTransition(StateMachineTransition[] transitions, string routeText)
    {
        var route = routeText.Split("->", StringSplitOptions.TrimEntries);
        if (route.Length != 2)
            return -1;
        return Array.FindIndex(transitions, t =>
            string.Equals(t.From, route[0], StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.To, route[1], StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SplitList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        return raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
