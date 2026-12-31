using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Utils;
using System.Reflection;

namespace BifrostQL.Core.Schema;

/// <summary>
/// Refuses a profile whose metadata overlay widens the base rules for tenant isolation,
/// soft delete, visibility or authorization policy, unless the profile sets
/// <see cref="BifrostProfile.AllowWidening"/>. A caller can select any registered profile by
/// header or query parameter, so an overlay that relaxes a base rule would otherwise be a way
/// round it for every caller.
/// <para>
/// One function, called by every build of a profile's model (<see cref="ProfileModelCache"/>),
/// by the server's endpoint load and by <c>bifrost config-validate</c>, so the three cannot
/// disagree. It compares the base model with the profile's model built from the same read, key by
/// key, and accepts a difference only when it is a known tightening:
/// </para>
/// <list type="bullet">
/// <item>a table or column becomes hidden (<c>visibility: hidden</c>, or an excluded schema);</item>
/// <item><c>policy-read-deny</c>, <c>policy-write-deny</c> and <c>policy-self-deny</c> name every
/// column the base names, and possibly more;</item>
/// <item><c>policy-actions</c> keeps a subset of the base's action tokens;</item>
/// <item>a key absent from the base is added: <c>tenant-filter</c>, <c>auto-filter</c>,
/// <c>soft-delete</c>, <c>policy-read-deny</c>, <c>policy-write-deny</c>, <c>policy-self-deny</c>,
/// <c>policy-row-scope</c>, <c>policy-write-scope</c>, <c>read-requires</c>,
/// <c>write-requires</c>, <c>writable-values</c>, <c>policy-write-when</c>, <c>fk-requires</c>, and <c>policy-actions</c> on a table the base
/// leaves without any policy;</item>
/// <item><c>policy-default</c> is added as <c>deny</c>.</item>
/// </list>
/// A profile whose metadata stops a trail from following its table's <c>auto-filter</c> (a filter
/// added to the history table, or another history table) widens it.
/// Any other change to a tenant, soft-delete or policy key (including role lists, exemptions,
/// the admin role, deny mode and the tenant context key) counts as widening: fail closed.
/// </summary>
public static class ProfileOverlayGuard
{
    private static readonly string[] ProtectedKeys = ConstantsOf(typeof(MetadataKeys.Security))
        .Concat(ConstantsOf(typeof(MetadataKeys.Policy)))
        .Concat(ConstantsOf(typeof(MetadataKeys.SoftDelete)))
        // The refusal's wording, not a rule: a profile may word it its own way.
        .Where(key => !string.Equals(key, MetadataKeys.Policy.WriteRequiresMessage, StringComparison.OrdinalIgnoreCase)
                      && !string.Equals(key, MetadataKeys.Policy.WriteScopeMessage, StringComparison.OrdinalIgnoreCase)
                      && !string.Equals(key, MetadataKeys.Policy.WriteWhenCode, StringComparison.OrdinalIgnoreCase)
                      && !string.Equals(key, MetadataKeys.Policy.FkRequiresCode, StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static readonly HashSet<string> SupersetKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Policy.ReadDeny, MetadataKeys.Policy.WriteDeny, MetadataKeys.Policy.SelfDeny,
    };

    // Keys whose mere addition narrows: what they add is a filter or a requirement.
    private static readonly HashSet<string> AdditiveFilterKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Security.TenantFilter, MetadataKeys.Security.AutoFilter, MetadataKeys.SoftDelete.Column,
    };

