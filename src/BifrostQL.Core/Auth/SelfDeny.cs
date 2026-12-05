using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

/// <summary>
/// One <c>policy-self-deny</c> rule bound to the caller: the table's self column and the
/// caller's user id, coerced to that column's type. Built by
/// <see cref="Modules.PolicyMutationTransformer"/> for an update that writes a self-deny
/// column or the self column, enforced by <see cref="Modules.SelfDenyGuard"/>.
/// <para><see cref="JudgesStoredRow"/>: the update writes a self-deny column, so the stored row
/// must not be the caller's own. <see cref="JudgesNewOwner"/>: the update writes the self column
/// itself, so the value it writes must not be the caller's id. Without the second half a caller
/// could set a row's denied fields while it belonged to nobody (or give their own row away
/// first) and then bind it to themselves.</para>
/// </summary>
internal sealed record SelfDenyRule(ColumnDto Column, object UserId)
{
    /// <summary>The update writes a self-deny column: the stored row must not be the caller's own.</summary>
    public bool JudgesStoredRow { get; init; } = true;

    /// <summary>The update writes the (non-key) self column: its new value must not be the caller's id.</summary>
    public bool JudgesNewOwner { get; init; }
}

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
        var placeholder = DbParameterBinder.ComparisonPlaceholder(dialect, param.Name, column.ParameterDataType, userId);
        return $"({columnRef} IS NULL OR {columnRef} <> {placeholder})";
    }

    /// <summary>
    /// The predicate an update carries for <paramref name="rule"/>: "not the caller's own row"
    /// over the stored row when the update writes a self-deny column, and "the self column's new
    /// value is not the caller's id" when it writes the self column (a NULL new value is
    /// nobody's). The new value is a bound parameter compared in SQL, so it follows the column's
    /// collation exactly as the stored-row comparison does.
    /// </summary>
    public static string RenderUpdatePredicate(
        SelfDenyRule rule, IReadOnlyDictionary<string, object?> data, ISqlDialect dialect, SqlParameterCollection parameters)
    {
        var parts = new List<string>(2);
        if (rule.JudgesStoredRow)
            parts.Add(RenderNotOwnRow(rule.Column, rule.UserId, dialect, parameters));
        if (rule.JudgesNewOwner && TryGetValue(data, rule.Column.DbName, out var value) && value is not null)
        {
            var newValue = parameters.AddParameter(value);
            var uid = parameters.AddParameter(rule.UserId);
            parts.Add($"({DbParameterBinder.ComparisonPlaceholder(dialect, newValue.Name, rule.Column.ParameterDataType, value)} <> " +
                      $"{DbParameterBinder.ComparisonPlaceholder(dialect, uid.Name, rule.Column.ParameterDataType, rule.UserId)})");
        }
        return parts.Count == 0 ? "1 = 1" : string.Join(" AND ", parts);
    }

    /// <summary>True when <paramref name="data"/> writes <paramref name="column"/> (names compare case-insensitively).</summary>
    internal static bool TryGetValue(IReadOnlyDictionary<string, object?> data, string column, out object? value)
    {
        foreach (var (key, v) in data)
        {
            if (string.Equals(key, column, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }
        value = null;
        return false;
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
