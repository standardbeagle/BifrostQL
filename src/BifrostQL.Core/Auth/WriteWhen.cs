using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Auth;

/// <summary>
/// One table's <c>policy-write-when</c>: the condition its stored row must meet, the code a
/// refused write answers with, and whether it judges updates, deletes or both.
/// </summary>
internal sealed record WriteWhenRule(
    IReadOnlyList<RowConditionTerm> Condition, string Code, bool JudgesUpdate, bool JudgesDelete)
{
    public bool Judges(MutationType mutationType) => mutationType switch
    {
        MutationType.Update => JudgesUpdate,
        MutationType.Delete => JudgesDelete,
        _ => false,
    };

    public string Render(ISqlDialect dialect, SqlParameterCollection parameters, string? tableAlias = null)
        => RowCondition.Render(Condition, dialect, parameters, tableAlias);
}

/// <summary>
/// The reading of <c>policy-write-when</c>, <c>policy-write-when-code</c> and
/// <c>policy-write-when-actions</c>. The one parser: the model-load validator, the write path
/// (<see cref="WriteWhenGuard"/>) and the row's <c>_can</c> all call <see cref="For"/>.
/// </summary>
internal static class WriteWhen
{
    /// <summary>The refusal's sentence. The declared code says which rule it was.</summary>
    public const string RefusalMessage = "This record can no longer be changed this way.";

    /// <summary>Whether <paramref name="table"/> declares the rule (the hook gate).</summary>
    public static bool AppliesTo(IDbTable table)
        => !string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Policy.WriteWhen));

    /// <summary>
    /// The table's rule, or null when it declares none. Throws
    /// <see cref="InvalidOperationException"/> naming what is malformed; model load refuses such a
    /// table.
    /// </summary>
    public static WriteWhenRule? For(IDbModel model, IDbTable table)
        => AppliesTo(table) ? Memo.GetOrCompute(table, model, null, () => Build(model, table)) : null;

    // Parsed once per table: _can asks for it on every row it answers for.
    private static readonly MetadataMemo<WriteWhenRule> Memo = new();

    private static WriteWhenRule Build(IDbModel model, IDbTable table)
    {
        if (!table.KeyColumns.Any())
            throw new InvalidOperationException("the table has no primary key, so no write names the row to judge.");
        var condition = RowCondition.Resolve(model.TypeMapper, table, MetadataKeys.Policy.WriteWhen,
            table.GetMetadataValue(MetadataKeys.Policy.WriteWhen));
        var code = DeclaredRefusalCode.Parse(MetadataKeys.Policy.WriteWhenCode,
            table.GetMetadataValue(MetadataKeys.Policy.WriteWhenCode));
        var (update, delete) = Actions(table.GetMetadataValue(MetadataKeys.Policy.WriteWhenActions));
        return new WriteWhenRule(condition, code, update, delete);
    }

    private static (bool Update, bool Delete) Actions(string? raw)
    {
        if (raw is null)
            return (true, true);
        var (update, delete) = (false, false);
        foreach (var action in PolicyConfigCollector.SplitList(raw))
        {
            if (string.Equals(action, "update", StringComparison.OrdinalIgnoreCase))
                update = true;
            else if (string.Equals(action, "delete", StringComparison.OrdinalIgnoreCase))
                delete = true;
            else
                throw new InvalidOperationException(
                    $"{MetadataKeys.Policy.WriteWhenActions} action '{action}' must be 'update' or 'delete'.");
        }
        if (!update && !delete)
            throw new InvalidOperationException($"{MetadataKeys.Policy.WriteWhenActions} must list update, delete or both.");
        return (update, delete);
    }
}
