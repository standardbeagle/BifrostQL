using System.Globalization;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.StateAudit;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Enforces table-level state-machine metadata on insert and update mutations. States are compared
/// ignoring case, and an allowed write stores the spelling <c>states</c> declares.
/// </summary>
public sealed class StateMachineMutationTransformer : IMutationTransformer, IModuleNamed
{
    /// <summary>The generic refusal of a state transition. Names no row, column or rule.</summary>
    public const string InvalidTransitionMessage = "State transition is not permitted.";

    /// <summary>
    /// The refusal of an update that writes nothing but a <c>transition-actors</c> column, which
    /// only BifrostQL writes.
    /// </summary>
    public const string RecordOnlyWriteMessage =
        "The update writes only a field the server records. Leave it out and send the fields to change.";

    private readonly PolicyEvaluator _evaluator = new();

    public string ModuleName => "state-machine";

    // Security range, after policy action/column checks.
    public int Priority => 2;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
    {
        if (table is null) throw new ArgumentNullException(nameof(table));
        return mutationType is MutationType.Insert or MutationType.Update
            && StateMachineConfigCollector.FromTable(table) is not null;
    }

    /// <summary>
    /// A <c>transition-not-by</c> rule reads the row's author, and a <c>transition-actors</c>
    /// record is read and extended, inside the write's transaction.
    /// </summary>
    public bool RequiresWriteTransaction(IDbTable table)
        => StateMachineConfigCollector.FromTable(table) is { } definition
           && (definition.ActorRecords.Count > 0 || definition.Transitions.Any(t => t.DistinctActorColumns.Count > 0));

    /// <summary>
    /// A batch's updates may be judged before the first is written: their rows are read and locked
    /// together, and asked about again around each statement (<see cref="StateRunGuard"/>). An insert
    /// reads nothing.
    /// </summary>
    public bool ChecksBatchBeforeWriting(IDbTable table) => true;

    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
        => TransformCoreAsync(table, mutationType, data, context);

    private async ValueTask<MutationTransformResult> TransformCoreAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        if (table is null) throw new ArgumentNullException(nameof(table));
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (context is null) throw new ArgumentNullException(nameof(context));

        var definition = StateMachineConfigCollector.FromTable(table);
        if (definition is null)
            return Allowed(mutationType, data);

        // A record column is BifrostQL's: no client value reaches it on any write, whoever sends it.
        if (DropRecordColumns(table, definition, data) && mutationType == MutationType.Update && !WritesNonKeyColumn(table, data))
            return Denied(mutationType, data, RecordOnlyWriteMessage, BifrostExecutionError.ColumnReadOnlyCode);

        if (!TryGetValue(data, definition.StateColumn, out var newStateValue))
        {
            // An insert that omits the state starts in the initial state (the column's default).
            if (mutationType == MutationType.Insert)
                RecordInsert(definition, data, definition.InitialState, context);
            return Allowed(mutationType, data);
        }

        var newState = newStateValue?.ToString();
        if (string.IsNullOrWhiteSpace(newState) || !definition.States.Contains(newState))
            return Denied(mutationType, data);

        if (mutationType == MutationType.Insert)
        {
            if (!string.Equals(newState, definition.InitialState, StringComparison.OrdinalIgnoreCase))
                return Denied(mutationType, data);
            StoreDeclaredSpelling(table, definition, data, newState, context);
            RecordInsert(definition, data, newState, context);
            return Allowed(mutationType, data);
        }

        if (!TryGetValue(context.CurrentRow, definition.StateColumn, out var currentStateValue))
            return Denied(mutationType, data);

        var currentState = currentStateValue?.ToString();
        if (string.IsNullOrWhiteSpace(currentState))
            return Denied(mutationType, data);

