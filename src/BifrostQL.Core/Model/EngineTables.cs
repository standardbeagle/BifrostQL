using System;
using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.StateAudit;

namespace BifrostQL.Core.Model
{
    /// <summary>
    /// A kind of table whose rows BifrostQL writes itself and something acts on: what messages call it, who
    /// writes it, and the columns every such table has.
    /// </summary>
    internal sealed record EngineTable(string Name, string Writers, IReadOnlyList<string> Columns)
    {
        /// <summary>The table <c>outbox-table</c> names, written by <see cref="OutboxMutationHook"/> and the dispatcher.</summary>
        public static readonly EngineTable Outbox = new(
            "the event outbox", "the event writer, the dispatcher", MetadataKeys.Cdc.OutboxColumns);

        /// <summary>A table <c>state-audit-table</c> names, and the default <c>audit_log</c> where a table has a state machine.</summary>
        public static readonly EngineTable Audit = new(
            "the audit table of state transitions", "the state machine, the audit step of a workflow", ["action", "entity_type", "entity_id"])
        { OpenedByActions = [PolicyAction.Read, PolicyAction.Create] };

        /// <summary>
        /// A table <c>history-table</c> names, in a model where it is no tracked table's trail. Where it is one,
        /// <see cref="Schema.HistorySurface"/> keeps it out of the API and serves the trail fields.
        /// </summary>
        public static readonly EngineTable History = new(
            "a change-history table", "the change-history writer", MetadataKeys.History.HistoryColumns);

        public static readonly EngineTable OperationIds = new(
            "the operation-id store", "writes that carry an operation id", MetadataKeys.OperationId.Columns) { IsHiddenStore = true };

        public static readonly EngineTable Uploads = new(
            "the upload store", "uploads by token", MetadataKeys.FileStorage.UploadColumns) { IsHiddenStore = true };

        public static readonly EngineTable ChangeSets = new("an internal deferred-effects table", UndoWriters, MetadataKeys.Deferred.ChangeSet.Columns)
        { OpenedByActions = [PolicyAction.Read] };

        /// <summary>
        /// The two tables of the undo store, written by <see cref="DeferredDeltaMutationHook"/> and the undo, release
        /// and review engines. Their names are fixed, so a table with the name and the columns is meant in any database.
        /// </summary>
        public static readonly IReadOnlyList<EngineTableReference> UndoStore =
        [
            new(ChangeSets, MetadataKeys.Deferred.ChangeSet.Table),
            new(new("an internal deferred-effects table", UndoWriters, MetadataKeys.Deferred.ChangeSetDelta.Columns), MetadataKeys.Deferred.ChangeSetDelta.Table),
        ];

        /// <summary>
        /// The metadata keys whose value names an engine table, on <c>:root</c> or on a table, with the kind each one
        /// names. An audit table is named by more than its key (<see cref="StateAuditConfig.AuditTablesIn"/>).
        /// </summary>
        public static readonly IReadOnlyList<(string Key, EngineTable Kind)> Settings =
        [
            (MetadataKeys.Cdc.OutboxTable, Outbox),
            (MetadataKeys.History.Table, History),
            (MetadataKeys.OperationId.Store, OperationIds),
            (MetadataKeys.FileStorage.UploadStore, Uploads),
        ];

        private const string UndoWriters = "writes to a deferrable table, the undo and review of a change set, the release pass";

        /// <summary>
        /// The actions a base rule opens by listing them in <c>policy-actions</c>, where it names the table. Reading is
        /// also opened by <c>visibility: visible</c>, on every kind. Any action not here is refused whatever the rules say.
        /// </summary>
        public IReadOnlyList<PolicyAction> OpenedByActions { get; init; } = [];

        /// <summary>Whether the model that uses it must hide it: its engine looks for it among the hidden tables first.</summary>
        public bool IsHiddenStore { get; init; }
    }

    /// <summary>
    /// A table name the host configures for <paramref name="Kind"/>. <paramref name="IsOwn"/>: it is a name in this
    /// endpoint's own database. Without it, only a table that has <paramref name="Columns"/> (the kind's, when
    /// null) is meant, because another endpoint's database may use the name for something else.
    /// </summary>
    internal sealed record EngineTableReference(
        EngineTable Kind, string Table, bool IsOwn = false, IReadOnlyCollection<string>? Columns = null);

