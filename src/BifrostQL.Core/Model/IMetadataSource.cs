using BifrostQL.Core.Schema;

namespace BifrostQL.Core.Model
{
    /// <summary>
    /// Provides table-level metadata from an external source (config file, database table, etc.)
    /// Each source returns a dictionary keyed by qualified table name (e.g., "dbo.Users")
    /// containing that table's metadata key-value pairs.
    /// </summary>
    public interface IMetadataSource
    {
        /// <summary>
        /// Loads table metadata from this source.
        /// Keys are qualified table names (e.g., "dbo.Users" or ":root" for database-level metadata).
        /// Values are the metadata dictionaries for each table.
        /// </summary>
        Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync();

        /// <summary>
        /// Priority of this source. Higher values override lower values during merge.
        /// File-based sources should use low values (e.g., 0), database sources higher (e.g., 100).
        /// </summary>
        int Priority { get; }
    }

    /// <summary>
    /// Merges metadata from multiple sources in priority order.
    /// Sources with higher priority override values from lower-priority sources.
    /// </summary>
    public sealed class CompositeMetadataSource : IMetadataSource
    {
        private readonly IReadOnlyList<IMetadataSource> _sources;

        public int Priority => _sources.Count > 0 ? _sources.Max(s => s.Priority) : 0;

        public CompositeMetadataSource(IReadOnlyList<IMetadataSource> sources)
        {
            ArgumentNullException.ThrowIfNull(sources, nameof(sources));
            _sources = sources.OrderBy(s => s.Priority).ToList();
        }

        public async Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync()
        {
            var merged = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

            foreach (var source in _sources)
            {
                var sourceData = await source.LoadTableMetadataAsync();
                MergeInto(merged, sourceData);
            }

            return merged;
        }

        internal static void MergeInto(
            IDictionary<string, IDictionary<string, object?>> target,
            IDictionary<string, IDictionary<string, object?>> source)
        {
            foreach (var (tableName, sourceMetadata) in source)
            {
                if (!target.TryGetValue(tableName, out var targetMetadata))
                {
                    targetMetadata = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    target[tableName] = targetMetadata;
                }

                foreach (var (key, value) in sourceMetadata)
                {
                    targetMetadata[key] = value;
                }
            }
        }
    }