        // From here on the update is allowed against the state it was validated on, so the
        // UPDATE must still find the row in THAT state: a concurrent transition between the
        // locked load and this write (or a dialect without a row lock) otherwise lets the
        // write land on a state it was never validated against. Same-state writes carry
        // the guard too — writing "open" over a row that just moved to "review" is a
        // review->open transition nobody validated.
        if (string.Equals(currentState.Trim(), newState.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            StoreDeclaredSpelling(table, definition, data, newState, context);
            return AllowedFromState(table, mutationType, data, definition.StateColumn, currentStateValue);
        }

        var transition = definition.Transitions.FirstOrDefault(t =>
            string.Equals(t.From, currentState.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.To, newState.Trim(), StringComparison.OrdinalIgnoreCase));

        if (transition is null)
            return Denied(mutationType, data);

        var identity = StateMachineRoleGate.BuildIdentity(context.UserContext);
        if (!StateMachineRoleGate.CanUseTransition(transition, identity, _evaluator, PolicyConfigCollector.AdminRoleOf(table)))
            return Denied(mutationType, data);

        // A transition names its row by the full key. One missing component means the row
        // cannot be identified to the observers, so the transition is refused, not reported
        // against a partial key.
        if (TryResolveEntityKey(table, data) is not { } entityKey)
            return Denied(mutationType, data);

        var entering = definition.ActorRecords
            .Where(r => string.Equals(r.State, newState.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (transition.DistinctActorColumns.Count > 0 || entering.Length > 0)
        {
            var actor = TransitionActors.ActorText(context.Model, context.UserContext);
            var columns = transition.DistinctActorColumns.Concat(entering.Select(r => r.Column))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var row = context.LockedRow ?? await context.LoadRowForUpdateAsync(table, columns, entityKey);
            if (row is null)
                return Denied(mutationType, data);
            object? Read(string column) => row.TryGetValue(column, out var value) ? value : null;

            switch (TransitionActors.Judge(definition, transition, Read, actor))
            {
                case NotByVerdict.NamesCaller:
                    return Denied(mutationType, data, transition.NotByMessage ?? InvalidTransitionMessage);
                case NotByVerdict.Unknown:
                    return Denied(mutationType, data);
            }

            // The caller moves the row into a recorded state: they join the record. A missing
            // record stays missing, since the earlier entrants are unknown, and so does one a
            // caller with no audit actor enters.
            foreach (var record in entering)
            {
                var actors = TransitionActors.ParseRecord(Read(record.Column));
                data[record.Column] = actors is null || actor is null
                    ? null
                    : TransitionActors.Serialize(actors.Any(a => SameActor(a, actor)) ? actors : actors.Append(actor));
            }
        }

        var audit = StateAuditConfig.For(table);
        // A host that replaced the hook set without the audit writer would commit unrecorded.
        if (audit.InTransaction
            && (context.Services?.GetService(typeof(InTransactionMutationHooks)) as InTransactionMutationHooks)?.Has<StateAuditMutationHook>() != true)
            return Denied(mutationType, data, StateAuditMutationHook.NotRecordedMessage, code: null);
        string? reason = null;
        if (audit.InTransaction && TransitionReason.Read(audit, context, out reason) is { } refusal)
            return Denied(mutationType, data, refusal, BifrostExecutionError.InvalidValueCode);

        StoreDeclaredSpelling(table, definition, data, newState, context);

        var info = new StateTransitionInfo(
            context.Model,
            table,
            entityKey,
            DeclaredSpelling(definition, currentState.Trim()),
            DeclaredSpelling(definition, newState),
            identity.Id,
            transition.OnEvent ?? "StateTransitioned")
        {
            Reason = reason,
        };
        if (audit.InTransaction)
            context.MutationState[StateTransitionInfo.MutationStateKey] = info;

        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            AdditionalFilter = TableFilterFactory.Equals(table, definition.StateColumn, currentStateValue),
            ConflictOnNoRows = true,
            StateTransition = info,
        };
    }

    /// <summary>
    /// <paramref name="state"/> as <c>states</c> spells it, or as given when it is not declared (a
    /// stored state the configuration no longer lists).
    /// </summary>
    private static string DeclaredSpelling(StateMachineDefinition definition, string state)
        => definition.States.FirstOrDefault(s => string.Equals(s, state, StringComparison.OrdinalIgnoreCase)) ?? state;

    /// <summary>
    /// Replaces the state an allowed write sends with its declared spelling, so a case-sensitive
    /// filter, CHECK constraint or reader of the column still matches it. A lookup-enum column is
    /// left alone: it is sent by enum name, and the enum transformer stores the lookup row's value,
    /// which the foreign key names.
    /// </summary>
    private static void StoreDeclaredSpelling(
        IDbTable table, StateMachineDefinition definition, Dictionary<string, object?> data, string state,
        MutationTransformContext context)
    {
        if (data[definition.StateColumn] is not string
            || context.Model.EnumColumns?.TryGetEnumType(table, definition.StateColumn, out _) == true)
            return;
        data[definition.StateColumn] = DeclaredSpelling(definition, state);
    }

    /// <summary>
    /// Removes every <c>transition-actors</c> column the client sent. True when one was sent.
    /// </summary>
    private static bool DropRecordColumns(IDbTable table, StateMachineDefinition definition, Dictionary<string, object?> data)
    {
        if (definition.ActorRecords.Count == 0)
            return false;
        var dropped = false;
        foreach (var key in data.Keys.ToArray())
        {
            if (definition.RecordIn(key) is not null
                || (table.GraphQlLookup.TryGetValue(key, out var column) && definition.RecordIn(column.DbName) is not null))
            {
                data.Remove(key);
                dropped = true;
            }
        }
        return dropped;
    }

    private static bool WritesNonKeyColumn(IDbTable table, Dictionary<string, object?> data)
        => data.Keys.Any(k => !table.KeyColumns.Any(c => string.Equals(c.ColumnName, k, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// An insert starts every record: the caller alone for a record of the state the row starts
    /// in (missing when the caller has no audit actor), and an empty list for any other state.
    /// </summary>
    private static void RecordInsert(
        StateMachineDefinition definition, Dictionary<string, object?> data, string state, MutationTransformContext context)
    {
        if (definition.ActorRecords.Count == 0)
            return;
        var actor = TransitionActors.ActorText(context.Model, context.UserContext);
        foreach (var record in definition.ActorRecords)
        {
            data[record.Column] = !string.Equals(record.State, state, StringComparison.OrdinalIgnoreCase)
                ? TransitionActors.Serialize(Array.Empty<string>())
                : actor is null ? null : TransitionActors.Serialize(new[] { actor });
        }
    }

    /// <summary>
    /// Whether two actor spellings name one person. Uuids and numbers compare as values and
    /// everything else ignoring case: an IdP may issue the subject in another case than the
    /// column reads back, a numeric claim may be 42.0 where the column reads back 42 (or a double
    /// 1E+17 where it reads back 100000000000000000), and
    /// erring toward "same" refuses a transition rather than allowing self-approval. Both sides
    /// are invariant-culture text, so numbers parse with the invariant culture. A side in exponent
    /// form is a formatted double, rounded to 17 significant places ("1.2345678901234568E+17" for
    /// the stored 123456789012345678), so the pair compares as doubles: as decimals they differ.
    /// </summary>
    internal static bool SameActor(string author, string actor)
    {
        if (Guid.TryParse(author, out var authorId) && Guid.TryParse(actor, out var actorId))
            return authorId == actorId;
        if ((IsExponentForm(author) || IsExponentForm(actor))
            && double.TryParse(author, NumberStyles.Float, CultureInfo.InvariantCulture, out var authorDouble)
            && double.TryParse(actor, NumberStyles.Float, CultureInfo.InvariantCulture, out var actorDouble))
            return authorDouble == actorDouble;
        if (decimal.TryParse(author, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var authorNumber)
            && decimal.TryParse(actor, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var actorNumber))
            return authorNumber == actorNumber;
        return string.Equals(author.Trim(), actor.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExponentForm(string value) => value.Contains('E') || value.Contains('e');

    private static bool TryGetValue(
        IReadOnlyDictionary<string, object?>? data,
        string key,
        out object? value)
    {
        value = null;
        return data is not null && data.TryGetValue(key, out value);
    }

    private static MutationTransformResult Allowed(MutationType mutationType, Dictionary<string, object?> data) =>
        new()
        {
            MutationType = mutationType,
            Data = data,
        };

    /// <summary>
    /// An allowed update re-checked at write time: <c>state = the loaded state</c> is ANDed
    /// into the UPDATE, and zero affected rows is a CONFLICT (the row left that state, or
    /// vanished, after it was read) rather than a silent no-op.
    /// </summary>
    private static MutationTransformResult AllowedFromState(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data,
        string stateColumn, object? loadedState) =>
        new()
        {
            MutationType = mutationType,
            Data = data,
            AdditionalFilter = TableFilterFactory.Equals(table, stateColumn, loadedState),
            ConflictOnNoRows = true,
        };

    /// <summary>
    /// Refuses the write. The default code is the one of a rule the stored row fails, for every
    /// transition refusal alike, so the code tells a caller no more than the message does. Null
    /// only for a fault of the host's.
    /// </summary>
    private static MutationTransformResult Denied(
        MutationType mutationType, Dictionary<string, object?> data, string message = InvalidTransitionMessage,
        string? code = BifrostExecutionError.ValidationFailedCode) =>
        new()
        {
            MutationType = mutationType,
            Data = data,
            Errors = new[] { message },
            ErrorCode = code,
        };

    private static Dictionary<string, object?>? TryResolveEntityKey(IDbTable table, Dictionary<string, object?> data)
    {
        var key = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.KeyColumns)
        {
            if (!data.TryGetValue(column.ColumnName, out var value) || value is null)
                return null;
            key[column.ColumnName] = value;
        }

        return key;
    }
}