    // Policy keys whose addition only narrows: a deny list, a row scope or a requirement. A table
    // with any policy key and no policy-actions denies every action to non-admins, so adding one of
    // these to an unrestricted table narrows it too. policy-actions is not here: added to a table
    // the base already restricts (a deny-all included), it grants.
    private static readonly HashSet<string> AdditivePolicyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Policy.ReadDeny, MetadataKeys.Policy.WriteDeny,
        MetadataKeys.Policy.RowScope, MetadataKeys.Policy.WriteScope, MetadataKeys.Policy.ReadRequires,
        MetadataKeys.Policy.WriteRequires, MetadataKeys.Policy.WritableValues, MetadataKeys.Policy.SelfDeny,
        MetadataKeys.Policy.WriteWhen, MetadataKeys.Policy.FkRequires,
    };

    /// <summary>
    /// Throws <see cref="ProfileOverlayWideningException"/> naming every widened rule when
    /// <paramref name="profileModel"/> relaxes <paramref name="baseModel"/> and
    /// <paramref name="profile"/> does not set <see cref="BifrostProfile.AllowWidening"/>.
    /// </summary>
    public static void EnsureTightensOnly(BifrostProfile profile, IDbModel baseModel, IDbModel profileModel)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        if (profile.AllowWidening)
            return;
        var widened = FindWidening(baseModel, profileModel);
        if (widened.Count == 0)
            return;
        throw new ProfileOverlayWideningException(
            $"Profile '{profile.Name}' metadata widens the base rules: {string.Join("; ", widened)}. " +
            "A profile overlay may only tighten tenant, soft-delete, visibility and policy rules; " +
            "set 'allowWidening: true' on the profile to allow it.");
    }

    /// <summary>Every rule <paramref name="profileModel"/> relaxes relative to <paramref name="baseModel"/>.</summary>
    public static IReadOnlyList<string> FindWidening(IDbModel baseModel, IDbModel profileModel)
    {
        if (baseModel is null) throw new ArgumentNullException(nameof(baseModel));
        if (profileModel is null) throw new ArgumentNullException(nameof(profileModel));

        var widened = new List<string>();

        foreach (var key in ProtectedKeys)
            CompareKey(":root", key, Value(baseModel.Metadata, key), Value(profileModel.Metadata, key),
                baseRestricted: true, widened);

        var profileTables = profileModel.Tables.Concat(profileModel.HiddenTables)
            .GroupBy(t => (StringNormalizer.Normalize(t.TableSchema), StringNormalizer.Normalize(t.DbName)))
            .ToDictionary(g => g.Key, g => g.First());
        var profileVisible = new HashSet<IDbTable>(profileModel.Tables);

        foreach (var baseTable in baseModel.Tables.Concat(baseModel.HiddenTables))
        {
            var name = $"{baseTable.TableSchema}.{baseTable.DbName}";
            if (!profileTables.TryGetValue(
                    (StringNormalizer.Normalize(baseTable.TableSchema), StringNormalizer.Normalize(baseTable.DbName)),
                    out var profileTable))
                continue;

            if (HistoryAutoFilterScope.For(baseModel, baseTable).IsActive
                && HistorySurface.ResolveReadTarget(profileModel, profileTable) is not null
                && !HistoryAutoFilterScope.For(profileModel, profileTable).IsActive)
                widened.Add($"{name} '{MetadataKeys.Security.AutoFilter}' scopes its history in the base and not in the profile");

            var baseHidden = baseModel.HiddenTables.Contains(baseTable);
            if (baseHidden && profileVisible.Contains(profileTable))
                widened.Add($"{name} is hidden in the base and published by the profile");

            bool baseRestricted;
            try
            {
                baseRestricted = PolicyConfigCollector.FromTable(baseTable).HasPolicy;
            }
            catch (Exception)
            {
                baseRestricted = true; // an unparseable base policy is restricted: fail closed
            }
            foreach (var key in ProtectedKeys)
            {
                // The action list of a policy-write-when the profile itself adds only narrows.
                if (string.Equals(key, MetadataKeys.Policy.WriteWhenActions, StringComparison.OrdinalIgnoreCase)
                    && Value(baseTable.Metadata, MetadataKeys.Policy.WriteWhen) is null)
                    continue;
                CompareKey(name, key, Value(baseTable.Metadata, key), Value(profileTable.Metadata, key),
                    baseRestricted, widened);
            }

            foreach (var baseColumn in baseTable.Columns)
            {
                if (!profileTable.ColumnLookup.TryGetValue(baseColumn.ColumnName, out var profileColumn))
                    continue;
                var columnName = $"{name}.{baseColumn.ColumnName}";
                if (IsHidden(baseColumn.Metadata) && !IsHidden(profileColumn.Metadata))
                    widened.Add($"{columnName} is hidden in the base and published by the profile");
                foreach (var key in ProtectedKeys)
                    CompareKey(columnName, key, Value(baseColumn.Metadata, key), Value(profileColumn.Metadata, key),
                        baseRestricted, widened);
            }
        }

        return widened;
    }

    private static void CompareKey(
        string where, string key, string? baseValue, string? profileValue, bool baseRestricted, List<string> widened)
    {
        if (string.Equals(baseValue, profileValue, StringComparison.Ordinal))
            return;

        if (baseValue is null)
        {
            if (AdditiveFilterKeys.Contains(key))
                return;
            if (AdditivePolicyKeys.Contains(key))
                return;
            if (string.Equals(key, MetadataKeys.Policy.Actions, StringComparison.OrdinalIgnoreCase) && !baseRestricted)
                return;
            if (string.Equals(key, MetadataKeys.Policy.Default, StringComparison.OrdinalIgnoreCase)
                && string.Equals(profileValue, "deny", StringComparison.OrdinalIgnoreCase))
                return;
        }
        else if (profileValue is not null)
        {
            if (SupersetKeys.Contains(key) && Tokens(baseValue).IsSubsetOf(Tokens(profileValue)))
                return;
            if (string.Equals(key, MetadataKeys.Policy.Actions, StringComparison.OrdinalIgnoreCase)
                && ActionTokens(profileValue).IsSubsetOf(ActionTokens(baseValue)))
                return;
        }

        widened.Add($"{where} '{key}' changes from {Describe(baseValue)} to {Describe(profileValue)}");
    }

    private static string Describe(string? value) => value is null ? "unset" : $"'{value}'";

    private static bool IsHidden(IDictionary<string, object?> metadata)
        => string.Equals(Value(metadata, MetadataKeys.Ui.Visibility), MetadataKeys.Ui.Hidden, StringComparison.OrdinalIgnoreCase);

    private static string? Value(IDictionary<string, object?> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var raw))
            return null;
        var text = raw?.ToString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static HashSet<string> Tokens(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(StringNormalizer.Normalize)
            .ToHashSet(StringComparer.Ordinal);

    // policy-actions tokens compared whole, bracket included (`delete[a,b]`), split at top level.
    private static HashSet<string> ActionTokens(string value)
    {
        try
        {
            return BracketGrammar.SplitTopLevel(value, ',', () => new FormatException(value))
                .Select(t => StringNormalizer.Normalize(t.Replace(" ", string.Empty)))
                .Where(t => t.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (FormatException)
        {
            // Unparseable: no token set to compare, so it cannot be shown to narrow.
            return new HashSet<string>(StringComparer.Ordinal) { Guid.NewGuid().ToString("N") };
        }
    }

    private static IEnumerable<string> ConstantsOf(Type type)
        => type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);
}

/// <summary>
/// A profile overlay widens a base tenant, soft-delete, visibility or policy rule, and the profile
/// does not set <see cref="BifrostProfile.AllowWidening"/>. The message names the profile and every
/// widened rule; it is operator-facing (startup, logs, <c>bifrost config-validate</c>), never sent
/// to a client.
/// </summary>
public sealed class ProfileOverlayWideningException(string message) : InvalidOperationException(message);
