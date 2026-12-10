using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// Validates a view tool's model input (<see cref="ViewChatConnector"/>) against the model the
    /// chat runs on and the caller reading it, and resolves every name to the model's own
    /// table and columns. The model is an untrusted caller: a table is one of the explore-bound
    /// tables the tool set advertised; a column is one the caller may read (no
    /// <c>visibility: hidden</c> column, no policy-denied one, no encrypted predicate); a chart
    /// type, measure, grain, aggregate and direction is one of a closed set. Every refusal is a
    /// <see cref="ChatToolInputException"/> naming only the choices the tool already offered,
    /// so the text the model reads discloses nothing the tool set did not.
    /// </summary>
    internal static class ViewSpecValidator
    {
        /// <summary>The most tiles a dashboard holds.</summary>
        public const int MaxDashboardTiles = 8;

        /// <summary>The dashboard grid's width, in columns.</summary>
        public const int DashboardColumns = 12;

        /// <summary>The rows a grid view shows per page.</summary>
        public const int GridPageSize = 25;

        /// <summary>The chart types a <c>bifrost.chart</c> v2 definition names (the client's <c>CHART_TYPES</c>).</summary>
        public static readonly IReadOnlyList<string> ChartTypes = new[]
        {
            "bar", "bar-stacked", "bar-100", "line", "area", "area-stacked", "combo", "pie",
            "sankey", "treemap", "scatter", "funnel", "waterfall", "kpi", "gauge",
        };

        /// <summary>Chart types drawn from a second grouping (<c>series</c>): the client's <c>chartUsesSeries</c>.</summary>
        public static readonly IReadOnlySet<string> SeriesChartTypes =
            new HashSet<string>(StringComparer.Ordinal) { "sankey", "bar-stacked", "bar-100", "area-stacked" };

        /// <summary>Chart types that show one number and need no dimension.</summary>
        public static readonly IReadOnlySet<string> SingleValueChartTypes =
            new HashSet<string>(StringComparer.Ordinal) { "kpi", "gauge" };

        /// <summary>The pivot aggregate functions (the GraphQL <c>PivotAggregate</c> enum).</summary>
        public static readonly IReadOnlyList<string> PivotAggregates = new[] { "count", "sum", "avg", "min", "max" };

        /// <summary>The tile kinds <c>build_dashboard</c> takes.</summary>
        public static readonly IReadOnlyList<string> TileKinds = new[] { "chart", "table" };

        public static readonly string[] GridArguments = { "table", "title", "columns", "filters", "sort" };
        public static readonly string[] ChartArguments =
            { "table", "title", "chartType", "dimension", "series", "measures", "orderBy", "topN", "filters" };
        public static readonly string[] PivotArguments =
            { "table", "title", "rowKeys", "pivotColumn", "valueColumn", "aggregate", "filters" };
        public static readonly string[] DashboardArguments = { "title", "tiles" };
        public static readonly string[] TileArguments = { "kind", "args", "w", "h" };
        public static readonly string[] PinArguments = { "viewId", "dashboard", "title" };

        // ---- plans ---------------------------------------------------------------------

        /// <summary>What a view tool runs and shows: the table, its resolved names and the client filter.</summary>
        internal abstract record ViewPlan(IDbTable Table, string Title, TableFilter? Filter);

        internal sealed record GridPlan(
            IDbTable Table, string Title, TableFilter? Filter,
            IReadOnlyList<ColumnDto> Columns, string? Sort) : ViewPlan(Table, Title, Filter);

        internal sealed record ChartField(ColumnDto Column, string? Grain);

        internal sealed record ChartMeasure(string Op, ColumnDto? Column)
        {
            /// <summary>The payload key the aggregate compiler gives this measure.</summary>
            public string Key => Column is null ? "count" : $"{Op}_{Column.GraphQlName}";

            /// <summary>The preview heading: <c>op:column</c>, or <c>count</c>.</summary>
            public string Heading => Column is null ? "count" : $"{Op}:{Column.GraphQlName}";
        }

        internal sealed record ChartPlan(
            IDbTable Table, string Title, TableFilter? Filter,
            string ChartType, ChartField? Dimension, ChartField? Series,
            IReadOnlyList<ChartMeasure> Measures, int? OrderMeasure, string? OrderDirection, int? TopN,
            AggregateIntentPlan Aggregate) : ViewPlan(Table, Title, Filter);

        internal sealed record PivotPlan(
            IDbTable Table, string Title, TableFilter? Filter,
            IReadOnlyList<ColumnDto> RowKeys, ColumnDto PivotColumn, ColumnDto ValueColumn, string Aggregate)
            : ViewPlan(Table, Title, Filter);

        internal sealed record TilePlan(string Kind, ViewPlan View, int Width, int Height);

        internal sealed record DashboardPlan(string Title, IReadOnlyList<TilePlan> Tiles);

        /// <summary>The caller-scoped context every name resolves against.</summary>
        internal sealed class Scope
        {
            public Scope(IDbModel model, IDictionary<string, object?> authContext)
            {
                Model = model;
                AuthContext = authContext;
                Tables = ExploreTables(model);
            }

            public IDbModel Model { get; }
            public IDictionary<string, object?> AuthContext { get; }
            public IReadOnlyList<IDbTable> Tables { get; }
        }

        /// <summary>The tables the view tools serve: the model's <c>chat-connector: explore</c> tables, in binding order.</summary>
        public static IReadOnlyList<IDbTable> ExploreTables(IDbModel model) =>
            ChatConnectorConfig.FromModel(model).Where(b => b.Config.Explore).Select(b => b.Table).ToList();

        // ---- show_grid -----------------------------------------------------------------

        public static GridPlan Grid(Scope scope, JsonElement input)
        {
            var args = Arguments(input, GridArguments, "show_grid");
            var table = Table(scope, args);
            var surface = AggregateChatConnector.Surface(scope.Model, table, scope.AuthContext);
            var readable = ReadableColumns(table, scope.AuthContext);

            IReadOnlyList<ColumnDto> columns;
            if (args.TryGetValue("columns", out var columnsElement))
            {
                var names = StringList(columnsElement, "columns");
                if (names.Count == 0)
                    throw Refuse("'columns' must be a non-empty array of column names, or be omitted.");
                columns = names.Select(n => ProjectedColumn(table, readable, n, "columns"))
                    .DistinctBy(c => c.DbName).ToList();
            }
            else
            {
                var defaults = ExploreChatConnector.DefaultProjection(table).Select(c => c.DbName).ToHashSet();
                columns = readable.Where(c => defaults.Contains(c.DbName)).ToList();
                if (columns.Count == 0)
                    throw Refuse($"{table.GraphQlName} has no columns this view can show.");
            }

            var sort = args.TryGetValue("sort", out var sortElement)
                ? ConnectorQuerySchema.ParseSort(table, sortElement, AggregateChatConnector.ReadableGuard(surface))
                : null;
            var filter = Filters(table, surface, args);
            var title = Title(args) ?? table.GraphQlName;
            return new GridPlan(table, title, filter, columns, sort);
        }

        // ---- show_chart ----------------------------------------------------------------

        public static ChartPlan Chart(Scope scope, JsonElement input)
        {
            var args = Arguments(input, ChartArguments, "show_chart");
            var table = Table(scope, args);
            var surface = AggregateChatConnector.Surface(scope.Model, table, scope.AuthContext);

            var chartType = args.TryGetValue("chartType", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()!
                : throw Refuse($"'chartType' is required. Chart types: {string.Join(", ", ChartTypes)}.");
            if (!ChartTypes.Contains(chartType, StringComparer.Ordinal))
                throw Refuse($"Unknown chart type '{chartType}'. Chart types: {string.Join(", ", ChartTypes)}.");

            var dimension = args.TryGetValue("dimension", out var d) ? Field(surface, d, "dimension") : null;
            var series = args.TryGetValue("series", out var s) ? Field(surface, s, "series") : null;
            if (dimension is null && !SingleValueChartTypes.Contains(chartType))
                throw Refuse($"A {chartType} chart needs a 'dimension': the column its categories come from.");
            if (series is not null && !SeriesChartTypes.Contains(chartType))
                throw Refuse(
                    $"A {chartType} chart has no series. 'series' applies to {string.Join(", ", SeriesChartTypes)}.");
            if (series is null && chartType == "sankey")
                throw Refuse("A sankey chart needs a 'series': the column its flows go to.");
            if (series is not null && dimension is not null && series.Column.DbName == dimension.Column.DbName)
                throw Refuse("'series' must be a different column from 'dimension'.");

            if (!args.TryGetValue("measures", out var measuresElement)
                || measuresElement.ValueKind != JsonValueKind.Array || measuresElement.GetArrayLength() == 0)
                throw Refuse(
                    "'measures' is required: at least one {\"fn\":...,\"column\":...}, e.g. [{\"fn\":\"sum\",\"column\":\"total\"}].");
            var measureEntries = measuresElement.EnumerateArray().ToList();

            int? orderMeasure = null;
            string? orderDirection = null;
            if (args.TryGetValue("orderBy", out var orderElement))
            {
                if (orderElement.ValueKind != JsonValueKind.Object)
                    throw Refuse("'orderBy' must be an object {\"measure\": <index into measures>, \"direction\": \"asc\"|\"desc\"}.");
                RejectUnknown(orderElement, "orderBy", "measure", "direction");
                if (!orderElement.TryGetProperty("measure", out var index) || index.ValueKind != JsonValueKind.Number
                    || !index.TryGetInt32(out var position) || position < 0 || position >= measureEntries.Count)
                    throw Refuse($"'orderBy.measure' must be an index into measures, from 0 to {measureEntries.Count - 1}.");
                orderDirection = orderElement.TryGetProperty("direction", out var direction)
                    ? direction.ValueKind == JsonValueKind.String && direction.GetString() is "asc" or "desc"
                        ? direction.GetString()
                        : throw Refuse("'orderBy.direction' must be 'asc' or 'desc'.")
                    : "desc";
                orderMeasure = position;
            }

            int? topN = null;
            if (args.TryGetValue("topN", out var topElement))
            {
                if (topElement.ValueKind != JsonValueKind.Number || !topElement.TryGetInt32(out var n)
                    || n < 1 || n > AggregateIntentCompiler.MaxGroups)
                    throw Refuse($"'topN' must be an integer from 1 to {AggregateIntentCompiler.MaxGroups}.");
                if (orderMeasure is null)
                    throw Refuse("'topN' needs 'orderBy': the measure that ranks the top groups.");
                topN = n;
            }

            var filter = Filters(table, surface, args);

            // The aggregate the chart draws, compiled by the one aggregate compiler (column
            // readability, numeric measures, grains, the group cap): a refusal here is the same
            // text aggregate_<table> gives.
            var fields = new[] { dimension, series }.Where(f => f is not null).Select(f => f!).ToList();
            var aggregateArguments = new JsonObject();
            var plain = fields.Where(f => f.Grain is null).ToList();
            var grained = fields.Where(f => f.Grain is not null).ToList();
            if (plain.Count > 0)
                aggregateArguments["groupBy"] = new JsonArray(plain.Select(f => (JsonNode)f.Column.GraphQlName).ToArray());
            if (grained.Count > 0)
                aggregateArguments["groupByGrain"] = new JsonArray(grained.Select(f => (JsonNode)new JsonObject
                {
                    ["column"] = f.Column.GraphQlName,
                    ["grain"] = f.Grain,
                }).ToArray());
            aggregateArguments["measures"] = JsonNode.Parse(measuresElement.GetRawText());
            if (orderMeasure is { } ordered)
            {
                var entry = (JsonObject)JsonNode.Parse(measureEntries[ordered].GetRawText())!;
                entry["direction"] = orderDirection;
                aggregateArguments["orderBy"] = new JsonArray(entry);
            }
            if (topN is { } limit)
                aggregateArguments["limit"] = limit;

            AggregateIntentPlan aggregate;
            using (var compiled = JsonDocument.Parse(aggregateArguments.ToJsonString()))
            {
                var arguments = compiled.RootElement.EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
                aggregate = AggregateIntentCompiler.Compile(surface, arguments, filter);
            }

            // The compiler accepted every measure, so each names a known function and a readable
            // column; read them back in the order given, with the function's canonical name.
            var measures = measureEntries.Select(m => Measure(surface, m)).ToList();
            var title = Title(args) ?? ChartTitle(table, dimension, series, measures);
            return new ChartPlan(table, title, filter, chartType, dimension, series, measures,
                orderMeasure, orderDirection, topN, aggregate);
        }

        private static ChartField Field(AggregateIntentSurface surface, JsonElement element, string argument)
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw Refuse($"'{argument}' must be an object {{\"column\":...,\"grain\"?:...}}.");
            RejectUnknown(element, argument, "column", "grain");
            var name = element.TryGetProperty("column", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()!
                : throw Refuse($"'{argument}.column' is required.");
            var column = surface.ResolveColumn(name, argument);
            string? grain = null;
            if (element.TryGetProperty("grain", out var g) && g.ValueKind != JsonValueKind.Null)
            {
                grain = g.ValueKind == JsonValueKind.String ? g.GetString() : null;
                if (grain is null || !AggregateIntentCompiler.GrainNames.Contains(grain, StringComparer.Ordinal))
                    throw Refuse(
                        $"Unknown grain '{(g.ValueKind == JsonValueKind.String ? g.GetString() : g.GetRawText())}'. " +
                        $"Valid grains: {string.Join(", ", AggregateIntentCompiler.GrainNames)}.");
            }
            return new ChartField(column, grain);
        }

        private static ChartMeasure Measure(AggregateIntentSurface surface, JsonElement measure)
        {
            var fn = measure.GetProperty("fn").GetString()!;
            var op = AggregateIntentCompiler.MeasureFunctions.First(f => string.Equals(f, fn, StringComparison.OrdinalIgnoreCase));
            var column = measure.TryGetProperty("column", out var c) && c.ValueKind == JsonValueKind.String
                ? surface.ResolveColumn(c.GetString()!, "measures")
                : null;
            return new ChartMeasure(op, column);
        }

        private static string ChartTitle(
            IDbTable table, ChartField? dimension, ChartField? series, IReadOnlyList<ChartMeasure> measures)
        {
            var what = string.Join(", ", measures.Select(m => m.Column is null ? "Count" : $"{Capital(m.Op)} of {m.Column.GraphQlName}"));
            var by = new[] { dimension, series }.Where(f => f is not null)
                .Select(f => f!.Grain is null ? f.Column.GraphQlName : $"{f.Column.GraphQlName} ({f.Grain})")
                .ToList();
            var title = by.Count == 0 ? $"{what}, {table.GraphQlName}" : $"{what} by {string.Join(" and ", by)}";
            return title.Length <= ChatViewSpec.MaxTitleLength ? title : title[..ChatViewSpec.MaxTitleLength];
        }

        private static string Capital(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

        // ---- show_pivot ----------------------------------------------------------------

        public static PivotPlan Pivot(Scope scope, JsonElement input)
        {
            var args = Arguments(input, PivotArguments, "show_pivot");
            var table = Table(scope, args);
            var surface = AggregateChatConnector.Surface(scope.Model, table, scope.AuthContext);

            var rowKeyNames = args.TryGetValue("rowKeys", out var rowKeysElement)
                ? StringList(rowKeysElement, "rowKeys")
                : throw Refuse("'rowKeys' is required: the columns each pivot row is grouped by.");
            if (rowKeyNames.Count == 0)
                throw Refuse("'rowKeys' must name at least one column.");
            var rowKeys = rowKeyNames.Select(n => surface.ResolveColumn(n, "rowKeys")).DistinctBy(c => c.DbName).ToList();
            var pivotColumn = surface.ResolveColumn(RequiredString(args, "pivotColumn"), "pivotColumn");
            var valueColumn = surface.ResolveColumn(RequiredString(args, "valueColumn"), "valueColumn");
            if (rowKeys.Any(c => c.DbName == pivotColumn.DbName))
                throw Refuse($"'{pivotColumn.GraphQlName}' cannot be both a row key and the pivot column.");

            var aggregate = args.TryGetValue("aggregate", out var a) && a.ValueKind == JsonValueKind.String
                ? a.GetString()!
                : "sum";
            if (!PivotAggregates.Contains(aggregate, StringComparer.Ordinal))
                throw Refuse($"Unknown aggregate '{aggregate}'. Aggregates: {string.Join(", ", PivotAggregates)}.");
            if (aggregate != "count" && !AggregateSurface.IsNumeric(scope.Model.TypeMapper.GetGraphQlType(valueColumn.EffectiveDataType)))
            {
                var numeric = AggregateSurface.NumericColumns(table, scope.Model.TypeMapper)
                    .Where(surface.IsReadable).Select(c => c.GraphQlName).ToArray();
                throw Refuse(
                    $"Column '{valueColumn.GraphQlName}' ({valueColumn.DataType}) is not numeric, so '{aggregate}' cannot aggregate it. " +
                    (numeric.Length > 0
                        ? $"Numeric columns on '{table.GraphQlName}': {string.Join(", ", numeric)}."
                        : $"Table '{table.GraphQlName}' has no numeric columns; only count is available."));
            }

            var filter = Filters(table, surface, args);
            var title = Title(args)
                ?? $"{Capital(aggregate)} of {valueColumn.GraphQlName} by {string.Join(", ", rowKeys.Select(c => c.GraphQlName))} and {pivotColumn.GraphQlName}";
            if (title.Length > ChatViewSpec.MaxTitleLength)
                title = title[..ChatViewSpec.MaxTitleLength];
            return new PivotPlan(table, title, filter, rowKeys, pivotColumn, valueColumn, aggregate);
        }

        // ---- build_dashboard -----------------------------------------------------------

        public static DashboardPlan Dashboard(Scope scope, JsonElement input)
        {
            var args = Arguments(input, DashboardArguments, "build_dashboard");
            var title = Title(args) ?? throw Refuse("'title' is required: the dashboard's name.");
            if (!args.TryGetValue("tiles", out var tilesElement) || tilesElement.ValueKind != JsonValueKind.Array
                || tilesElement.GetArrayLength() == 0)
                throw Refuse($"'tiles' is required: 1 to {MaxDashboardTiles} tiles.");
            if (tilesElement.GetArrayLength() > MaxDashboardTiles)
                throw Refuse(
                    $"A dashboard holds at most {MaxDashboardTiles} tiles; this one has {tilesElement.GetArrayLength()}. " +
                    "Drop or combine tiles.");

            var tiles = new List<TilePlan>();
            var number = 0;
            foreach (var tile in tilesElement.EnumerateArray())
            {
                number++;
                try
                {
                    tiles.Add(Tile(scope, tile));
                }
                catch (ChatToolInputException ex)
                {
                    throw Refuse($"Tile {number}: {ex.Message}");
                }
            }
            return new DashboardPlan(title, tiles);
        }

        private static TilePlan Tile(Scope scope, JsonElement tile)
        {
            if (tile.ValueKind != JsonValueKind.Object)
                throw Refuse("A tile is an object {\"kind\":...,\"args\":{...}}.");
            var args = Arguments(tile, TileArguments, "tile");
            var kind = args.TryGetValue("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()! : null;
            if (kind is null || !TileKinds.Contains(kind, StringComparer.Ordinal))
                throw Refuse($"Unknown tile kind '{kind}'. Tile kinds: {string.Join(", ", TileKinds)}.");
            if (!args.TryGetValue("args", out var viewArgs))
                throw Refuse(
                    $"'args' is required: the {(kind == "chart" ? ChatViewTools.ShowChart : ChatViewTools.ShowGrid)} input for this tile.");
            ViewPlan view = kind == "chart" ? Chart(scope, viewArgs) : Grid(scope, viewArgs);
            return new TilePlan(kind, view, Size(args, "w", 6), Size(args, "h", 4));
        }

        private static int Size(IReadOnlyDictionary<string, JsonElement> args, string name, int fallback)
        {
            if (!args.TryGetValue(name, out var value))
                return fallback;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var size) && size is >= 1 and <= DashboardColumns)
                return size;
            throw Refuse($"'{name}' must be an integer from 1 to {DashboardColumns}.");
        }

        // ---- pin_to_dashboard ----------------------------------------------------------

        public static ChatViewPinProposal Pin(JsonElement input)
        {
            var args = Arguments(input, PinArguments, "pin_to_dashboard");
            var viewId = RequiredString(args, "viewId");
            if (!ChatViewSpec.IsViewId(viewId))
                throw Refuse("'viewId' must be the viewId of a view shown earlier in this conversation ('v_' and 32 hex digits).");
            var dashboard = RequiredString(args, "dashboard").Trim();
            if (dashboard.Length is 0 or > ChatViewSpec.MaxTitleLength)
                throw Refuse($"'dashboard' must be 1 to {ChatViewSpec.MaxTitleLength} characters.");
            var title = Title(args);
            return new ChatViewPinProposal(viewId, dashboard, title);
        }

        // ---- shared --------------------------------------------------------------------

        public static ChatToolInputException Refuse(string message) => new(message);

        private static Dictionary<string, JsonElement> Arguments(JsonElement input, string[] valid, string what)
        {
            if (input.ValueKind != JsonValueKind.Object)
                throw Refuse(what == "tile" ? "A tile is an object." : "Tool input must be a JSON object.");
            var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in input.EnumerateObject())
            {
                if (!valid.Contains(property.Name, StringComparer.Ordinal))
                    throw Refuse($"Unknown argument '{property.Name}'. Valid arguments: {string.Join(", ", valid)}.");
                if (property.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    args[property.Name] = property.Value;
            }
            return args;
        }

        private static void RejectUnknown(JsonElement element, string argument, params string[] allowed)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                    throw Refuse($"Unknown property '{property.Name}' in '{argument}'. Valid properties: {string.Join(", ", allowed)}.");
            }
        }

        private static IDbTable Table(Scope scope, IReadOnlyDictionary<string, JsonElement> args)
        {
            var name = args.TryGetValue("table", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var table = name is null ? null : scope.Tables.FirstOrDefault(x => string.Equals(x.GraphQlName, name, StringComparison.Ordinal));
            // A table the caller's policy denies resolves like one the tool never offered.
            if (table is null || SchemaReadVisibility.ProjectTable(table, scope.AuthContext) is null)
                throw Refuse(
                    (name is null ? "'table' is required." : $"Unknown table '{name}'.") +
                    $" Tables: {string.Join(", ", scope.Tables.Select(x => x.GraphQlName))}.");
            return table;
        }

        /// <summary>The visible columns the caller's policy projection keeps: what a grid may show.</summary>
        public static IReadOnlyList<ColumnDto> ReadableColumns(IDbTable table, IDictionary<string, object?> authContext)
        {
            var projected = SchemaReadVisibility.ProjectTable(table, authContext);
            return ConnectorQuerySchema.VisibleColumns(table)
                .Where(c => projected?.HasColumn(c.ColumnName) == true)
                .ToList();
        }

        private static ColumnDto ProjectedColumn(
            IDbTable table, IReadOnlyList<ColumnDto> readable, string name, string argument) =>
            readable.FirstOrDefault(c => string.Equals(c.GraphQlName, name, StringComparison.Ordinal))
            ?? throw Refuse(
                $"Unknown column '{name}' in '{argument}' on {table.GraphQlName}. " +
                $"Valid columns: {string.Join(", ", readable.Select(c => c.GraphQlName))}.");

        private static TableFilter? Filters(
            IDbTable table, AggregateIntentSurface surface, IReadOnlyDictionary<string, JsonElement> args) =>
            args.TryGetValue("filters", out var filters)
                ? ConnectorQuerySchema.ParseFilters(table, filters, AggregateChatConnector.ReadableGuard(surface))
                : null;

        private static IReadOnlyList<string> StringList(JsonElement element, string argument)
        {
            if (element.ValueKind != JsonValueKind.Array)
                throw Refuse($"'{argument}' must be an array of column names.");
            return element.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.String
                    ? e.GetString()!
                    : throw Refuse($"'{argument}' must contain only column names."))
                .ToList();
        }

        private static string RequiredString(IReadOnlyDictionary<string, JsonElement> args, string name) =>
            args.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : throw Refuse($"'{name}' is required and must be a string.");

        private static string? Title(IReadOnlyDictionary<string, JsonElement> args)
        {
            if (!args.TryGetValue("title", out var value))
                return null;
            var title = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : null;
            if (string.IsNullOrEmpty(title) || title.Length > ChatViewSpec.MaxTitleLength)
                throw Refuse($"'title' must be 1 to {ChatViewSpec.MaxTitleLength} characters.");
            return title;
        }
    }
}
