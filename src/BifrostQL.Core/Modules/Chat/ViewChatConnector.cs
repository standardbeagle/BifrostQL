using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Utils;
using static BifrostQL.Core.Modules.Chat.ViewSpecValidator;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// The chat view tools (<see cref="ChatViewTools"/>): <c>show_grid</c>, <c>show_chart</c>,
    /// <c>show_pivot</c> and <c>build_dashboard</c> hand the client a live view, and
    /// <c>pin_to_dashboard</c> proposes pinning one. The tools belong to the model, not to a
    /// table (<see cref="IChatModelConnector"/>): each takes a <c>table</c> from the model's
    /// <c>chat-connector: explore</c> tables, and a model with none gets no view tools.
    /// <para>A view is a validated spec (<see cref="ChatViewSpec"/>): GraphQL names checked
    /// against the model the chat runs on and the caller's read projection
    /// (<see cref="ViewSpecValidator"/>), and the model's filter as GraphQL filter JSON
    /// (<see cref="TableFilterJson"/>). It never carries SQL, GraphQL text or the rows: the
    /// client builds its query from the spec and fetches the rows itself, under its own
    /// identity, so every row it shows passes the same transformers and row ceiling as any
    /// GraphQL read. What the MODEL reads is a summary the connector computed once through
    /// <see cref="IQueryIntentExecutor"/> under the caller's auth context (tenant, soft-delete,
    /// policy, the pinned profile): a grid's first rows, a chart's groups from
    /// <see cref="AggregateIntentCompiler"/>, a pivot's first rows from the pivot seam, each
    /// capped with a sentinel row and reported as <c>truncated</c>, never as complete.</para>
    /// <para><c>pin_to_dashboard</c> writes nothing (no reads either): the proposal reaches the
    /// client as a <c>pin-proposal</c> event and the user's click saves it through the client's
    /// own saved-objects store. Refusals are <see cref="ChatToolInputException"/>s naming only
    /// what the tools advertise; any other failure reaches the model as its type name only.</para>
    /// </summary>
    public sealed class ViewChatConnector : IChatModelConnector
    {
        /// <summary>The most rows (grid, pivot) or groups (chart) a view's summary and preview carry.</summary>
        public const int SummaryRows = ChatViewPreview.MaxRows;

        private readonly IQueryIntentExecutor _reads;
        private readonly ChatConnectorOptions _options;
        private readonly ShownChatViews _shownViews = new();

        public ViewChatConnector(IQueryIntentExecutor reads, ChatConnectorOptions? options = null)
        {
            _reads = reads ?? throw new ArgumentNullException(nameof(reads));
            _options = options ?? new ChatConnectorOptions();
        }

        /// <inheritdoc />
        public int Priority => 130;

        /// <inheritdoc />
        public IReadOnlyList<ChatToolDefinition> GetToolDefinitions(IDbModel model, ChatConnectorBinding binding) =>
            Array.Empty<ChatToolDefinition>();

        /// <inheritdoc />
        public IReadOnlyList<ChatToolDefinition> GetModelToolDefinitions(
            IDbModel model, IReadOnlyList<ChatConnectorBinding> bindings)
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(bindings);
            var tables = bindings.Where(b => b.Config.Explore).Select(b => b.Table).ToList();
            if (tables.Count == 0)
                return Array.Empty<ChatToolDefinition>();
            return ViewToolSchemas.Build(model, tables);
        }

        /// <inheritdoc />
        public async Task<ChatToolResult> ExecuteAsync(
            string toolName,
            string inputJson,
            string? endpoint,
            IDictionary<string, object?> authContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(authContext);
            using var document = ParseObject(inputJson);
            var input = document.RootElement;
            var conversation = ShownChatViews.Conversation.Of(endpoint, authContext);

            if (toolName == ChatViewTools.PinToDashboard)
                return Pin(input, conversation);

            if (!ChatViewTools.KindByTool.ContainsKey(toolName))
                throw new ChatToolInputException($"Unknown view tool '{toolName}'.");

            // The model the stamped profile (if any) selects: the same one the tool set came from.
            var model = await _reads.GetModelAsync(endpoint, authContext);
            var scope = new Scope(model, authContext);
            var run = new Run(_reads, model, endpoint, authContext, cancellationToken);

            var result = await ShowAsync(toolName, scope, run, input);
            _shownViews.Add(result.View!.ViewId, conversation);
            return result;
        }

        private async Task<ChatToolResult> ShowAsync(string toolName, Scope scope, Run run, JsonElement input)
        {
            switch (toolName)
            {
                case ChatViewTools.ShowGrid:
                {
                    var shown = await run.GridAsync(Grid(scope, input), _options.ExplorePayloadCharCap);
                    return Result(shown, ChatViewKinds.Grid);
                }
                case ChatViewTools.ShowChart:
                {
                    var shown = await run.ChartAsync(Chart(scope, input), _options.ExplorePayloadCharCap);
                    return Result(shown, ChatViewKinds.Chart);
                }
                case ChatViewTools.ShowPivot:
                {
                    var shown = await run.PivotAsync(Pivot(scope, input), _options.ExplorePayloadCharCap);
                    return Result(shown, ChatViewKinds.Pivot);
                }
                default:
                    return await DashboardAsync(run, Dashboard(scope, input));
            }
        }

        private static ChatToolResult Result(Shown shown, string kind)
        {
            var view = ChatViewSpec.Create(kind, shown.Title, Element(shown.Spec), shown.Preview);
            shown.Summary["viewId"] = view.ViewId;
            return new ChatToolResult { TextPayload = shown.Summary.ToJsonString(), View = view };
        }

        private async Task<ChatToolResult> DashboardAsync(Run run, DashboardPlan plan)
        {
            // Each tile's summary gets its share of the payload cap, so eight tiles fit as one does.
            var tileCap = Math.Max(1, _options.ExplorePayloadCharCap / plan.Tiles.Count);
            var specTiles = new JsonArray();
            var summaryTiles = new JsonArray();
            int x = 0, y = 0, rowHeight = 0, number = 0;
            foreach (var tile in plan.Tiles)
            {
                number++;
                var shown = tile.View switch
                {
                    ChartPlan chart => await run.ChartAsync(chart, tileCap),
                    GridPlan grid => await run.GridAsync(grid, tileCap),
                    _ => throw new InvalidOperationException("A dashboard tile is a chart or a table."),
                };
                if (x + tile.Width > DashboardColumns)
                {
                    x = 0;
                    y += rowHeight;
                    rowHeight = 0;
                }
                var id = $"t{number}";
                specTiles.Add(new JsonObject
                {
                    ["id"] = id,
                    ["kind"] = tile.Kind,
                    ["title"] = shown.Title,
                    ["spec"] = shown.Spec,
                    ["layout"] = new JsonObject { ["x"] = x, ["y"] = y, ["w"] = tile.Width, ["h"] = tile.Height },
                });
                summaryTiles.Add(new JsonObject
                {
                    ["id"] = id,
                    ["kind"] = tile.Kind,
                    ["title"] = shown.Title,
                    ["result"] = shown.Summary,
                });
                x += tile.Width;
                rowHeight = Math.Max(rowHeight, tile.Height);
            }

            var spec = new JsonObject { ["title"] = plan.Title, ["tiles"] = specTiles };
            var view = ChatViewSpec.Create(ChatViewKinds.Dashboard, plan.Title, Element(spec));
            var summary = new JsonObject
            {
                ["title"] = plan.Title,
                ["tiles"] = summaryTiles,
                ["view"] = $"The user now sees the dashboard '{plan.Title}' with {plan.Tiles.Count} live tiles. " +
                           "Each tile's result is what it shows; describe them, do not repeat every number.",
                ["viewId"] = view.ViewId,
            };
            return new ChatToolResult { TextPayload = summary.ToJsonString(), View = view };
        }

        private ChatToolResult Pin(JsonElement input, ShownChatViews.Conversation conversation)
        {
            var proposal = ViewSpecValidator.Pin(input);
            // One text for an id no view has and for another conversation's view.
            if (!_shownViews.Contains(proposal.ViewId, conversation))
                throw new ChatToolInputException(
                    "No view in this conversation has that viewId. Show the view again and use the viewId the tool returns.");
            var summary = new JsonObject
            {
                ["proposed"] = true,
                ["viewId"] = proposal.ViewId,
                ["dashboard"] = proposal.Dashboard,
                ["message"] =
                    $"Proposed. The user sees a card offering to pin the view to '{proposal.Dashboard}'; nothing is saved " +
                    "until they click it. Tell them the pin is waiting for them; do not say it is pinned.",
            };
            if (proposal.Title is not null)
                summary["title"] = proposal.Title;
            return new ChatToolResult { TextPayload = summary.ToJsonString(), PinProposal = proposal };
        }

        private static JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);

        private static JsonDocument ParseObject(string? inputJson)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(inputJson ?? "{}");
            }
            catch (JsonException ex)
            {
                throw new ChatToolInputException("Tool input must be a JSON object.", ex);
            }
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw new ChatToolInputException("Tool input must be a JSON object.");
            }
            return document;
        }

        /// <summary>A view built and read once: its spec for the client and its summary for the model.</summary>
        private sealed record Shown(string Title, JsonObject Spec, JsonObject Summary, ChatViewPreview? Preview);

        /// <summary>Runs validated plans through the intent seam for one call.</summary>
        private sealed class Run
        {
            private readonly IQueryIntentExecutor _reads;
            private readonly IDbModel _model;
            private readonly string? _endpoint;
            private readonly IDictionary<string, object?> _authContext;
            private readonly CancellationToken _cancellationToken;

            public Run(
                IQueryIntentExecutor reads, IDbModel model, string? endpoint,
                IDictionary<string, object?> authContext, CancellationToken cancellationToken)
            {
                _reads = reads;
                _model = model;
                _endpoint = endpoint;
                _authContext = authContext;
                _cancellationToken = cancellationToken;
            }

            public async Task<Shown> GridAsync(GridPlan plan, int charCap)
            {
                var table = plan.Table;
                // Written before the read: the transformer pass folds its filters into the query's.
                var filter = TableFilterJson.ToJson(plan.Filter);
                var window = RowProbeWindow.For(_model, SummaryRows);
                var query = new GqlObjectQuery
                {
                    DbTable = table,
                    SchemaName = table.TableSchema,
                    TableName = table.DbName,
                    GraphQlName = table.GraphQlName,
                    Path = table.GraphQlName,
                    Filter = plan.Filter,
                    Limit = window.Fetch,
                };
                foreach (var column in plan.Columns)
                    query.ScalarColumns.Add(new GqlObjectColumn(column.DbName, column.GraphQlName));
                if (plan.Sort is not null)
                    query.Sort.Add(plan.Sort);
                // Deterministic first page: the key columns break ties, as the client's grid does.
                query.Sort.AddRange(table.KeyColumns.Select(c => $"{c.GraphQlName}_{ConnectorQuerySchema.SortAscending}"));

                var result = await _reads.ExecuteAsync(new QueryIntent
                {
                    Query = query,
                    UserContext = _authContext,
                    Endpoint = _endpoint,
                }, _cancellationToken);

                var hasMore = window.HasMore(result.Rows.Count);
                var rows = result.Rows.Take(window.Page)
                    .Select(row => plan.Columns.Select(c => Value(row.GetValueOrDefault(c.GraphQlName))).ToList())
                    .ToList();
                var nodes = rows.Select(values =>
                {
                    var node = new JsonObject();
                    for (var i = 0; i < plan.Columns.Count; i++)
                        node[plan.Columns[i].GraphQlName] = values[i]?.DeepClone();
                    return (JsonNode?)node;
                }).ToList();
                var (text, _) = ChatRowPayload.Fit(nodes, charCap, hasMore, window.Fetch,
                    "the user's grid pages through every row");
                var summary = (JsonObject)JsonNode.Parse(text)!;
                summary["table"] = table.GraphQlName;
                summary["returnedCount"] = rows.Count;
                summary["truncated"] = hasMore;
                summary["view"] =
                    $"The user now sees a live grid of {table.GraphQlName} ({GridPageSize} rows a page, sortable and filterable). " +
                    "These are its first rows.";

                var spec = new JsonObject
                {
                    ["table"] = table.GraphQlName,
                    ["columns"] = new JsonArray(plan.Columns.Select(c => (JsonNode)c.GraphQlName).ToArray()),
                };
                AddFilter(spec, filter, table);
                if (plan.Sort is not null)
                    spec["sort"] = new JsonArray(plan.Sort);
                spec["pageSize"] = GridPageSize;

                var preview = new ChatViewPreview(
                    plan.Columns.Select(c => c.GraphQlName).ToList(),
                    rows.Select(r => (IReadOnlyList<object?>)r.Select(PreviewValue).ToList()).ToList(),
                    hasMore);
                return new Shown(plan.Title, spec, summary, preview);
            }

            public async Task<Shown> ChartAsync(ChartPlan plan, int charCap)
            {
                var table = plan.Table;
                var filter = TableFilterJson.ToJson(plan.Filter);
                var result = await _reads.ExecuteAsync(new QueryIntent
                {
                    Query = plan.Aggregate.Query,
                    UserContext = _authContext,
                    Endpoint = _endpoint,
                }, _cancellationToken);

                var summary = AggregateIntentCompiler.Shape(plan.Aggregate, result.Rows, charCap);
                summary["view"] = $"The user now sees this as a live {plan.ChartType} chart titled '{plan.Title}'.";

                var source = new JsonObject { ["kind"] = "table", ["table"] = table.GraphQlName };
                AddFilter(source, filter, table);
                var spec = new JsonObject
                {
                    ["kind"] = "bifrost.chart",
                    ["version"] = 2,
                    ["source"] = source,
                };
                if (plan.Dimension is { } dimension)
                    spec["dimension"] = Field(dimension);
                if (plan.Series is { } series)
                    spec["series"] = Field(series);
                spec["measures"] = new JsonArray(plan.Measures.Select(m =>
                {
                    var measure = new JsonObject { ["op"] = m.Op };
                    if (m.Column is not null)
                        measure["column"] = m.Column.GraphQlName;
                    return (JsonNode)measure;
                }).ToArray());
                if (plan.OrderMeasure is { } order)
                    spec["orderBy"] = new JsonObject { ["measure"] = order, ["direction"] = plan.OrderDirection };
                if (plan.TopN is { } topN)
                    spec["topN"] = topN;
                spec["chartType"] = plan.ChartType;

                // The preview is the summary's own first groups: the client and the model see one answer.
                var groups = summary["groups"]!.AsArray();
                var keys = new[] { plan.Dimension, plan.Series }.Where(f => f is not null).Select(f => f!.Column.GraphQlName).ToList();
                var previewRows = groups.Take(SummaryRows).Select(g => (IReadOnlyList<object?>)
                    keys.Select(k => PreviewValue(g!["group"]![k]))
                        .Concat(plan.Measures.Select(m => PreviewValue(g!["measures"]![m.Key])))
                        .ToList()).ToList();
                var preview = new ChatViewPreview(
                    keys.Concat(plan.Measures.Select(m => m.Heading)).ToList(),
                    previewRows,
                    groups.Count > SummaryRows || summary["truncated"]!.GetValue<bool>());
                return new Shown(plan.Title, spec, summary, preview);
            }

            public async Task<Shown> PivotAsync(PivotPlan plan, int charCap)
            {
                var table = plan.Table;
                var filter = TableFilterJson.ToJson(plan.Filter);
                var request = PivotRequest.Create(
                    plan.RowKeys, plan.PivotColumn, plan.ValueColumn, plan.Aggregate, plan.Filter, limit: SummaryRows);
                var payload = await _reads.ExecutePivotAsync(new PivotIntent
                {
                    Table = table,
                    Request = request,
                    UserContext = _authContext,
                    Endpoint = _endpoint,
                }, _cancellationToken);

                var labels = ((IEnumerable<string>)payload["columns"]!).ToList();
                var rows = ((IEnumerable<object?>)payload["rows"]!).Cast<IReadOnlyDictionary<string, object?>>().ToList();
                var truncated = (bool)payload["truncated"]!;
                var nodes = rows.Select(r => JsonSerializer.SerializeToNode(r, WireJson.Options)).ToList();
                var (text, _) = ChatRowPayload.Fit(nodes, charCap, truncated, SummaryRows + 1,
                    "the user's pivot shows every column");
                var summary = (JsonObject)JsonNode.Parse(text)!;
                summary["table"] = table.GraphQlName;
                summary["pivotColumn"] = plan.PivotColumn.GraphQlName;
                summary["rowKeys"] = new JsonArray(plan.RowKeys.Select(c => (JsonNode)c.GraphQlName).ToArray());
                summary["columns"] = new JsonArray(labels.Select(l => (JsonNode)l).ToArray());
                summary["truncated"] = truncated;
                summary["view"] = $"The user now sees a live pivot titled '{plan.Title}'. These are its first rows.";

                var source = new JsonObject { ["kind"] = "table", ["table"] = table.GraphQlName };
                AddFilter(source, filter, table);
                var spec = new JsonObject
                {
                    ["kind"] = "bifrost.pivot",
                    ["version"] = 1,
                    ["source"] = source,
                    ["rowKeys"] = new JsonArray(plan.RowKeys.Select(c => (JsonNode)c.GraphQlName).ToArray()),
                    ["pivotColumn"] = plan.PivotColumn.GraphQlName,
                    ["valueColumn"] = plan.ValueColumn.GraphQlName,
                    ["aggregate"] = plan.Aggregate,
                };

                var preview = new ChatViewPreview(
                    plan.RowKeys.Select(c => c.GraphQlName).Concat(labels).ToList(),
                    rows.Select(r =>
                    {
                        var cells = (IReadOnlyDictionary<string, object?>)r["cells"]!;
                        return (IReadOnlyList<object?>)plan.RowKeys.Select(c => PreviewValue(Value(r.GetValueOrDefault(c.GraphQlName))))
                            .Concat(labels.Select(l => PreviewValue(Value(cells.GetValueOrDefault(l)))))
                            .ToList();
                    }).ToList(),
                    truncated);
                return new Shown(plan.Title, spec, summary, preview);
            }

            private static JsonObject Field(ChartField field)
            {
                var node = new JsonObject { ["column"] = field.Column.GraphQlName };
                if (field.Grain is not null)
                    node["grain"] = field.Grain;
                return node;
            }

            private static void AddFilter(JsonObject target, JsonObject? filter, IDbTable table)
            {
                if (filter is null)
                    return;
                target["filter"] = filter;
                // The variable type the client declares for it: the table's generated filter input.
                target["filterType"] = table.TableFilterTypeName;
            }

            private static JsonNode? Value(object? value) =>
                value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), WireJson.Options);

            /// <summary>A preview cell: a JSON value the SSE serializer writes as it is.</summary>
            private static object? PreviewValue(JsonNode? node) =>
                node is null ? null : JsonSerializer.SerializeToElement(node);
        }
    }
}
