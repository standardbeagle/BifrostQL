using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.StateAudit;

/// <summary>
/// The reason a caller gives for a state transition, on a table whose <c>state-audit-columns</c>
/// store one: the <c>_transitionReason</c> argument of the table's mutation fields, or the
/// <see cref="UserContextKey"/> entry host code puts in the user context. It is stored in the
/// transition's audit row and appears in no error.
/// </summary>
public sealed class TransitionReason : IModuleApi
{
    /// <summary>The mutation-field argument that carries the reason.</summary>
    public const string Argument = "_transitionReason";

    /// <summary>The module-argument key the captured argument is stored under.</summary>
    public const string ContextKey = "transition_reason";

    /// <summary>
    /// The user-context key host code sets a reason under, for a write it makes itself (a workflow
    /// endpoint). The argument, when sent, is used instead.
    /// </summary>
    public const string UserContextKey = "bifrost:transition-reason";

    /// <summary>The longest reason accepted, or the audit column's own length when that is shorter.</summary>
    public const int MaxLength = 2000;

    public string ModuleName => MetadataKeys.StateMachine.Audit;

    public IEnumerable<ModuleArgument> GetQueryArguments(IDbTable table) => Array.Empty<ModuleArgument>();

    public IEnumerable<ModuleArgument> GetMutationArguments(IDbTable table)
    {
        if (StateAuditConfig.For(table).ReasonColumn is null)
            yield break;
        yield return new ModuleArgument(Argument, "String", ContextKey,
            "The caller's reason for the state transitions this write makes, stored in their audit rows.");
    }

    /// <summary>
    /// The reason alone out of a field's module arguments, for a write path that takes no other
    /// (an update, a save): <c>_hardDelete</c> keeps meaning a delete's own argument.
    /// </summary>
    internal static IReadOnlyDictionary<string, object?> ArgumentsOf(IReadOnlyDictionary<string, object?> moduleArguments)
        => moduleArguments.TryGetValue(ContextKey, out var reason)
            ? new Dictionary<string, object?> { [ContextKey] = reason }
            : ModuleApiRegistry.EmptyArguments;

    /// <summary>
    /// Reads the reason for a transition <paramref name="audit"/> records. Returns the refusal
    /// when it is too long, or when the audit column needs one and none was sent; the refusal
    /// never repeats the reason.
    /// </summary>
    internal static string? Read(StateAuditConfig audit, MutationTransformContext context, out string? reason)
    {
        reason = null;
        if (audit.ReasonColumn is not { } name
            || audit.FindTarget(context.Model) is not { } target
            || !target.ColumnLookup.TryGetValue(name, out var column))
            return null;

        var raw = context.ModuleArguments.TryGetValue(ContextKey, out var argument) ? argument
            : context.UserContext.TryGetValue(UserContextKey, out var supplied) ? supplied
            : null;
        var text = raw as string;
        if (string.IsNullOrWhiteSpace(text))
            return column.RequiresInsertValue ? $"This change needs a reason. Send it in {Argument}." : null;

        var limit = Math.Min(MaxLength,
            column.CharacterMaxLength ?? DeclaredTypeFacts.CharacterMaxLength(column.DataType) ?? MaxLength);
        if (TextLength.Measure(text, column.TextLengthUnit) > limit)
            return $"The reason is too long. It can hold at most {limit} characters.";
        reason = text;
        return null;
    }
}
