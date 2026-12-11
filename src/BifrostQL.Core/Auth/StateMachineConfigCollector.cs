using BifrostQL.Core.Model;

namespace BifrostQL.Core.Auth;

/// <summary>
/// Parses table-local state-machine metadata into a pure data definition.
/// Transition format: <c>from-&gt;to[role1,role2]@event</c>, separated by
/// semicolons or pipes. Roles and event are optional.
/// </summary>
public static class StateMachineConfigCollector
{
    private const string InvalidMetadataMessage = "Invalid state-machine metadata.";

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

        if (string.IsNullOrWhiteSpace(stateColumnRaw) ||
            string.IsNullOrWhiteSpace(initialStateRaw) ||
            string.IsNullOrWhiteSpace(statesRaw) ||
            string.IsNullOrWhiteSpace(transitionsRaw))
        {
            throw InvalidMetadata();
        }

        try
        {
            var states = SplitList(statesRaw).ToArray();
            var transitions = ApplyNotBy(ParseTransitions(transitionsRaw, states).ToArray(), notByRaw);
            transitions = ApplyNotByMessages(transitions, notByMessagesRaw);
            return new StateMachineDefinition(
                stateColumnRaw!,
                initialStateRaw!,
                states,
                transitions)
            {
                ActorRecords = ParseActorRecords(actorsRaw, states),
            };
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw InvalidMetadata();
        }
    }

    private static IEnumerable<StateMachineTransition> ParseTransitions(string raw, IReadOnlyCollection<string> states)
    {
        var stateSet = new HashSet<string>(states, StringComparer.OrdinalIgnoreCase);

        foreach (var token in raw.Split(new[] { ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (transitionPart, onEvent) = SplitOptionalSuffix(token, '@');
            var (routePart, rolesPart) = BracketGrammar.SplitOptionalBracket(transitionPart, InvalidMetadata);
            var route = routePart.Split("->", StringSplitOptions.TrimEntries);

            if (route.Length != 2 ||
                string.IsNullOrWhiteSpace(route[0]) ||
                string.IsNullOrWhiteSpace(route[1]) ||
                !stateSet.Contains(route[0]) ||
                !stateSet.Contains(route[1]))
            {
                throw InvalidMetadata();
            }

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
            var colon = token.LastIndexOf(':');
            if (colon <= 0 || colon == token.Length - 1)
                throw InvalidMetadata();
            var column = token[(colon + 1)..].Trim();
            var index = FindTransition(transitions, token[..colon]);
            if (index < 0 || transitions[index].DistinctActorColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
                throw InvalidMetadata();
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
            var equals = entry.IndexOf('=');
            var sentence = equals < 0 ? string.Empty : entry[(equals + 1)..].Trim();
            if (equals <= 0 || sentence.Length == 0)
                throw new InvalidOperationException(
                    $"'{MetadataKeys.StateMachine.TransitionNotByMessages}' entry '{entry}' must be 'from->to = Sentence.'");
            var route = entry[..equals].Trim();
            var index = FindTransition(transitions, route);
            if (index < 0 || transitions[index].DistinctActorColumns.Count == 0)
                throw new InvalidOperationException(
                    $"'{MetadataKeys.StateMachine.TransitionNotByMessages}' names '{route}', which has no " +
                    $"'{MetadataKeys.StateMachine.TransitionNotBy}' rule.");
            if (transitions[index].NotByMessage is not null)
                throw new InvalidOperationException(
                    $"'{MetadataKeys.StateMachine.TransitionNotByMessages}' lists '{route}' twice.");
            transitions[index] = transitions[index] with { NotByMessage = sentence };
        }
        return transitions;
    }

    /// <summary>
    /// Parses <c>transition-actors</c>: comma-separated <c>state:column</c> entries naming a
    /// declared state and the column that records who moved the row into it.
    /// </summary>
    private static IReadOnlyList<TransitionActorRecord> ParseActorRecords(string? raw, IReadOnlyCollection<string> states)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<TransitionActorRecord>();

        var stateSet = new HashSet<string>(states, StringComparer.OrdinalIgnoreCase);
        var records = new List<TransitionActorRecord>();
        foreach (var token in SplitList(raw))
        {
            var colon = token.IndexOf(':');
            var state = colon < 0 ? string.Empty : token[..colon].Trim();
            var column = colon < 0 ? string.Empty : token[(colon + 1)..].Trim();
            if (state.Length == 0 || column.Length == 0)
                throw new InvalidOperationException(
                    $"'{MetadataKeys.StateMachine.TransitionActors}' entry '{token}' must be 'state:column'.");
            if (!stateSet.Contains(state))
                throw new InvalidOperationException(
                    $"'{MetadataKeys.StateMachine.TransitionActors}' names state '{state}', which is not in " +
                    $"'{MetadataKeys.StateMachine.States}'.");
            if (records.Any(r => string.Equals(r.Column, column, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"'{MetadataKeys.StateMachine.TransitionActors}' names column '{column}' twice.");
            records.Add(new TransitionActorRecord(stateSet.First(s => string.Equals(s, state, StringComparison.OrdinalIgnoreCase)), column));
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

    private static (string Value, string? Suffix) SplitOptionalSuffix(string value, char marker)
    {
        var index = value.IndexOf(marker);
        if (index < 0)
            return (value, null);

        var suffix = value[(index + 1)..].Trim();
        if (string.IsNullOrWhiteSpace(suffix) || value.IndexOf(marker, index + 1) >= 0)
            throw InvalidMetadata();

        return (value[..index].Trim(), suffix);
    }

    private static IEnumerable<string> SplitList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        return raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static InvalidOperationException InvalidMetadata() => new(InvalidMetadataMessage);
}