    /// <summary>An engine table of a model, with the actions the endpoint's base rules open to API callers.</summary>
    internal sealed record EngineTableAccess(EngineTable Kind, IReadOnlySet<PolicyAction> Opened)
    {
        public static readonly IReadOnlySet<PolicyAction> Closed = new HashSet<PolicyAction>();

        /// <summary>Whether the metadata hides it, so that it would not be served without this either.</summary>
        public bool HiddenByRule { get; init; }
    }

    /// <summary>
    /// What a served model shows of the tables BifrostQL writes itself (<see cref="EngineTable"/>). Such a
    /// table is hidden unless the endpoint's base metadata names it, <c>schema.table</c> without a wildcard,
    /// and sets <c>visibility: visible</c>, which opens it for reading, or lists one of the kind's
    /// <see cref="EngineTable.OpenedByActions"/>, which opens that action; a profile may still hide it, and never
    /// opens it. A write that is not opened is refused (<see cref="Resolvers.TableMutationPipeline"/>), except the engine's own.
    /// <para>The base rules are held here, apart from the rules a model is built with, so that every
    /// profile of an endpoint gets one answer. The references are what the rest of the host configures; the
    /// model's own settings are read from its metadata.</para>
    /// <para>The undo store (<see cref="EngineTable.UndoStore"/>) is one of them by its names. Only
    /// <c>change_set_deltas</c> in a model with a <c>deferrable</c> table is not: every read of it is refused there
    /// (<see cref="DeferredConfig.IsDeltaStore"/>), and no rule opens it.</para>
    /// </summary>
    internal sealed class EngineTables
    {
        private readonly MetadataLoader _baseRules;
        private readonly IReadOnlyCollection<EngineTableReference> _hostReferences;

        public EngineTables(MetadataLoader baseRules, IReadOnlyCollection<EngineTableReference>? hostReferences = null)
        {
            _baseRules = baseRules ?? throw new ArgumentNullException(nameof(baseRules));
            _hostReferences = hostReferences ?? Array.Empty<EngineTableReference>();
        }

        /// <summary>The rule for a model whose rules are its only ones: no other endpoint, no profile.</summary>
        public static EngineTables Of(IMetadataLoader rules) =>
            new(rules as MetadataLoader ?? new MetadataLoader(Array.Empty<string>()));

        /// <summary>
        /// Stamps the rule onto <paramref name="tables"/>, over whatever metadata they carry. Returns the
        /// table each of this model's own <see cref="EngineTable.Settings"/> in <paramref name="modelMetadata"/>
        /// means, by the name it gives, and every table the rule applies to, with its access. <paramref name="before"/> is the model of
        /// those tables without the rule: a bare name that fits several tables keeps meaning the one that was served, and a
        /// table that is a trail there stays one.
        /// </summary>
        public (IReadOnlyDictionary<string, IDbTable> Own, IReadOnlyDictionary<IDbTable, EngineTableAccess> All) Apply(
            IReadOnlyCollection<DbTable> tables, IDictionary<string, object?> modelMetadata,
            IDictionary<string, IDictionary<string, object?>>? additionalMetadata, DbModel before)
        {
            IDbTable? Find(EngineTableReference reference)
            {
                var (first, then) = reference.Kind.IsHiddenStore ? (before.HiddenTables, before.Tables) : (before.Tables, before.HiddenTables);
                return ModelTableReference.Find(first, reference.Table) ?? ModelTableReference.Find(then, reference.Table);
            }
            IEnumerable<string> ValuesOf(string key) =>
                tables.Select(t => t.Metadata).Prepend(modelMetadata).Select(m => m.TryGetValue(key, out var value) ? value?.ToString() : null).OfType<string>();
            var trails = Schema.HistorySurface.ResolveTargets(before);

            var own = new Dictionary<string, IDbTable>(StringComparer.OrdinalIgnoreCase);
            var named = new Dictionary<IDbTable, EngineTable>();
            foreach (var reference in ReferencesIn(ValuesOf))
                if (Find(reference) is { } table)
                {
                    // The other kinds are looked up by their own engine, in the tables it may use.
                    if (reference.Kind == EngineTable.Outbox || reference.Kind == EngineTable.Audit)
                        own.TryAdd(reference.Table, table);
                    named.TryAdd(table, reference.Kind);
                }
            foreach (var reference in ReferencesIn(_baseRules, additionalMetadata))
                if (Find(reference) is { } table)
                    named.TryAdd(table, reference.Kind);
            // Model load refuses a table that is its own audit table: it has to be in the model for that.
            foreach (var table in tables.Where(t => StateAuditConfig.NamesItself(t, name => Find(new(EngineTable.Audit, name)))))
                named.Remove(table);

            var references = _hostReferences.Concat(
                DeferredConfig.UsesUndo(tables) ? EngineTable.UndoStore.Where(r => r.Kind == EngineTable.ChangeSets) : EngineTable.UndoStore).ToList();
            var all = new Dictionary<IDbTable, EngineTableAccess>();
            foreach (var table in tables)
            {
                var kind = named.GetValueOrDefault(table)
                    ?? references.FirstOrDefault(r => ModelTableReference.Find([table], r.Table) is not null
                                                          && (r.IsOwn || ModelTableReference.HasColumns(table, r.Columns ?? r.Kind.Columns)))?.Kind;
                if (kind is null || trails.Contains(table))
                    continue;
                var opened = OpenedBy(kind, table, additionalMetadata);
                all.Add(table, new EngineTableAccess(kind, opened) { HiddenByRule = before.HiddenTables.Contains(table) });
                if (opened.Count == 0 || !opened.Contains(PolicyAction.Read) && !CloseReading(table))
                    table.Metadata[MetadataKeys.Ui.Visibility] = MetadataKeys.Ui.Hidden;
                table.LoginGrants = opened.Contains(PolicyAction.Create)
                    ? (table.LoginGrants ?? TableWriteGrants.All) & TableWriteGrants.Insert
                    : TableWriteGrants.None;
            }
            return (own, all);
        }

