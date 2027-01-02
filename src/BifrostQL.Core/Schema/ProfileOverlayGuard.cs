using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Schema;

/// <summary>
/// Refuses a profile whose metadata overlay changes a base rule it may not change, unless the
/// profile sets <see cref="BifrostProfile.AllowWidening"/>. A caller can select any registered
/// profile by header or query parameter, so an overlay that relaxes a base rule would otherwise be
/// a way round it for every caller.
/// <para>
/// One function, called by every build of a profile's model (<see cref="ProfileModelCache"/>),
/// by the server's endpoint load and by <c>bifrost config-validate</c>, so the three cannot
/// disagree. It compares every key of the base model with the profile's model built from the same
/// read. The keys an overlay may change are named here; a difference in any other key is refused,
/// so a new metadata key is protected until it is added to a list. An overlay may:
/// </para>
/// <list type="bullet">
/// <item>set or replace a presentation key (<c>label</c>, <c>description</c>,
/// <c>display-format</c>, <c>display-format-preview</c>, <c>chat-tool-description</c>), the wording
/// or code of a refusal;</item>
/// <item>hide a table or column (<c>visibility: hidden</c>, or more schemas in
/// <c>schema-excluded</c>), which also drops the <c>eav-*</c> keys of a hidden table's meta table;</item>
/// <item>name more columns in <c>policy-read-deny</c>, <c>policy-write-deny</c> and
/// <c>policy-self-deny</c>;</item>
/// <item>keep some, not none, of the base's tokens in <c>policy-actions</c>, <c>chat-connector</c> and
/// <c>chat-plan-operations</c>;</item>
/// <item>add, where the base sets none: <c>tenant-filter</c>, <c>auto-filter</c>,
/// <c>concurrency-token</c>, <c>policy-read-deny</c>, <c>policy-write-deny</c>,
/// <c>policy-self-deny</c>, <c>policy-row-scope</c>, <c>policy-write-scope</c>,
/// <c>read-requires</c>, <c>write-requires</c>, <c>writable-values</c>, <c>policy-write-when</c>,
/// <c>fk-requires</c>, the chat table keys, <c>soft-delete</c> on a
/// table the base gives no <c>history</c> and no <c>emit-events</c> (a soft delete is recorded as an
/// update), <c>policy-actions</c> on a table the base leaves without any policy, the
/// <c>polymorphic-*</c> keys on such a table over columns the base neither hides nor encrypts, and
/// the chat connector keys on a table the base gives no <c>chat-connector</c>;</item>
/// <item>set <c>policy-default: deny</c>, over <c>allow</c> too;</item>
/// <item>give <c>grpc-write</c> any value but <c>enabled</c>, which closes the gRPC write methods.</item>
/// </list>
/// A profile whose metadata stops a trail from following its table's <c>auto-filter</c>, such as a
/// row filter added to the history table, is refused too.
/// A key the base sets with no value is set: replacing it is a change, not an addition. Any other
/// difference is refused, a stricter-looking one included: fail closed.
/// </summary>
public static class ProfileOverlayGuard
{
    // Keys an overlay may set, replace or clear: they change how data is shown or named, not what
    // a caller may do. visibility is here because it is compared by its effect (hidden or not),
    // which an excluded schema has too.
    private static readonly HashSet<string> FreeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Ui.Label, MetadataKeys.Ui.Description, MetadataKeys.Ui.DisplayFormat,
        MetadataKeys.Ui.DisplayFormatPreview, MetadataKeys.DataType.Title, MetadataKeys.Ui.Visibility, MetadataKeys.ChatConnector.ToolDescription,
        // The refusal's wording, not a rule: a profile may word it its own way.
        MetadataKeys.Policy.WriteRequiresMessage, MetadataKeys.Policy.WriteScopeMessage,
        MetadataKeys.Policy.WriteWhenCode, MetadataKeys.Policy.FkRequiresCode,
    };

    // Lists that restrict by naming: naming more narrows.
    private static readonly HashSet<string> SupersetKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Policy.ReadDeny, MetadataKeys.Policy.WriteDeny, MetadataKeys.Policy.SelfDeny,
        MetadataKeys.Schema.Excluded,
    };

    // Lists that grant by naming: naming fewer narrows. policy-actions is compared by KeepsSomeActions.
    private static readonly HashSet<string> SubsetKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.ChatConnector.Marker, MetadataKeys.ChatConnector.PlanOperations,
    };

    // Keys an overlay may add where the base sets none: what they add is a filter, a deny list or
    // a requirement. A table with any policy key and no policy-actions denies every action to
    // non-admins, so adding a policy key to an unrestricted table narrows it too. policy-actions is
    // not here: added to a table the base already restricts (a deny-all included), it grants. The
    // chat keys mark the tables the chat stores its own conversations in.
    private static readonly HashSet<string> AdditiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Security.TenantFilter, MetadataKeys.Security.AutoFilter,
        MetadataKeys.Concurrency.Token, MetadataKeys.Schema.Excluded,
        MetadataKeys.Policy.ReadDeny, MetadataKeys.Policy.WriteDeny,
        MetadataKeys.Policy.RowScope, MetadataKeys.Policy.WriteScope, MetadataKeys.Policy.ReadRequires,
        MetadataKeys.Policy.WriteRequires, MetadataKeys.Policy.WritableValues, MetadataKeys.Policy.SelfDeny,
        MetadataKeys.Policy.WriteWhen, MetadataKeys.Policy.FkRequires,
        MetadataKeys.Chat.Conversations, MetadataKeys.Chat.Title, MetadataKeys.Chat.Messages,
        MetadataKeys.Chat.Role, MetadataKeys.Chat.Content, MetadataKeys.Chat.ConversationFk, MetadataKeys.Chat.CreatedAt,
    };

    // Keys an overlay may add only where the base lacks the key they belong to: with a declaration
    // of its own, the profile says all of it; the base's declaration gains nothing.
    private static readonly Dictionary<string, string> AdditiveWithOwner = new(StringComparer.OrdinalIgnoreCase)
    {
        [MetadataKeys.Policy.WriteWhenActions] = MetadataKeys.Policy.WriteWhen,
        [MetadataKeys.ChatConnector.Marker] = MetadataKeys.ChatConnector.Marker,
        [MetadataKeys.ChatConnector.MediaColumn] = MetadataKeys.ChatConnector.Marker,
        [MetadataKeys.ChatConnector.MediaVision] = MetadataKeys.ChatConnector.Marker,
        [MetadataKeys.ChatConnector.MediaCaption] = MetadataKeys.ChatConnector.Marker,
        [MetadataKeys.ChatConnector.PlanOperations] = MetadataKeys.ChatConnector.Marker,
    };

    // A link shows which row a column names, so it may be added only where no base rule restricts
    // the table and neither column is hidden or encrypted.
    private static readonly HashSet<string> LinkKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Relationships.PolymorphicTypeCol, MetadataKeys.Relationships.PolymorphicIdCol,
        MetadataKeys.Relationships.PolymorphicMap,
    };

    // What the base's app detection says of a meta table. It leaves them out of a model that hides
    // the parent table, where they would name a table that is not served.
    private static readonly HashSet<string> EavKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataKeys.Eav.Parent, MetadataKeys.Eav.ForeignKey, MetadataKeys.Eav.Key, MetadataKeys.Eav.Value,
    };

    /// <summary>
    /// Throws <see cref="ProfileOverlayWideningException"/> naming every refused change when
    /// <paramref name="profileModel"/> changes a rule of <paramref name="baseModel"/> it may not and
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
            "A profile overlay may set labels, descriptions and other presentation keys, add links and chat tables, " +
            "tighten tenant, soft-delete, visibility and policy rules, and close gRPC writes; every other key must keep its base value. " +
            "Remove the change, or set 'allowWidening: true' on the profile to allow it.");
    }

    /// <summary>Every change of <paramref name="profileModel"/> from <paramref name="baseModel"/> that an overlay may not make.</summary>
    public static IReadOnlyList<string> FindWidening(IDbModel baseModel, IDbModel profileModel)
    {
        if (baseModel is null) throw new ArgumentNullException(nameof(baseModel));
        if (profileModel is null) throw new ArgumentNullException(nameof(profileModel));

        var widened = new List<string>();

        CompareKeys(":root", baseModel.Metadata, profileModel.Metadata, baseRestricted: true, widened);

        var profileTables = profileModel.Tables.Concat(profileModel.HiddenTables)
            .ToDictionary(t => (t.TableSchema, t.DbName)); // both models come from one database read
        var profileVisible = new HashSet<IDbTable>(profileModel.Tables);

        foreach (var baseTable in baseModel.Tables.Concat(baseModel.HiddenTables))
        {
            var name = $"{baseTable.TableSchema}.{baseTable.DbName}";
            if (!profileTables.TryGetValue((baseTable.TableSchema, baseTable.DbName), out var profileTable))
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
            CompareKeys(name, baseTable.Metadata, profileTable.Metadata, baseRestricted, widened,
                linkable: !baseRestricted && LinkColumnsArePlain(baseTable, profileTable),
                metaParentHidden: profileModel.HiddenTables.Any(t =>
                    string.Equals(t.TableSchema, baseTable.TableSchema, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.DbName, Value(baseTable.Metadata, MetadataKeys.Eav.Parent), StringComparison.OrdinalIgnoreCase)));

            foreach (var baseColumn in baseTable.Columns)
            {
                if (!profileTable.ColumnLookup.TryGetValue(baseColumn.ColumnName, out var profileColumn))
                    continue;
                var columnName = $"{name}.{baseColumn.ColumnName}";
                if (IsHidden(baseColumn.Metadata) && !IsHidden(profileColumn.Metadata))
                    widened.Add($"{columnName} is hidden in the base and published by the profile");
                CompareKeys(columnName, baseColumn.Metadata, profileColumn.Metadata, baseRestricted, widened);
            }
        }

        return widened;
    }

    // Every key either side sets, so a key no list above names is compared too.
    private static void CompareKeys(
        string where, IDictionary<string, object?> baseMetadata, IDictionary<string, object?> profileMetadata,
        bool baseRestricted, List<string> widened, bool linkable = false, bool metaParentHidden = false)
    {
        foreach (var key in baseMetadata.Keys.Union(profileMetadata.Keys, StringComparer.Ordinal))
        {
            var baseValue = Value(baseMetadata, key);
            var profileValue = Value(profileMetadata, key);
            if (string.Equals(baseValue, profileValue, StringComparison.Ordinal) || FreeKeys.Contains(key))
                continue;
            var allowed = baseValue is null
                ? MayAdd(key, profileValue!, baseMetadata, baseRestricted, linkable)
                : profileValue is null
                    ? metaParentHidden && EavKeys.Contains(key)
                    : Narrows(key, baseValue, profileValue);
            if (!allowed)
                widened.Add(MayHoldASecret(key)
                    ? $"{where} '{key}' changes (values not shown)"
                    : $"{where} '{key}' changes from {Describe(baseValue)} to {Describe(profileValue)}");
        }
    }

    private static bool MayAdd(
        string key, string profileValue, IDictionary<string, object?> baseMetadata, bool baseRestricted, bool linkable)
    {
        if (AdditiveKeys.Contains(key))
            return true;
        if (AdditiveWithOwner.TryGetValue(key, out var owner))
            return Value(baseMetadata, owner) is null;
        if (LinkKeys.Contains(key))
            return linkable;
        // A soft delete reaches the history and event writers as an update.
        if (string.Equals(key, MetadataKeys.SoftDelete.Column, StringComparison.OrdinalIgnoreCase))
            return Value(baseMetadata, MetadataKeys.History.Enabled) is null
                   && Value(baseMetadata, MetadataKeys.Cdc.EmitEvents) is null;
        if (string.Equals(key, MetadataKeys.Policy.Actions, StringComparison.OrdinalIgnoreCase))
            return !baseRestricted;
        return DeniesByDefault(key, profileValue) || KeepsGrpcWritesClosed(key, profileValue);
    }

    private static bool DeniesByDefault(string key, string value)
        => string.Equals(key, MetadataKeys.Policy.Default, StringComparison.OrdinalIgnoreCase)
           && string.Equals(value, "deny", StringComparison.OrdinalIgnoreCase);

    private static bool LinkColumnsArePlain(IDbTable baseTable, IDbTable profileTable)
        => new[] { MetadataKeys.Relationships.PolymorphicTypeCol, MetadataKeys.Relationships.PolymorphicIdCol }
            .Select(key => Value(profileTable.Metadata, key))
            .All(name => name is null
                         || baseTable.ColumnLookup.TryGetValue(name.Trim(), out var column)
                         && !IsHidden(column.Metadata) && Value(column.Metadata, MetadataKeys.Crypto.Encrypt) is null);

    private static bool Narrows(string key, string baseValue, string profileValue)
        => (SupersetKeys.Contains(key) && Tokens(baseValue).IsSubsetOf(Tokens(profileValue)))
           || (SubsetKeys.Contains(key) && Tokens(profileValue) is { Count: > 0 } kept && kept.IsSubsetOf(Tokens(baseValue)))
           || (string.Equals(key, MetadataKeys.Policy.Actions, StringComparison.OrdinalIgnoreCase)
               && KeepsSomeActions(baseValue, profileValue))
           || KeepsGrpcWritesClosed(key, profileValue)
           || DeniesByDefault(key, profileValue);

    // 'enabled' is the one value that opens the gRPC write methods; any other closes them, over an
    // unset base too, so a base that withdraws its opt-in does not turn such a profile into an error.
    private static bool KeepsGrpcWritesClosed(string key, string profileValue)
        => string.Equals(key, MetadataKeys.Grpc.WriteEnabled, StringComparison.OrdinalIgnoreCase)
           // Compared as IDbTable.CompareMetadata, which the gate asks, compares it.
           && !string.Equals(profileValue, MetadataKeys.Grpc.Enabled, StringComparison.InvariantCultureIgnoreCase);

    // policy-actions as the policy itself reads it: every action the profile keeps is the base's,
    // with the same grants. With none left the key would say nothing, and the table would have no policy.
    private static bool KeepsSomeActions(string baseValue, string profileValue)
    {
        try
        {
            var baseActions = PolicyConfigCollector.ParseActions(baseValue);
            var kept = PolicyConfigCollector.ParseActions(profileValue);
            return kept.Count > 0 && kept.All(action =>
                baseActions.TryGetValue(action.Key, out var grants)
                && grants.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(action.Value));
        }
        catch (InvalidOperationException)
        {
            return false; // unparseable: it cannot be shown to narrow
        }
    }

    // The message reaches startup output and logs: a signing secret, or a host's own key whose
    // meaning is unknown here, is named without its value.
    private static bool MayHoldASecret(string key)
        => string.Equals(key, MetadataKeys.Cdc.WebhookSecret, StringComparison.OrdinalIgnoreCase)
           || MetadataValidator.IsConsumerExtensionKey(key);

    private static string Describe(string? value) => value is null ? "unset" : $"'{value}'";

    private static bool IsHidden(IDictionary<string, object?> metadata)
        => string.Equals(Value(metadata, MetadataKeys.Ui.Visibility), MetadataKeys.Ui.Hidden, StringComparison.OrdinalIgnoreCase);

    // Null when the key is absent. A key with a blank value is present and may restrict: a blank
    // read-requires lets nobody read the column. Not trimmed: spaces count for the readers of a
    // value (`visibility` with a padded "hidden" hides nothing).
    private static string? Value(IDictionary<string, object?> metadata, string key)
    {
        return metadata.TryGetValue(key, out var raw) ? raw?.ToString() ?? "" : null;
    }

    private static HashSet<string> Tokens(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(StringNormalizer.Normalize)
            .ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// A profile overlay changes a base rule it may not change (<see cref="ProfileOverlayGuard"/>), and
/// the profile does not set <see cref="BifrostProfile.AllowWidening"/>. The message names the
/// profile, every refused change and that setting; it is operator-facing (startup, logs, <c>bifrost config-validate</c>), never sent
/// to a client.
/// </summary>
public sealed class ProfileOverlayWideningException(string message) : InvalidOperationException(message);
