namespace BifrostQL.Core.Auth;

/// <summary>
/// Pure-data state-machine definition parsed from table metadata.
/// </summary>
public sealed record StateMachineDefinition
{
    public string StateColumn { get; }
    public string InitialState { get; }
    public IReadOnlySet<string> States { get; }
    public IReadOnlySet<StateMachineTransition> Transitions { get; }

    /// <summary>
    /// The <c>transition-actors</c> records: each names a state and the column in which
    /// BifrostQL keeps the audit actors who moved the row into it. Empty when none is declared.
    /// </summary>
    public IReadOnlyList<TransitionActorRecord> ActorRecords { get; init; } = Array.Empty<TransitionActorRecord>();

    /// <summary>The record kept in <paramref name="column"/>, or null when the column records nothing.</summary>
    public TransitionActorRecord? RecordIn(string column)
        => ActorRecords.FirstOrDefault(r => string.Equals(r.Column, column, StringComparison.OrdinalIgnoreCase));

    public StateMachineDefinition(
        string stateColumn,
        string initialState,
        IEnumerable<string> states,
        IEnumerable<StateMachineTransition> transitions)
    {
        StateColumn = NormalizeRequired(stateColumn, nameof(stateColumn));
        InitialState = NormalizeRequired(initialState, nameof(initialState));
        States = new HashSet<string>(
            states.Select(s => NormalizeRequired(s, nameof(states))),
            StringComparer.OrdinalIgnoreCase);
        Transitions = new HashSet<StateMachineTransition>(transitions);

        if (States.Count == 0 || !States.Contains(InitialState) || Transitions.Count == 0)
            throw new ArgumentException("Invalid state-machine metadata.");
    }

    private static string NormalizeRequired(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Invalid state-machine metadata.", parameterName);

        return value.Trim();
    }
}

/// <summary>
/// Allowed transition between two states. Required roles and event name are
/// optional; enforcement and publication happen in later pipeline tasks.
/// </summary>
public sealed record StateMachineTransition
{
    public string From { get; }
    public string To { get; }
    public IReadOnlySet<string> RequiredRoles { get; }
    public string? OnEvent { get; }

    /// <summary>
    /// The columns naming who may not take this transition (<c>transition-not-by</c>): a
    /// <c>populate: created-by</c> column holding the row's author, or a
    /// <c>transition-actors</c> column holding everyone who moved the row into the from state.
    /// Every listed column must clear the caller. Empty when unrestricted.
    /// </summary>
    public IReadOnlyList<string> DistinctActorColumns { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The sentence a caller refused by <see cref="DistinctActorColumns"/> is told when a listed
    /// column names them (<c>transition-not-by-messages</c>). Null keeps the generic denial.
    /// </summary>
    public string? NotByMessage { get; init; }

    public StateMachineTransition(
        string from,
        string to,
        IEnumerable<string>? requiredRoles = null,
        string? onEvent = null)
    {
        From = NormalizeRequired(from, nameof(from));
        To = NormalizeRequired(to, nameof(to));
        RequiredRoles = new HashSet<string>(
            (requiredRoles ?? Enumerable.Empty<string>())
                .Where(role => !string.IsNullOrWhiteSpace(role))
                .Select(role => role.Trim()),
            StringComparer.OrdinalIgnoreCase);
        OnEvent = string.IsNullOrWhiteSpace(onEvent) ? null : onEvent.Trim();
    }

    private static string NormalizeRequired(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Invalid state-machine metadata.", parameterName);

        return value.Trim();
    }
}

/// <summary>
/// One <c>transition-actors</c> entry: <see cref="Column"/> holds, as a JSON array, the audit
/// actors who moved the row into <see cref="State"/>.
/// </summary>
public sealed record TransitionActorRecord(string State, string Column);
