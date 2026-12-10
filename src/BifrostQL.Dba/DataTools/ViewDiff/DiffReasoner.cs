using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.DataTools.ViewDiff;

/// <summary>
/// Why the API's view of a table differs from the database's (spec G2), read from the table's
/// metadata rules and the row's own raw values, never guessed from the shape of the difference.
/// </summary>
public static class DiffReasoner
{
    public const string SoftDeleted = "soft-deleted", TenantFilter = "tenant-filter", PolicyFilter = "policy-filter", Unknown = "unknown";
    public const string Hidden = "hidden", Renamed = "renamed", Label = "label";

    /// <summary>The effect the desktop host's tenant rule has: it sends no tenant, so the API refuses the table.</summary>
    public const string TenantRefusalEffect = "The API refuses this table without a tenant, and the desktop app sends none.";

    /// <summary>
    /// Why a raw row is missing from the API. <paramref name="rawRow"/> holds the row's raw
    /// values by DB column name. A row whose soft-delete column is set is soft-deleted; a
    /// tenant-filtered table hides rows outside the caller's tenant; a policy row scope or auto
    /// filter hides rows outside the caller's scope; anything else is unknown.
    /// </summary>
    public static string RowReason(IDbTable apiTable, IReadOnlyDictionary<string, object?> rawRow)
    {
        if (apiTable.GetMetadataValue(MetadataKeys.SoftDelete.Column) is { Length: > 0 } softDelete
            && rawRow.TryGetValue(softDelete, out var deleted) && deleted is not null and not DBNull)
            return SoftDeleted;
        if (apiTable.GetMetadataValue(MetadataKeys.Security.TenantFilter) is { Length: > 0 })
            return TenantFilter;
        if (apiTable.GetMetadataValue(MetadataKeys.Policy.RowScope) is { Length: > 0 }
            || apiTable.GetMetadataValue(MetadataKeys.Security.AutoFilter) is { Length: > 0 }
            || apiTable.GetMetadataValue(MetadataKeys.Policy.ReadDeny) is { Length: > 0 }
            || apiTable.GetMetadataValue(MetadataKeys.Policy.ReadRequires) is { Length: > 0 })
            return PolicyFilter;
        return Unknown;
    }

    /// <summary>
    /// How the API shows a raw column: <c>hidden</c> (not served), <c>renamed</c> (served under
    /// another field name), <c>label</c> (shown under a label), or null (as is).
    /// </summary>
    public static (DbaViewDiffApiColumn? Api, string? Reason) ColumnReason(IDbTable? apiTable, ColumnDto rawColumn)
    {
        var api = apiTable is null ? null : DataToolsModel.FindColumn(apiTable, rawColumn.DbName);
        if (api is null || DataToolsModel.IsHidden(api))
            return (null, Hidden);
        var label = DataToolsModel.Label(api);
        var shown = new DbaViewDiffApiColumn(api.GraphQlName, label);
        // Case alone is not a rename: the API camel-cases PascalCase columns (ProductId → productId),
        // which put "Renamed in API" on nearly every column of a PascalCase schema.
        if (!string.Equals(api.GraphQlName, rawColumn.DbName, StringComparison.OrdinalIgnoreCase))
            return (shown, Renamed);
        return (shown, label is null ? null : Label);
    }

    /// <summary>The rules on the table that shape what the API serves, each with its effect in a sentence.</summary>
    public static IReadOnlyList<DbaAppliedRule> AppliedRules(IDbModel apiModel, IDbTable? apiTable)
    {
        var rules = new List<DbaAppliedRule>();
        if (apiTable is null)
        {
            rules.Add(new DbaAppliedRule(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden, "The API does not serve this table."));
            return rules;
        }
        if (DataToolsModel.IsHidden(apiModel, apiTable))
            rules.Add(new DbaAppliedRule(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden, "The API does not serve this table."));
        if (apiTable.GetMetadataValue(MetadataKeys.SoftDelete.Column) is { Length: > 0 } softDelete)
            rules.Add(new DbaAppliedRule(MetadataKeys.SoftDelete.Column, softDelete, $"Rows with a {softDelete} value are left out of the API."));
        if (apiTable.GetMetadataValue(MetadataKeys.Security.TenantFilter) is { Length: > 0 } tenant)
            rules.Add(new DbaAppliedRule(MetadataKeys.Security.TenantFilter, tenant, TenantRefusalEffect));
        foreach (var key in new[] { MetadataKeys.Policy.RowScope, MetadataKeys.Security.AutoFilter, MetadataKeys.Policy.ReadDeny, MetadataKeys.Policy.ReadRequires })
        {
            if (apiTable.GetMetadataValue(key) is { Length: > 0 } value)
                rules.Add(new DbaAppliedRule(key, value, "The API shows only the rows the caller's identity is allowed to read."));
        }
        var hidden = apiTable.Columns.Where(DataToolsModel.IsHidden).Select(c => c.DbName).ToList();
        if (hidden.Count > 0)
            rules.Add(new DbaAppliedRule(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden,
                $"The API does not serve {string.Join(", ", hidden)}."));
        return rules;
    }
}
