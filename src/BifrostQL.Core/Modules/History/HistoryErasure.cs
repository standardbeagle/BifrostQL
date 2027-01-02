using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Modules.History
{
    /// <summary>
    /// The right-to-erasure signal that a retention/erasure purge hands to the
    /// change-history writer, plus the SQL the writer emits to tombstone a trail.
    ///
    /// <para><b>Why a signal is needed.</b> A retention purge deletes a row through the
    /// SAME mutation pipeline as any other delete, so <see cref="HistoryMutationHook"/> fires
    /// for it. Its default delete behaviour records the row's before-image into the trail —
    /// but for an erasure purge that would RE-PERSIST the very PII the purge exists to erase,
    /// and the entity's EXISTING trail rows are themselves that PII. The engine therefore
    /// marks an erasure purge so the writer switches from "append a before-image" to
    /// "tombstone the trail" (see <see cref="HistoryMutationHook"/>).</para>
    ///
    /// <para><b>Why the marker is an opaque object reference, not a bool/string.</b> The
    /// signal travels in the delete's <c>UserContext</c> — the one channel the background
    /// engine fully controls (it also injects the hard-delete role there). A boolean or
    /// string flag could be FORGED by a caller whose identity projection happens to carry a
    /// same-named claim, letting them delete a row AND wipe its whole audit trail. The marker
    /// is a process-unique <see cref="object"/> reference created at static init: an external
    /// identity claim deserializes to a JSON scalar and can never be reference-equal to it, so
    /// erasure mode is unforgeable by construction — only code holding
    /// <see cref="Marker"/> can request it, and the field is internal, so that is code inside
    /// Core's <c>InternalsVisibleTo</c> boundary.</para>
    /// </summary>
    public static class HistoryErasure
    {
        /// <summary>
        /// The <c>UserContext</c> key under which a purge places <see cref="Marker"/> to
        /// request erasure/tombstone handling. The value MUST be <see cref="Marker"/> itself;
        /// any other value (including <c>true</c>) is ignored — see the class remarks.
        /// </summary>
        public const string ContextKey = "bifrost.history.erasure-purge";

        /// <summary>
        /// The process-unique sentinel a purge stores under <see cref="ContextKey"/>. Opaque
        /// and reference-compared, so it cannot be reproduced from deserialized identity
        /// claims. Placed by the retention purge engine, read only by
        /// <see cref="IsErasurePurge"/>. Internal: only BifrostQL.Core and the assemblies on
        /// its <c>InternalsVisibleTo</c> list can read it, so BifrostQL.Mcp and every
        /// out-of-tree <c>IMutationIntentExecutor</c> caller cannot request erasure.
        /// </summary>
        internal static readonly object Marker = new();

        /// <summary>The <c>op</c> value recorded for an erasure tombstone row.</summary>
        public const string EraseOp = "erase";

        /// <summary>The <c>op</c> value of the entry that says which columns of a row were cleared (<c>clear-columns</c>).</summary>
        public const string ClearOp = "clear";

        /// <summary>
        /// Whether this mutation's user context carries the unforgeable erasure marker. True
        /// ONLY when the value under <see cref="ContextKey"/> is reference-equal to
        /// <see cref="Marker"/>, so a forged same-named claim never trips it.
        /// </summary>
        public static bool IsErasurePurge(IDictionary<string, object?> userContext)
            => userContext.TryGetValue(ContextKey, out var value) && ReferenceEquals(value, Marker);

        /// <summary>
        /// Whether this write is an erasure purge that physically removed its row. A purge the
        /// pipeline turned into a soft delete arrives as an update, leaves the row in place and
        /// is recorded like any other write. A purge that waited for approval says so in its
        /// <see cref="ApprovedReplay"/>.
        /// </summary>
        internal static bool Erases(MutationObserverContext context)
            => context.MutationType == MutationType.Delete
               && (IsErasurePurge(context.UserContext) || ApprovedReplay.Of(context.MutationState) is { ErasesRow: true });

        /// <summary>
        /// The DELETE that purges an entity's existing trail rows during erasure, scoped by
        /// the trail's <c>entity</c> + <c>entity_id</c> columns (the serialized primary key). The
        /// trail column's own collation decides, which may ignore letter case where the tracked
        /// table does not: <see cref="HistoryTrailPurge"/> says when that is exact enough. Emitted entirely through <see cref="ISqlDialect"/> — no
        /// dialect literal — so it renders valid on every supported dialect; the two
        /// placeholders bind to the <c>entity</c>/<c>entity_id</c> parameters the writer adds.
        /// Each placeholder compares in the trail column's own type, the rule every key
        /// comparison follows: PostgreSQL will not compare a text parameter to the
        /// documented <c>JSONB</c> <c>entity_id</c>, so an uncast purge fails every erasure.
        /// </summary>
        public static string BuildTrailPurgeSql(
            ISqlDialect dialect, IDbTable historyTable, string historyTableRef, string entity, string entityId)
            => BuildTrailPurgeSql(dialect, historyTable, historyTableRef, entity, new[] { entityId });

        /// <summary>
        /// The same DELETE for the trails of several rows of one <paramref name="entity"/>. The n-th id
        /// binds to <see cref="EntityIdParameter"/>, the first one being <c>entity_id</c>.
        /// </summary>
        internal static string BuildTrailPurgeSql(
            ISqlDialect dialect, IDbTable historyTable, string historyTableRef, string entity, IReadOnlyList<string> entityIds)
        {
            return $"DELETE FROM {historyTableRef} WHERE {TrailTest(dialect, historyTable, entity, entityIds)};";
        }

        /// <summary>The condition that holds for the trail rows of <paramref name="entityIds"/>, as the erasure's DELETE binds it.</summary>
        internal static string TrailTest(ISqlDialect dialect, IDbTable historyTable, string entity, IReadOnlyList<string> entityIds)
        {
            var entityTest = Resolvers.DbParameterBinder.KeyComparison(
                dialect, historyTable, MetadataKeys.History.Column.Entity, entity);
            string entityIdTest;
            if (ComparesJsonOnlyWithJson(dialect, historyTable))
                entityIdTest = $"({string.Join(" OR ", entityIds.Select((_, i) =>
                    $"{dialect.EscapeIdentifier(MetadataKeys.History.Column.EntityId)}=CAST({dialect.AssignmentPlaceholder(EntityIdParameter(i), null)} AS JSON)"))})";
            else
                entityIdTest = entityIds.Count == 1
                    ? Resolvers.DbParameterBinder.KeyComparison(dialect, historyTable, MetadataKeys.History.Column.EntityId, entityIds[0])
                    : Resolvers.DbParameterBinder.KeyIsAnyOf(dialect, historyTable, MetadataKeys.History.Column.EntityId, entityIds, EntityIdParameter);
            return $"{entityTest} AND {entityIdTest}";
        }

        // MySQL takes text beside a JSON column for a JSON string, which no serialized key equals, and has no IN for
        // JSON. PostgreSQL's dialect casts the parameter itself.
        private static bool ComparesJsonOnlyWithJson(ISqlDialect dialect, IDbTable historyTable)
            => historyTable.ColumnLookup.TryGetValue(MetadataKeys.History.Column.EntityId, out var column)
               && string.Equals(column.DataType, "json", StringComparison.OrdinalIgnoreCase)
               && dialect.CastParameterReference("@json", column.DataType) == "@json";

        internal static string EntityIdParameter(int index)
            => index == 0 ? MetadataKeys.History.Column.EntityId : $"{MetadataKeys.History.Column.EntityId}_{index}";
    }
}
