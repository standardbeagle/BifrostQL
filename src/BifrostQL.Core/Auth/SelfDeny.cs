using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

/// <summary>
/// One <c>policy-self-deny</c> rule bound to the caller: the table's self column and the
/// caller's user id, coerced to that column's type. Built by
/// <see cref="Modules.PolicyMutationTransformer"/> for an update that writes a self-deny
/// column, enforced by <see cref="Modules.SelfDenyGuard"/>.
/// </summary>
internal sealed record SelfDenyRule(ColumnDto Column, object UserId);

/// <summary>
/// The SQL <c>policy-self-deny</c> compiles to. The one builder: the update's WHERE, the
/// write's probe and the <c>_can</c> projection all render it here, so they cannot drift.
/// </summary>
internal static class SelfDeny
{
    /// <summary>The refusal of an update that writes a self-deny column on the caller's own row.</summary>
    public const string DeniedMessage = "The caller may not change these fields on their own row.";

    /// <summary>
    /// "Not the caller's own row": <c>(col IS NULL OR col &lt;&gt; @uid)</c>. A NULL self column
    /// (a person who has never signed in) belongs to nobody, so it is never the caller's row;
    /// SQL's <c>NULL &lt;&gt; @uid</c> alone is unknown and would hide the row. The user id is a
    /// bound parameter; the column is the model's, escaped by the dialect, and qualified by
    /// <paramref name="tableAlias"/> when the statement reads the table under one.
    /// </summary>
    public static string RenderNotOwnRow(
        ColumnDto column, object userId, ISqlDialect dialect, SqlParameterCollection parameters, string? tableAlias = null)
    {
        var columnRef = string.IsNullOrEmpty(tableAlias)
            ? dialect.EscapeIdentifier(column.DbName)
            : $"{dialect.EscapeIdentifier(tableAlias)}.{dialect.EscapeIdentifier(column.DbName)}";
        var param = parameters.AddParameter(userId);
        var placeholder = DbParameterBinder.ComparisonPlaceholder(dialect, param.Name, column.DataType, userId);
        return $"({columnRef} IS NULL OR {columnRef} <> {placeholder})";
    }

    /// <summary>
    /// The caller's rule on <paramref name="table"/>: its self column and the caller's
    /// <c>user_id</c> coerced to it. Null when the table declares no self-deny columns or the
    /// self column is not on the table, and also when the caller's context holds no user id
    /// (<paramref name="missingUserId"/> then says so: the write path refuses that caller, the
    /// <c>_can</c> answer is false).
    /// </summary>
    public static SelfDenyRule? For(
        IDbModel model, IDbTable table, TablePolicy policy, IDictionary<string, object?> userContext, out bool missingUserId)
    {
        missingUserId = false;
        if (policy.SelfDenyColumns.Count == 0 || !table.ColumnLookup.TryGetValue(policy.SelfColumn, out var column))
            return null;
        if (!userContext.TryGetValue(MetadataKeys.Auth.DefaultUserIdContextKey, out var userId) || userId is null)
        {
            missingUserId = true;
            return null;
        }
        return new SelfDenyRule(column, ContextValueCoercer.Coerce(model.TypeMapper, table, policy.SelfColumn, userId));
    }
}
