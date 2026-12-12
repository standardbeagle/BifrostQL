using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.DataTools.Search;
using BifrostQL.Dba.DataTools.ViewDiff;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;
using BifrostQL.UI.Web;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>
    /// The Performance pane's data-tools kinds (spec slice G): column search, the raw-vs-API view
    /// diff, the data-issue finders, and the whole-database search. Parsing, table resolution and column validation only; the
    /// SQL lives in <c>BifrostQL.Dba/DataTools</c>. A table is resolved schema-qualified on the
    /// loaded (raw, default-profile) model, and every column the client names must be one of that
    /// table's <see cref="IDbTable.Columns"/>; a miss is the same client-caused 400 for an unknown
    /// table or column, and its wire text carries no name. Registered on both transports, like
    /// <see cref="DbaBridgeHandlers"/>.
    /// </summary>
    public sealed class DataToolsBridgeHandlers
    {
        /// <summary>Every kind this registers, for the registration tests.</summary>
        public static readonly IReadOnlyList<string> Kinds =
        [
            "dba-column-search", "dba-view-diff", "dba-find-orphans", "dba-find-duplicates", "dba-profile-columns", "dba-search",
        ];

        /// <summary>The one refusal for a table the loaded model does not have.</summary>
        public const string TableNotFoundMessage = "The table is not part of the loaded schema.";

        /// <summary>The one refusal for a column the table does not have.</summary>
        public const string ColumnNotFoundMessage = "A column is not part of this table.";

        /// <summary>Default command timeouts per kind, in seconds.</summary>
        internal static class Timeouts
        {
            public const int ColumnSearch = 30, ViewDiff = 60, Finders = 120, Profile = 120, Search = 30;
        }

        private readonly ConnectionState _state;
        private readonly DbaServices _dba;
        private readonly IServiceProvider _services;
        private readonly ViewDiffService _viewDiff;
        // One per handler set (one per host): it keeps the size measurement for a minute per connection.
        private readonly DbaSearchGate _searchGate = new();

        public DataToolsBridgeHandlers(ConnectionState state, DbaServices dba, IServiceProvider services)
        {
            _state = state;
            _dba = dba;
            _services = services;
            _viewDiff = new ViewDiffService(services);
        }

        public void Register(IBridgeRegistry bridge)
        {
            bridge.Register("dba-column-search", ColumnSearchAsync);
            bridge.Register("dba-view-diff", ViewDiffAsync);
            bridge.Register("dba-find-orphans", FindOrphansAsync);
            bridge.Register("dba-find-duplicates", FindDuplicatesAsync);
            bridge.Register("dba-profile-columns", ProfileColumnsAsync);
            bridge.Register("dba-search", SearchAsync);
        }

        private Task<DbaSession> SessionAsync(int timeoutSeconds, CancellationToken ct)
        {
            var active = _state.RequireActive();
            return _dba.Sessions.CreateAsync(active, active.ConnectionString, active.Provider, timeoutSeconds, false, ct);
        }

        private Task<IDbModel> ModelAsync() => BridgeModel.ResolveAsync(_services);

        private async Task<object?> ColumnSearchAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.ColumnSearch(payload);
            var session = await SessionAsync(Timeouts.ColumnSearch, ct);
            var model = await ModelAsync();
            return await Classified(session, DbaFeatures.ColumnSearch,
                () => session.Provider.ColumnSearch.SearchAsync(session, model, request, ct));
        }

        private async Task<object?> SearchAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.Search(payload);
            var session = await SessionAsync(Timeouts.Search, ct);
            var model = await ModelAsync();
            return await Classified(session, DbaFeatures.Search,
                () => session.Provider.Search.SearchAsync(session, model, request, _searchGate, ct));
        }

        private async Task<object?> ViewDiffAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.ViewDiff(payload);
            var session = await SessionAsync(Timeouts.ViewDiff, ct);
            var model = await ModelAsync();
            var table = ResolveTable(model, request.Schema, request.Table, "dba-view-diff");
            return await Classified(session, DbaFeatures.ViewDiff,
                () => _viewDiff.DiffAsync(session, model, table, request, ct));
        }

        private async Task<object?> FindOrphansAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.FindOrphans(payload);
            var session = await SessionAsync(Timeouts.Finders, ct);
            var model = await ModelAsync();
            var links = OrphanLinks(model, request);
            return await Classified(session, DbaFeatures.DataFinders,
                () => session.Provider.Finders.FindOrphansAsync(session, links, request, ct));
        }

        private async Task<object?> FindDuplicatesAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.FindDuplicates(payload);
            var session = await SessionAsync(Timeouts.Finders, ct);
            var model = await ModelAsync();
            var table = ResolveTable(model, request.Schema, request.Table, "dba-find-duplicates");
            var columns = ResolveColumns(table, request.Columns, "dba-find-duplicates");
            return await Classified(session, DbaFeatures.DataFinders,
                () => session.Provider.Finders.FindDuplicatesAsync(session, table, columns, request, ct));
        }

        private async Task<object?> ProfileColumnsAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.ProfileColumns(payload);
            var session = await SessionAsync(Timeouts.Profile, ct);
            var model = await ModelAsync();
            var table = ResolveTable(model, request.Schema, request.Table, "dba-profile-columns");
            var columns = request.Columns is { } named
                ? ResolveColumns(table, named, "dba-profile-columns")
                : table.Columns.OrderBy(c => c.OrdinalPosition).ToList();
            return await Classified(session, DbaFeatures.DataFinders,
                () => session.Provider.Finders.ProfileAsync(session, table, columns, request, ct));
        }

        /// <summary>
        /// The table <paramref name="schema"/>.<paramref name="name"/> names on the loaded model,
        /// hidden tables included (the data tools are the database owner's view). Schema-qualified
        /// only: a bare name two schemas share is never guessed.
        /// </summary>
        internal static IDbTable ResolveTable(IDbModel model, string schema, string name, string kind)
        {
            if (model.TryGetTableFromDbName(schema, name, out var table))
                return table;
            var hidden = model.HiddenTables.FirstOrDefault(t =>
                string.Equals(t.TableSchema, schema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.DbName, name, StringComparison.OrdinalIgnoreCase));
            if (hidden is not null)
                return hidden;
            throw BifrostErrorSink.LookupMiss(
                TableNotFoundMessage,
                $"{kind}: table '{LogText.Escape(schema)}.{LogText.Escape(name)}' is not in the loaded model.",
                nameof(DataToolsBridgeHandlers));
        }

        /// <summary>Each named column as the table's own <see cref="ColumnDto"/>, in the order named.</summary>
        internal static IReadOnlyList<ColumnDto> ResolveColumns(IDbTable table, IReadOnlyList<string> names, string kind)
        {
            var resolved = new List<ColumnDto>(names.Count);
            foreach (var name in names)
            {
                var column = table.Columns.FirstOrDefault(c => string.Equals(c.DbName, name, StringComparison.Ordinal))
                    ?? table.Columns.FirstOrDefault(c => string.Equals(c.DbName, name, StringComparison.OrdinalIgnoreCase));
                if (column is null)
                    throw BifrostErrorSink.LookupMiss(
                        ColumnNotFoundMessage,
                        $"{kind}: column '{LogText.Escape(name)}' is not on '{table.TableSchema}.{table.DbName}'.",
                        nameof(DataToolsBridgeHandlers));
                resolved.Add(column);
            }
            return resolved;
        }

        /// <summary>
        /// The links the orphan finder scans: every to-one link of the model whose child table is
        /// in <see cref="DbaFindOrphansRequest.Schema"/> (and is <see cref="DbaFindOrphansRequest.Table"/>
        /// when named), of the requested source. Declared foreign keys are <c>constraint</c> links;
        /// the naming-convention links <c>TableRelationshipOrchestrator</c> infers are <c>inferred</c>.
        /// Polymorphic links are left out: their parent depends on a discriminator value.
        /// </summary>
        internal static IReadOnlyList<TableLinkDto> OrphanLinks(IDbModel model, DbaFindOrphansRequest request)
        {
            IEnumerable<IDbTable> children = model.Tables.Concat(model.HiddenTables)
                .Where(t => string.Equals(t.TableSchema, request.Schema, StringComparison.OrdinalIgnoreCase));
            if (request.Table is { } named)
                children = [ResolveTable(model, request.Schema, named, "dba-find-orphans")];

            var wantConstraints = request.Include is "constraints" or "both";
            var wantInferred = request.Include is "inferred" or "both";
            var links = new List<TableLinkDto>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in children.OrderBy(t => t.DbName, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var link in child.SingleLinks.Values.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (link.TypePredicate is not null || link.RelationshipKind == TableLinkRelationshipKind.Polymorphic)
                        continue;
                    if (link.ChildIds.Count == 0 || link.ChildIds.Count != link.ParentIds.Count)
                        continue;
                    var isConstraint = link.RelationshipKind == TableLinkRelationshipKind.ForeignKey;
                    if (isConstraint ? !wantConstraints : !wantInferred)
                        continue;
                    // One scan per child columns -> parent table pair, however many names the model gives it.
                    var identity = $"{child.TableSchema}.{child.DbName}({string.Join(",", link.ChildIds.Select(c => c.DbName))})->" +
                        $"{link.ParentTable.TableSchema}.{link.ParentTable.DbName}";
                    if (seen.Add(identity))
                        links.Add(link);
                }
            }
            return links;
        }

        /// <summary>A permission or timeout error an implementation let escape becomes the section's reason, not a 500.</summary>
        private static async Task<DbaSection<T>> Classified<T>(DbaSession session, string feature, Func<Task<DbaSection<T>>> call)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (DbaErrorClassifier.TryUnavailable(ex, session.Engine, feature, out var why))
            {
                return DbaSection<T>.Missing(why);
            }
        }
    }
}
