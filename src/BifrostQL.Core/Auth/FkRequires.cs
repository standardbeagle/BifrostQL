using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Auth;

/// <summary>
/// What one foreign key's <c>fk-requires</c> asks of the row it references, and the code a
/// refused write answers with. <see cref="Condition"/> includes "not soft-deleted" when the
/// parent table soft-deletes.
/// </summary>
internal sealed record FkRequiresRule(IReadOnlyList<RowConditionTerm> Condition, string Code)
{
    public string Render(ISqlDialect dialect, SqlParameterCollection parameters)
        => RowCondition.Render(Condition, dialect, parameters);
}

/// <summary>
/// The reading of <c>fk-requires</c> and <c>fk-requires-code</c>, declared on a foreign key's
/// child column. The one parser: the model-load validator and the write path
/// (<see cref="Modules.TenantForeignKeyMutationTransformer"/>) both call <see cref="For"/>.
/// </summary>
internal static class FkRequires
{
    /// <summary>The refusal's sentence. The declared code says which reference it was.</summary>
    public const string RefusalMessage = "A referenced row can no longer be used.";

    /// <summary>The database foreign keys of <paramref name="table"/> that include <paramref name="column"/>.</summary>
    public static IReadOnlyList<TableLinkDto> ForeignKeysOf(IDbTable table, ColumnDto column)
        => table.SingleLinks.Values
            .Where(link => link.RelationshipKind == TableLinkRelationshipKind.ForeignKey && link.ChildIds.Contains(column))
            .ToList();

    /// <summary>The child columns of <paramref name="link"/> that declare the rule (model load allows one).</summary>
    public static IEnumerable<ColumnDto> DeclaringColumns(TableLinkDto link)
        => link.RelationshipKind == TableLinkRelationshipKind.ForeignKey
            ? link.ChildIds.Where(column => column.GetMetadataValue(MetadataKeys.Policy.FkRequires) is not null)
            : Enumerable.Empty<ColumnDto>();

    /// <summary>Whether <paramref name="link"/> declares the rule (the hook gate).</summary>
    public static bool AppliesTo(TableLinkDto link) => DeclaringColumns(link).Any();

    /// <summary>
    /// The rule on <paramref name="link"/>, or null when it declares none. Throws
    /// <see cref="InvalidOperationException"/> naming what is malformed; model load refuses such a
    /// column.
    /// </summary>
    public static FkRequiresRule? For(IDbModel model, TableLinkDto link)
    {
        if (DeclaringColumns(link).FirstOrDefault() is not { } column)
            return null;

        var parent = link.ParentTable;
        var condition = RowCondition.Resolve(model.TypeMapper, parent, MetadataKeys.Policy.FkRequires,
            column.GetMetadataValue(MetadataKeys.Policy.FkRequires));
        var code = DeclaredRefusalCode.Parse(MetadataKeys.Policy.FkRequiresCode,
            column.GetMetadataValue(MetadataKeys.Policy.FkRequiresCode));
        if (parent.GetMetadataValue(MetadataKeys.SoftDelete.Column) is { } deleted
            && parent.ColumnLookup.TryGetValue(deleted, out var deletedColumn))
            condition = condition.Append(new RowConditionTerm(deletedColumn, RowConditionOperator.IsNull, null)).ToList();
        return new FkRequiresRule(condition, code);
    }
}