        /// <summary>
        /// Every table the metadata names for BifrostQL's own rows (<see cref="EngineTable.Settings"/> and the audit
        /// tables), in any rule or metadata source, whichever of them a model built from it would use.
        /// </summary>
        public static IEnumerable<EngineTableReference> ReferencesIn(
            MetadataLoader rules, IDictionary<string, IDictionary<string, object?>>? additionalMetadata) =>
            ReferencesIn(key => rules.ValuesOf(key).Concat((additionalMetadata?.Values ?? [])
                .Select(m => m.TryGetValue(key, out var value) ? value?.ToString() : null).OfType<string>()));

        private static IEnumerable<EngineTableReference> ReferencesIn(Func<string, IEnumerable<string>> valuesOf) =>
            EngineTable.Settings
                .SelectMany(s => valuesOf(s.Key).Select(name => new EngineTableReference(s.Kind, name.Trim())))
                .Concat(StateAuditConfig.AuditTablesIn(valuesOf).Select(a => new EngineTableReference(EngineTable.Audit, a.Table, Columns: a.Columns)))
                .Where(r => r.Table.Length > 0);

        /// <summary>
        /// The kind of engine table <paramref name="table"/> is in <paramref name="model"/>, or null for a table of the
        /// application. Compared by name: the table may come from another load of the same model.
        /// </summary>
        public static EngineTable? KindOf(IDbModel model, IDbTable table) => AccessOf(model, table)?.Kind;

        /// <summary>Whether the metadata hides <paramref name="table"/>, which model load asks of a store in use.</summary>
        public static bool IsHiddenByRule(IDbModel model, IDbTable table) =>
            model.HiddenTables.Contains(table) && AccessOf(model, table) is not { HiddenByRule: false };

        /// <summary><see cref="KindOf"/> with what the base rules open of the table.</summary>
        public static EngineTableAccess? AccessOf(IDbModel model, IDbTable table)
        {
            bool IsTable(IDbTable other) =>
                string.Equals(other.TableSchema, table.TableSchema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.DbName, table.DbName, StringComparison.OrdinalIgnoreCase);

            if (model is DbModel { EngineTables: { Count: > 0 } engineTables })
                return engineTables.FirstOrDefault(t => IsTable(t.Key)).Value;
            return model.GetMetadataValue(MetadataKeys.Cdc.OutboxTable) is { } name
                   && ModelTableReference.Find(model, name) is { } outbox && IsTable(outbox)
                ? new EngineTableAccess(EngineTable.Outbox, EngineTableAccess.Closed)
                : null;
        }

