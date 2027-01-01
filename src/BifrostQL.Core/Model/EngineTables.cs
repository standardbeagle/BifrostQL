using System;
using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Deferred;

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

        /// <summary>
        /// The two tables of the undo store, written by <see cref="DeferredDeltaMutationHook"/> and the undo, release
        /// and review engines. Their names are fixed, so a table with the name and the columns is meant in any database.
        /// </summary>
        public static readonly IReadOnlyList<EngineTableReference> UndoStore =
        [
            new(new("part of the undo store", UndoWriters, MetadataKeys.Deferred.ChangeSet.Columns), MetadataKeys.Deferred.ChangeSet.Table),
            new(new("part of the undo store", UndoWriters, MetadataKeys.Deferred.ChangeSetDelta.Columns), MetadataKeys.Deferred.ChangeSetDelta.Table),
        ];

        /// <summary>The model metadata keys whose value names an engine table, with the kind each one names.</summary>
        public static readonly IReadOnlyList<(string Key, EngineTable Kind)> Settings = [(MetadataKeys.Cdc.OutboxTable, Outbox)];

        private const string UndoWriters = "writes to a deferrable table, the undo and review of a change set, the release pass";
    }

    /// <summary>
    /// A table name the host configures for <paramref name="Kind"/>. <paramref name="IsOwn"/>: it is a name in this
    /// endpoint's own database. Without it, only a table that has the kind's columns is meant, because another
    /// endpoint's database may use the name for something else.
    /// </summary>
    internal sealed record EngineTableReference(EngineTable Kind, string Table, bool IsOwn = false);

    /// <summary>An engine table of a model, with the actions the endpoint's base rules open to API callers.</summary>
    internal sealed record EngineTableAccess(EngineTable Kind, IReadOnlySet<PolicyAction> Opened)
    {
        public static readonly IReadOnlySet<PolicyAction> Closed = new HashSet<PolicyAction>();
        public static readonly IReadOnlySet<PolicyAction> ReadOnly = new HashSet<PolicyAction> { PolicyAction.Read };
    }

    /// <summary>
    /// What a served model shows of the tables BifrostQL writes itself (<see cref="EngineTable"/>). Such a
    /// table is hidden unless the endpoint's base metadata names it, <c>schema.table</c> without a wildcard,
    /// and sets <c>visibility: visible</c>; a profile may still hide it, and never opens it. Opened, it is
    /// read only: no write through the API reaches it (<see cref="Resolvers.TableMutationPipeline"/>).
    /// <para>The base rules are held here, apart from the rules a model is built with, so that every
    /// profile of an endpoint gets one answer. The references are what the rest of the host configures; the
    /// model's own <c>outbox-table</c> is read from its metadata.</para>
    /// <para>The undo store (<see cref="EngineTable.UndoStore"/>) is one of them in a model with no <c>deferrable</c>
    /// table. A model that has one serves the store: <c>change_sets</c> for reading, and
    /// <c>change_set_deltas</c> with every read refused (<see cref="DeferredConfig.IsDeltaStore"/>).</para>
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
        /// means, by the name it gives, and every table the rule applies to, with its access. <paramref name="isHidden"/> is the model's own answer before
        /// the rule: a bare name that fits several tables keeps meaning the one that was served.
        /// </summary>
        public (IReadOnlyDictionary<string, IDbTable> Own, IReadOnlyDictionary<IDbTable, EngineTableAccess> All) Apply(
            IReadOnlyCollection<DbTable> tables, IDictionary<string, object?> modelMetadata,
            IDictionary<string, IDictionary<string, object?>>? additionalMetadata, Func<IDbTable, bool> isHidden)
        {
            IDbTable? Find(string reference) =>
                ModelTableReference.Find(tables.Where(t => !isHidden(t)), reference) ?? ModelTableReference.Find(tables, reference);

            var own = new Dictionary<string, IDbTable>(StringComparer.OrdinalIgnoreCase);
            var named = new Dictionary<IDbTable, EngineTable>();
            foreach (var reference in ReferencesIn(modelMetadata))
                if (Find(reference.Table) is { } table)
                {
                    own[reference.Table] = table;
                    named.TryAdd(table, reference.Kind);
                }
            foreach (var reference in ReferencesIn(_baseRules, additionalMetadata))
                if (Find(reference.Table) is { } table)
                    named.TryAdd(table, reference.Kind);

            var references = DeferredConfig.UsesUndo(tables) ? _hostReferences : _hostReferences.Concat(EngineTable.UndoStore).ToList();
            var all = new Dictionary<IDbTable, EngineTableAccess>();
            foreach (var table in tables)
            {
                var kind = named.GetValueOrDefault(table)
                    ?? references.FirstOrDefault(r => ModelTableReference.Find([table], r.Table) is not null
                                                          && (r.IsOwn || ModelTableReference.HasColumns(table, r.Kind.Columns)))?.Kind;
                if (kind is null)
                    continue;
                var opened = OpenedBy(table, additionalMetadata);
                all.Add(table, new EngineTableAccess(kind, opened));
                if (opened.Count == 0)
                    table.Metadata[MetadataKeys.Ui.Visibility] = MetadataKeys.Ui.Hidden;
                table.LoginGrants = TableWriteGrants.None;
            }
            return (own, all);
        }

        /// <summary>The tables the metadata's <see cref="EngineTable.Settings"/> name. A metadata source wins over the rule strings.</summary>
        public static IEnumerable<EngineTableReference> ReferencesIn(
            MetadataLoader rules, IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            var root = new Dictionary<string, object?>();
            rules.ApplyDatabaseMetadata(root);
            if (additionalMetadata is not null && additionalMetadata.TryGetValue(":root", out var additional))
                foreach (var (key, value) in additional)
                    root[key] = value;
            return ReferencesIn(root);
        }

        private static IEnumerable<EngineTableReference> ReferencesIn(IDictionary<string, object?> modelMetadata)
        {
            foreach (var (key, kind) in EngineTable.Settings)
                if (modelMetadata.TryGetValue(key, out var value) && value?.ToString() is { } name && !string.IsNullOrWhiteSpace(name))
                    yield return new EngineTableReference(kind, name.Trim());
        }

        /// <summary>
        /// The kind of engine table <paramref name="table"/> is in <paramref name="model"/>, or null for a table of the
        /// application. Compared by name: the table may come from another load of the same model.
        /// </summary>
        public static EngineTable? KindOf(IDbModel model, IDbTable table) => AccessOf(model, table)?.Kind;

        /// <summary><see cref="KindOf"/> with what the base rules open of the table.</summary>
        public static EngineTableAccess? AccessOf(IDbModel model, IDbTable table)
        {
            bool IsTable(IDbTable other) =>
                string.Equals(other.TableSchema, table.TableSchema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.DbName, table.DbName, StringComparison.OrdinalIgnoreCase);

            if (model is DbModel { EngineTables: { Count: > 0 } engineTables })
                return engineTables.FirstOrDefault(t => IsTable(t.Key)).Value;
            return EngineTable.Settings
                .Where(s => model.GetMetadataValue(s.Key) is { } name && ModelTableReference.Find(model, name) is { } named && IsTable(named))
                .Select(s => new EngineTableAccess(s.Kind, EngineTableAccess.Closed)).FirstOrDefault();
        }

        /// <summary>
        /// Valid rules that leave such a table other than the author may expect: one that lists its actions
        /// without opening it, and an opened outbox whose rows carry tenants nothing scopes it by.
        /// </summary>
        public IEnumerable<string> Advisories(
            DbModel model, IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            foreach (var (table, (kind, _)) in model.EngineTables)
            {
                var name = $"{table.TableSchema}.{table.DbName}";
                if (model.HiddenTables.Contains(table))
                {
                    if (_baseRules.NamedTableValue(table.TableSchema, table.DbName, MetadataKeys.Policy.Actions) is not null
                        && !SignInTables.IsDecision(SignInTables.NamedVisibility(_baseRules, additionalMetadata, table.TableSchema, table.DbName)))
                        yield return $"{name} is {kind.Name} and is not served, although a rule sets its {MetadataKeys.Policy.Actions}. " +
                            $"To serve it for reading, add '{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Visible}' to that rule; " +
                            $"'{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Hidden}' ends this message.";
                }
                else if (kind == EngineTable.Outbox
                         && table.GetMetadataValue(MetadataKeys.Security.TenantFilter) is null
                         && model.Tables.Any(t => t.GetMetadataValue(MetadataKeys.Security.TenantFilter) is not null
                                                  && t.GetMetadataValue(MetadataKeys.Cdc.EmitEvents) is not null))
                    yield return $"{name} is {kind.Name} and is served without a {MetadataKeys.Security.TenantFilter}, so every caller who may " +
                        $"read it sees the events of every tenant. To scope it, set '{MetadataKeys.Security.TenantFilter}: tenant' on it.";
            }
        }

        private IReadOnlySet<PolicyAction> OpenedBy(IDbTable table, IDictionary<string, IDictionary<string, object?>>? additionalMetadata) =>
            string.Equals(
                SignInTables.NamedVisibility(_baseRules, additionalMetadata, table.TableSchema, table.DbName),
                MetadataKeys.Ui.Visible, StringComparison.OrdinalIgnoreCase)
                ? EngineTableAccess.ReadOnly
                : EngineTableAccess.Closed;
    }
}