    /// <summary>
    /// The known-key allow-lists and the consumer-extension prefix that
    /// <see cref="ModelConfigValidator"/> enforces at model load.
    /// </summary>
    public static class MetadataValidator
    {
        // Internal (not private): ModelConfigValidator cross-checks these against
        // the exact-case keys actually present in a table's Metadata dictionary.
        // That dictionary uses the framework-default (case-SENSITIVE) comparer —
        // see DbTable.Metadata / DbModelLoader — while this allow-list check is
        // OrdinalIgnoreCase, so a case-typo'd key (e.g. "Soft-Delete" instead of
        // "soft-delete") previously produced no "unknown key" warning yet was
        // never found by the case-sensitive transformer lookups that read
        // Metadata directly, silently disabling the feature. ModelConfigValidator
        // uses this set to fail fast on that mismatch instead.
        internal static readonly HashSet<string> KnownTableKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            MetadataKeys.Security.TenantFilter,
            // The link-read column (security: a miscased key must be flagged, not silently
            // leave a link that never opens).
            MetadataKeys.Security.LinkRead,
            MetadataKeys.Security.AutoFilter,
            MetadataKeys.SoftDelete.Column,
            MetadataKeys.SoftDelete.DeletedBy,
            MetadataKeys.SoftDelete.DeleteType,
            MetadataKeys.SoftDelete.HardDeleteRole,
            // Optimistic-concurrency version token (integrity — a miscased key must be
            // flagged, not silently disable lost-update protection).
            MetadataKeys.Concurrency.Token,
            MetadataKeys.Ui.Visibility,
            MetadataKeys.Ui.Hidden,
            MetadataKeys.Relationships.ManyToMany,
            MetadataKeys.DataType.Title,
            MetadataKeys.Ui.Label,
            MetadataKeys.Ui.Description,
            MetadataKeys.FileStorage.Folder,
            MetadataKeys.Relationships.Join,
            MetadataKeys.Batch.MaxSize,
            MetadataKeys.Batch.BulkThreshold,
            MetadataKeys.Batch.DuplicatePolicy,
            // Operator sentences for named constraint refusals (ConstraintMessages).
            MetadataKeys.Validation.ConstraintMessages,
            MetadataKeys.Validation.DbRefusalConstraint,
            MetadataKeys.FilteredUpdate.Enabled,
            MetadataKeys.FilteredUpdate.MaxAffected,
            MetadataKeys.DataType.Type,
            MetadataKeys.StateMachine.StateColumn,
            MetadataKeys.StateMachine.InitialState,
            MetadataKeys.StateMachine.States,
            MetadataKeys.StateMachine.Transitions,
            MetadataKeys.StateMachine.TransitionNotBy,
            MetadataKeys.StateMachine.TransitionNotByMessages,
            MetadataKeys.StateMachine.TransitionActors,
            // Where a transition's audit row goes (a miscased key must be flagged, not silently
            // leave the row written after commit).
            MetadataKeys.StateMachine.Audit,
            MetadataKeys.StateMachine.AuditTable,
            MetadataKeys.StateMachine.AuditColumns,
            MetadataKeys.Computed.Sql,
            MetadataKeys.Computed.Provider,
            // Structured-expression computed columns (safe successor to computed-sql).
            // Must be allow-listed or the unknown-key gate rejects a live model that uses
            // it, even though the collector parses it into an Expression-kind definition.
            MetadataKeys.Computed.Expression,
            MetadataKeys.Validation.Server,
            MetadataKeys.Validation.Plugin,
            // Server-side authorization policy (security — miscased keys must be
            // flagged, not silently fail-open).
            MetadataKeys.Policy.Actions,
            // Stamped onto every table by DbModel.FromTables when the model declares
            // ':root { policy-default: deny }', so the per-table unknown-key gate must
            // accept it or a deny-default model fails to load at all.
            MetadataKeys.Policy.Default,
            // Stamped onto every table from ':root { policy-admin-role }' for the same reason;
            // ModelConfigValidator refuses a table whose value differs from the root's.
            MetadataKeys.Policy.AdminRole,
            MetadataKeys.Policy.ReadDeny,
            MetadataKeys.Policy.ReadDenyRoles,
            MetadataKeys.Policy.WriteDeny,
            MetadataKeys.Policy.WriteDenyRoles,
            MetadataKeys.Policy.RowScope,
            MetadataKeys.Policy.RowScopeRoles,
            MetadataKeys.Policy.RowScopeExempt,
            MetadataKeys.Policy.WriteScope,
            MetadataKeys.Policy.WriteScopeExempt,
            // The sentence an out-of-scope write is told (auto-filter or policy-write-scope).
            MetadataKeys.Policy.WriteScopeMessage,
            MetadataKeys.Policy.WriteWhen,
            MetadataKeys.Policy.WriteWhenCode,
            MetadataKeys.Policy.WriteWhenActions,
            MetadataKeys.Policy.SelfDeny,
            MetadataKeys.Policy.SelfColumn,
            // deny-mode is valid at table level (default for all denied columns)
            // and at column level (per-column override).
            MetadataKeys.Policy.DenyMode,
            // EAV configuration (table-level).
            MetadataKeys.Eav.Parent,
            MetadataKeys.Eav.ForeignKey,
            MetadataKeys.Eav.Key,
            MetadataKeys.Eav.Value,
            // Storage bucket config blob.
            MetadataKeys.Storage.Config,
            // Enum configuration.
            MetadataKeys.Enum.Table,       // "enum": marks a lookup table as an enum source
            MetadataKeys.Enum.Values,
            MetadataKeys.Enum.Labels,
            MetadataKeys.Enum.Ref,
            // Polymorphic child-table declarations.
            MetadataKeys.Relationships.PolymorphicTypeCol,
            MetadataKeys.Relationships.PolymorphicIdCol,
            MetadataKeys.Relationships.PolymorphicMap,
            // Change Data Capture / outbound events (table-level opt-in). A miscased
            // key must be flagged, not silently drop the table from event emission.
            MetadataKeys.Cdc.EmitEvents,
            MetadataKeys.Cdc.EventSink,
            // Caller operation ids (table-level opt-in). A miscased key must be flagged,
            // not silently leave a table that reads as opted in recording nothing.
            MetadataKeys.OperationId.Mode,
            MetadataKeys.Cdc.EventPayload,
            // Temporal change history (table-level opt-in). A miscased key must be
            // flagged, not silently leave the table with no change trail.
            MetadataKeys.History.Enabled,
            MetadataKeys.History.Table,
            MetadataKeys.History.Columns,
            MetadataKeys.History.Writer,
            // Chat module (table-level opt-in + column mappings). A miscased or
            // typo'd key must be flagged, not silently leave the chat surface
            // half-configured.
            MetadataKeys.Chat.Conversations,
            MetadataKeys.Chat.Title,
            MetadataKeys.Chat.Messages,
            MetadataKeys.Chat.Role,
            MetadataKeys.Chat.Content,
            MetadataKeys.Chat.ConversationFk,
            MetadataKeys.Chat.CreatedAt,
            // Chat connectors (table-level opt-in + media/plan mappings). A miscased
            // or typo'd key must be flagged, not silently expose the wrong Claude
            // tool — or none.
            MetadataKeys.ChatConnector.Marker,
            MetadataKeys.ChatConnector.MediaColumn,
            MetadataKeys.ChatConnector.MediaVision,
            MetadataKeys.ChatConnector.MediaCaption,
            MetadataKeys.ChatConnector.PlanOperations,
            MetadataKeys.ChatConnector.ToolDescription,
            // Prometheus business-metric contract (table-level opt-in). A miscased or
            // typo'd key must be flagged, not silently drop the table from the metric
            // surface or leave a declared metric half-configured.
            MetadataKeys.Metrics.Name,
            MetadataKeys.Metrics.Help,
            MetadataKeys.Metrics.Count,
            MetadataKeys.Metrics.Sum,
            MetadataKeys.Metrics.Labels,
            MetadataKeys.Metrics.MaxCardinality,
            MetadataKeys.Metrics.SecurityMode,
            // gRPC front-door write opt-in (table-level). A miscased or typo'd key must be
            // flagged, not silently leave a table's mutation RPCs unexposed (or, worse, read
            // as an unrelated custom key) — the write allow-list is a security surface.
            MetadataKeys.Grpc.WriteEnabled,
            // Cross-dialect full-text search (table-level opt-in). A miscased or typo'd key
            // must be flagged, not silently leave a table non-searchable (the _search
            // operator would simply never surface, with no error).
            MetadataKeys.Fts.Search,
            MetadataKeys.Fts.SearchLanguage,
            // Data-retention purge policy (table-level opt-in). A miscased or typo'd key must
            // be a HARD error, never a warning: a typo'd retention key means data is silently
            // NOT purged (a compliance gap) — the opposite directional risk from a security
            // key, but the same fail-fast requirement.
            MetadataKeys.Retention.Retain,
            MetadataKeys.Retention.Ttl,
            MetadataKeys.Retention.ClearColumns,
            MetadataKeys.Retention.ClearAfter,
            // Reversible deferred effects (table-level opt-in). A miscased key must be a
            // hard error, never silently leave a declared table outside the undo contract.
            MetadataKeys.Deferred.Deferrable,
            MetadataKeys.Deferred.UndoWindow,
            MetadataKeys.Deferred.HoldEvents,
            // Approval / pending-change gate (table-level opt-in). A miscased or typo'd key
            // MUST be a HARD error, never a warning: a silently-ignored 'approval' key leaves
            // the table's writes UNGATED (fail-open) — the exact bug the allow-list exists to
            // catch. approver-role and self-approve are allow-listed alongside it so a miscased
            // approver/self-approve key is flagged rather than silently reverting to defaults.
            MetadataKeys.Approval.Marker,
            MetadataKeys.Approval.ApproverRole,
            MetadataKeys.Approval.SelfApprove,
            // Syndication feeds are table-level opt-in. Keep the whole feed-* family
            // explicit so typos fail at model load instead of quietly publishing nothing.
            MetadataKeys.Feed.Timestamp,
            MetadataKeys.Feed.Title,
            MetadataKeys.Feed.Body,
            MetadataKeys.Feed.Link,
            // LDAP directory front door (table-level opt-in + mappings). A miscased or
            // typo'd key must be flagged, not silently leave a table out of the directory
            // (or, worse for ldap-credential, silently expose or fail to protect the
            // password column) — the mapping is an authentication-adjacent surface.
            MetadataKeys.Ldap.ObjectClass,
            MetadataKeys.Ldap.DnTemplate,
            MetadataKeys.Ldap.Attributes,
            MetadataKeys.Ldap.Credential,
            MetadataKeys.Ldap.Member,
        };