        /// <summary>
        /// Valid rules that leave such a table other than the author may expect: one that lists its actions or its
        /// tenant without opening it, and an opened outbox or change set table whose rows carry tenants nothing scopes it by.
        /// </summary>
        public IEnumerable<string> Advisories(
            DbModel model, IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            foreach (var (table, (kind, _)) in model.EngineTables)
            {
                var name = $"{table.TableSchema}.{table.DbName}";
                if (model.HiddenTables.Contains(table))
                {
                    var byActions = kind.OpenedByActions.Count > 0;
                    bool IsSet(string key) => byActions
                        ? table.GetMetadataValue(key) is not null
                        : key == MetadataKeys.Policy.Actions && _baseRules.NamedTableValue(table.TableSchema, table.DbName, key) is not null;
                    if ((IsSet(MetadataKeys.Policy.Actions) || IsSet(MetadataKeys.Security.TenantFilter))
                        && !SignInTables.IsDecision(SignInTables.NamedVisibility(_baseRules, additionalMetadata, table.TableSchema, table.DbName)))
                        yield return $"{name} is {kind.Name} and is not served, although a rule sets its " +
                            (IsSet(MetadataKeys.Policy.Actions) ? MetadataKeys.Policy.Actions : MetadataKeys.Security.TenantFilter) + ". " +
                            (byActions
                                ? $"To serve it, name it without a wildcard in a base rule that sets '{MetadataKeys.Policy.Actions}: read'; "
                                : $"To serve it for reading, add '{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Visible}' to that rule; ") +
                            $"'{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Hidden}' ends this message.";
                }
                else if ((kind == EngineTable.Outbox ? MetadataKeys.Cdc.EmitEvents
                             : kind == EngineTable.ChangeSets ? MetadataKeys.Deferred.Deferrable : null) is { } source
                         && table.GetMetadataValue(MetadataKeys.Security.TenantFilter) is null
                         && model.Tables.Any(t => t.GetMetadataValue(MetadataKeys.Security.TenantFilter) is not null
                                                  && t.GetMetadataValue(source) is not null))
                    yield return $"{name} is {kind.Name} and is served without a {MetadataKeys.Security.TenantFilter}, so every caller who may " +
                        $"read it sees the rows of every tenant. To scope it, set '{MetadataKeys.Security.TenantFilter}: tenant' on it.";
            }
        }

        private IReadOnlySet<PolicyAction> OpenedBy(
            EngineTable kind, IDbTable table, IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            string? Named(string key) => SignInTables.NamedValue(_baseRules, additionalMetadata, table.TableSchema, table.DbName, key);

            var visibility = Named(MetadataKeys.Ui.Visibility);
            if (string.Equals(visibility, MetadataKeys.Ui.Hidden, StringComparison.OrdinalIgnoreCase))
                return EngineTableAccess.Closed;
            var opened = new HashSet<PolicyAction>();
            if (string.Equals(visibility, MetadataKeys.Ui.Visible, StringComparison.OrdinalIgnoreCase))
                opened.Add(PolicyAction.Read);
            if (kind.OpenedByActions.Count > 0)
                opened.UnionWith(kind.OpenedByActions.Intersect(ActionsIn(Named(MetadataKeys.Policy.Actions)) ?? kind.OpenedByActions));
            return opened;
        }

        /// <summary>The actions a <c>policy-actions</c> value lists, or null when it can't be read: the table stays served, and model load refuses it.</summary>
        private static IEnumerable<PolicyAction>? ActionsIn(string? policyActions)
        {
            try { return PolicyConfigCollector.ParseActions(policyActions).Keys; }
            catch (InvalidOperationException) { return null; }
        }

        /// <summary>
        /// Takes <c>read</c> out of the <c>policy-actions</c> in force on a table opened for another action only: a wildcard
        /// rule or a profile may have added it. False when no action is left, which would mean no policy at all.
        /// </summary>
        private static bool CloseReading(DbTable table)
        {
            var actions = table.GetMetadataValue(MetadataKeys.Policy.Actions);
            if (ActionsIn(actions) is not { } listed)
                return true;
            var kept = listed.Where(a => a != PolicyAction.Read).ToList();
            if (kept.Count == 0)
                return false;
            table.Metadata[MetadataKeys.Policy.Actions] = PolicyConfigCollector.KeepActions(actions!, kept);
            return true;
        }
    }
}