        // Internal for the same reason as KnownTableKeys above (case-casing
        // cross-check against ColumnDto.Metadata, which is also case-sensitive).
        internal static readonly HashSet<string> KnownColumnKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            MetadataKeys.AutoPopulate.Marker,
            MetadataKeys.DataType.Type,
            MetadataKeys.Relationships.Join,
            MetadataKeys.Validation.Min,
            MetadataKeys.Validation.Max,
            MetadataKeys.Validation.Step,
            MetadataKeys.Validation.MinLength,
            MetadataKeys.Validation.MaxLength,
            MetadataKeys.Validation.Pattern,
            MetadataKeys.Validation.PatternMessage,
            MetadataKeys.Validation.InputType,
            MetadataKeys.Validation.Required,
            MetadataKeys.Validation.Server,
            MetadataKeys.Validation.Plugin,
            // File-column tags and inline storage config.
            MetadataKeys.FileStorage.File,
            MetadataKeys.FileStorage.Storage,
            MetadataKeys.FileStorage.MaxSize,
            MetadataKeys.FileStorage.ContentTypeColumn,
            MetadataKeys.FileStorage.FileNameColumn,
            MetadataKeys.FileStorage.Accept,
            MetadataKeys.FileStorage.PointerInput,
            MetadataKeys.Storage.Config,
            // Enum configuration (column-level).
            MetadataKeys.Enum.Values,
            MetadataKeys.Enum.Labels,
            MetadataKeys.Enum.Ref,
            // Display / presentation hints. Visibility is consumed on columns by
            // TableSchemaGenerator/AggregateSurface ('visibility: hidden' omits the
            // column from every read surface), so the gate must allow it here too.
            MetadataKeys.Ui.Label,
            MetadataKeys.Ui.Description,
            MetadataKeys.Ui.Visibility,
            MetadataKeys.Ui.Hidden,
            MetadataKeys.Ui.ReadOnly,
            MetadataKeys.Ui.DisplayFormat,
            MetadataKeys.Ui.DisplayFormatPreview,
            MetadataKeys.DataType.Format,
            MetadataKeys.DataType.Default,
            MetadataKeys.DataType.Title,
            MetadataKeys.DataType.PhpSerialized,
            // Field-level encryption / masking (column-level). Security keys — a
            // miscased key must be flagged, not silently leave a column unencrypted.
            MetadataKeys.Crypto.Encrypt,
            MetadataKeys.Crypto.KeyRef,
            MetadataKeys.Crypto.Mask,
            MetadataKeys.Crypto.UnmaskRole,
            MetadataKeys.Crypto.BlindIndex,
            // Write-side column grants (column-selector key, security — a
            // miscased key must be flagged, not silently leave a column
            // writable).
            MetadataKeys.Policy.WriteRequires,
            MetadataKeys.Policy.WriteRequiresMessage,
            MetadataKeys.Policy.FkRequires,
            MetadataKeys.Policy.FkRequiresCode,
            MetadataKeys.Policy.WritableValues,
            // Read-side column grants and per-column deny-mode override
            // (security — a miscased key must be flagged, not silently leave a
            // column readable).
            MetadataKeys.Policy.ReadRequires,
            MetadataKeys.Policy.DenyMode,
        };

        // Internal for the same reason as KnownTableKeys above (case-casing
        // cross-check against the model-level Metadata dictionary).
        internal static readonly HashSet<string> KnownDatabaseKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            // The model-wide default bucket: a file column on a table with no storage
            // of its own stores into it, and a file-folder column lists from it.
            MetadataKeys.Storage.Config,
            MetadataKeys.Audit.Table,
            MetadataKeys.Audit.UserKey,
            MetadataKeys.Relationships.AutoJoin,
            MetadataKeys.Model.DePluralize,
            MetadataKeys.Relationships.ForeignJoins,
            MetadataKeys.Model.DefaultLimit,
            MetadataKeys.Model.MaxQueryRows,
            MetadataKeys.Model.MutationForms,
            MetadataKeys.Model.DbErrorPassthrough,
            MetadataKeys.Model.DbRefusal,
            // The PostgreSQL channel whose NOTIFY reloads the schema (a miscased key must be
            // flagged, not leave the host silently never reloading).
            MetadataKeys.Model.SchemaReloadChannel,
            MetadataKeys.Policy.Default,
            MetadataKeys.Policy.AdminRole,
            MetadataKeys.Policy.ExtraGrants,
            MetadataKeys.StateMachine.Audit,
            MetadataKeys.StateMachine.AuditTable,
            MetadataKeys.StateMachine.AuditColumns,
            MetadataKeys.RawSql.Enabled,
            MetadataKeys.RawSql.Role,
            MetadataKeys.RawSql.Timeout,
            MetadataKeys.RawSql.MaxRows,
            MetadataKeys.Schema.Prefix,
            MetadataKeys.Schema.PrefixDefault,
            MetadataKeys.Schema.PrefixFormat,
            MetadataKeys.Schema.Display,
            MetadataKeys.Schema.Default,
            MetadataKeys.Schema.Excluded,
            MetadataKeys.AppSchema.PrefixGroups,
            MetadataKeys.Security.TenantContextKey,
            MetadataKeys.Security.AutoFilterBypassRole,
            // The SQL table function that supplies the caller's user context (security: a
            // miscased key must be flagged, not silently leave the claims-only context).
            MetadataKeys.Security.UserContextFunction,
            // Its extra arguments (request selector, chosen claims).
            MetadataKeys.Security.UserContextFunctionArgs,
            // Path prefixes the login gate opens for a link's page.
            MetadataKeys.Security.LinkPaths,
            MetadataKeys.Operations.Exposed,
            MetadataKeys.Operations.Tenant,
            // Caller operation ids for mutation server operations (model-level mode).
            MetadataKeys.OperationId.Mode,
            MetadataKeys.AppSchema.AutoDetect,
            MetadataKeys.AppSchema.App,
            MetadataKeys.AppSchema.Detected,
            MetadataKeys.AppSchema.DetectionConfidence,
            // Generic-table (_table) query surface configuration (database-level).
            GenericTableConfig.MetadataKey,
            GenericTableConfig.RoleMetadataKey,
            GenericTableConfig.MaxRowsMetadataKey,
            GenericTableConfig.AllowedTablesMetadataKey,
            GenericTableConfig.DeniedTablesMetadataKey,
            // Change Data Capture / outbound events (model-level). outbox-table names
            // the transactional outbox; webhook-secret signs drained deliveries.
            MetadataKeys.Cdc.OutboxTable,
            MetadataKeys.Cdc.OutboxWakeChannel,
            MetadataKeys.Cdc.WebhookSecret,
            // Caller operation ids (model-level): the hidden table the records live in.
            MetadataKeys.OperationId.Store,
            // Uploads by token (model-level): the hidden table the upload tokens live in.
            MetadataKeys.FileStorage.UploadStore,
            // CDC subscription (model-level): allow-list of source tables, tenant binding,
            // and payload column redaction applied while routing outbox rows to the sink.
            MetadataKeys.Cdc.SubscriptionTables,
            MetadataKeys.Cdc.SubscriptionTenant,
            MetadataKeys.Cdc.SubscriptionRedact,
            // Temporal change history (model-level). Shared default history table for
            // every history-enabled table that does not override it, and the default
            // history writer plugin.
            MetadataKeys.History.Table,
            MetadataKeys.History.Writer,
            MetadataKeys.History.RequireScope,
            // LDAP directory front door (model-level). The base DN under which every mapped
            // entry is published; a miscased key must be flagged, not silently leave a
            // mapped directory with nowhere to root its entries.
            MetadataKeys.Ldap.BaseDn,
        };

        /// <summary>
        /// Prefix marking a metadata key as an intentional consumer/extension key.
        /// BifrostQL never interprets these — they are an escape hatch for host- or
        /// consumer-specific metadata — so they pass the model-load unknown-key gate
        /// (<see cref="ModelConfigValidator"/>) untouched. Every key without this prefix
        /// that is not in a built-in allow-list is treated as a typo and rejected, closing
        /// the class of bug where a mistyped key (e.g. "soft-delte") silently no-ops.
        /// </summary>
        public const string ConsumerExtensionPrefix = "x-";

        /// <summary>
        /// Whether <paramref name="key"/> is a consumer extension key (see
        /// <see cref="ConsumerExtensionPrefix"/>), matched case-insensitively.
        /// </summary>
        public static bool IsConsumerExtensionKey(string key)
            => !string.IsNullOrEmpty(key) && key.StartsWith(ConsumerExtensionPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
