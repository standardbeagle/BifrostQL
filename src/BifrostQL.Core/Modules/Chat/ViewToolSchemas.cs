using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// The view tools' definitions (<see cref="ViewChatConnector"/>): input schemas over the
    /// vocabulary <see cref="ViewSpecValidator"/> accepts, so the schema never offers what
    /// execution refuses, and descriptions that name only the tables and columns the tools
    /// serve: the explore tables' read columns, never a <c>visibility: hidden</c> or a binary one.
    /// </summary>
    internal static class ViewToolSchemas
    {
        private static readonly string[] FilterOperatorNames =
        {
            FilterOperators.Eq, FilterOperators.Contains, FilterOperators.Gt, FilterOperators.Gte,
            FilterOperators.Lt, FilterOperators.Lte, FilterOperators.Between,
        };

        private const string Live =
            "The user sees it live in the chat, read under their own identity; you get a short summary " +
            "(first rows or groups, truncated: true when there are more) and its viewId. ";

        public static IReadOnlyList<ChatToolDefinition> Build(IDbModel model, IReadOnlyList<IDbTable> tables)
        {
            var catalog = Catalog(model, tables);
            var readable = Names(tables.SelectMany(ConnectorQuerySchema.ReadColumns));
            var predicate = Names(tables.SelectMany(ConnectorQuerySchema.PredicateColumns));
            var tableNames = tables.Select(t => t.GraphQlName).ToList();

            var grid = Object(new JsonObject
            {
                ["table"] = StringEnum(tableNames),
                ["title"] = TitleSchema(),
                ["columns"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["items"] = StringEnum(readable),
                    ["description"] = "Columns to show, in order. Omit for the table's columns.",
                },
                ["filters"] = Filters(predicate),
                ["sort"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JsonObject
                    {
                        ["column"] = StringEnum(predicate),
                        ["direction"] = StringEnum(new[] { ConnectorQuerySchema.SortAscending, ConnectorQuerySchema.SortDescending }),
                    },
                    ["required"] = new JsonArray("column"),
                },
            }, "table");

            var chart = Object(new JsonObject
            {
                ["table"] = StringEnum(tableNames),
                ["title"] = TitleSchema(),
                ["chartType"] = StringEnum(ViewSpecValidator.ChartTypes),
                ["dimension"] = FieldSchema(predicate,
                    "The category axis: a column, or a date column with a grain (one group per period)."),
                ["series"] = FieldSchema(predicate,
                    $"A second grouping, only for {string.Join(", ", ViewSpecValidator.SeriesChartTypes)} " +
                    "(a sankey's flow target, a stack's segments)."),
                ["measures"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["properties"] = new JsonObject
                        {
                            ["fn"] = StringEnum(AggregateIntentCompiler.MeasureFunctions),
                            ["column"] = StringEnum(predicate),
                        },
                        ["required"] = new JsonArray("fn"),
                    },
                    ["description"] = "count takes no column; countDistinct any column; sum, avg, min and max a numeric column.",
                },
                ["orderBy"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JsonObject
                    {
                        ["measure"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "Index into measures." },
                        ["direction"] = StringEnum(AggregateIntentCompiler.Directions),
                    },
                    ["required"] = new JsonArray("measure"),
                },
                ["topN"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["minimum"] = 1,
                    ["maximum"] = AggregateIntentCompiler.MaxGroups,
                    ["description"] = "Keep the first N groups of orderBy (a top-N chart). Needs orderBy.",
                },
                ["filters"] = Filters(predicate),
            }, "table", "chartType", "measures");

            var pivot = Object(new JsonObject
            {
                ["table"] = StringEnum(tableNames),
                ["title"] = TitleSchema(),
                ["rowKeys"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["items"] = StringEnum(predicate) },
                ["pivotColumn"] = StringEnum(predicate),
                ["valueColumn"] = StringEnum(predicate),
                ["aggregate"] = StringEnum(ViewSpecValidator.PivotAggregates),
                ["filters"] = Filters(predicate),
            }, "table", "rowKeys", "pivotColumn", "valueColumn");

            var dashboard = Object(new JsonObject
            {
                ["title"] = TitleSchema(),
                ["tiles"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["maxItems"] = ViewSpecValidator.MaxDashboardTiles,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["properties"] = new JsonObject
                        {
                            ["kind"] = StringEnum(ViewSpecValidator.TileKinds),
                            ["args"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["description"] =
                                    $"For a chart tile, the {ChatViewTools.ShowChart} input; for a table tile, the {ChatViewTools.ShowGrid} input.",
                            },
                            ["w"] = Size(),
                            ["h"] = Size(),
                        },
                        ["required"] = new JsonArray("kind", "args"),
                    },
                },
            }, "title", "tiles");

            var pin = Object(new JsonObject
            {
                ["viewId"] = new JsonObject { ["type"] = "string", ["pattern"] = "^v_[0-9a-f]{32}$" },
                ["dashboard"] = new JsonObject
                {
                    ["type"] = "string",
                    ["minLength"] = 1,
                    ["maxLength"] = ChatViewSpec.MaxTitleLength,
                    ["description"] = "The dashboard's name: an existing one, or a new one.",
                },
                ["title"] = TitleSchema(),
            }, "viewId", "dashboard");

            return new[]
            {
                new ChatToolDefinition(ChatViewTools.ShowGrid,
                    "Call this when the user wants to see or browse rows of a table (\"show me\", \"list\"): it shows a " +
                    "live, paged, sortable grid. " + Live + catalog, grid),
                new ChatToolDefinition(ChatViewTools.ShowChart,
                    "Call this when the user asks for a chart, or when an answer compares groups or a trend over time: it " +
                    $"shows a live chart of an aggregate (at most {AggregateIntentCompiler.MaxGroups} groups). " + Live + catalog, chart),
                new ChatToolDefinition(ChatViewTools.ShowPivot,
                    "Call this when the user wants a cross-tab: one measure by row keys against the values of one column " +
                    "(e.g. revenue by region and quarter). " + Live + catalog, pivot),
                new ChatToolDefinition(ChatViewTools.BuildDashboard,
                    $"Call this when the user asks for a dashboard or several views at once: up to {ViewSpecValidator.MaxDashboardTiles} " +
                    "chart and table tiles, each one show_chart or show_grid input. " + Live + catalog, dashboard),
                new ChatToolDefinition(ChatViewTools.PinToDashboard,
                    "Call this when the user asks to pin, keep or save a view you showed to a dashboard. It only PROPOSES the " +
                    "pin: the user confirms it with a click, and nothing is saved before. Pass the viewId from the view's result.",
                    pin),
            };
        }

        /// <summary>
        /// One entry per table: its read columns, then which of them measures and grains take.
        /// A hidden column is on none of these lists.
        /// </summary>
        private static string Catalog(IDbModel model, IReadOnlyList<IDbTable> tables)
        {
            var entries = tables.Select(table =>
            {
                var predicate = ConnectorQuerySchema.PredicateColumns(table).Select(c => c.DbName).ToHashSet();
                var numeric = AggregateSurface.NumericColumns(table, model.TypeMapper)
                    .Where(c => predicate.Contains(c.DbName)).Select(c => c.GraphQlName).ToList();
                var dates = AggregateSurface.DateGrainColumns(table, model.Dialect)
                    .Where(c => predicate.Contains(c.DbName)).Select(c => c.GraphQlName).ToList();
                var entry = $"{table.GraphQlName} (columns: " +
                            string.Join(", ", ConnectorQuerySchema.ReadColumns(table).Select(c => c.GraphQlName));
                if (numeric.Count > 0)
                    entry += $"; numeric: {string.Join(", ", numeric)}";
                if (dates.Count > 0)
                    entry += $"; dates: {string.Join(", ", dates)}";
                entry += ")";
                if (MetadataDescriptions.Of(table) is { } description)
                    entry += ": " + description;
                return entry;
            });
            return "Tables: " + string.Join("; ", entries) + ".";
        }

        private static IReadOnlyList<string> Names(IEnumerable<ColumnDto> columns) =>
            columns.Select(c => c.GraphQlName).Distinct(StringComparer.Ordinal).ToList();

        private static string Object(JsonObject properties, params string[] required) => new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        }.ToJsonString();

        private static JsonObject StringEnum(IEnumerable<string> values) => new()
        {
            ["type"] = "string",
            ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()),
        };

        private static JsonObject TitleSchema() => new()
        {
            ["type"] = "string",
            ["minLength"] = 1,
            ["maxLength"] = ChatViewSpec.MaxTitleLength,
        };

        private static JsonObject Size() => new()
        {
            ["type"] = "integer",
            ["minimum"] = 1,
            ["maximum"] = ViewSpecValidator.DashboardColumns,
        };

        private static JsonObject FieldSchema(IReadOnlyList<string> columns, string description) => new()
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["column"] = StringEnum(columns),
                ["grain"] = StringEnum(AggregateIntentCompiler.GrainNames),
            },
            ["required"] = new JsonArray("column"),
            ["description"] = description,
        };

        private static JsonObject Filters(IReadOnlyList<string> columns)
        {
            var operators = new JsonObject();
            foreach (var op in FilterOperatorNames)
                operators[op] = op == FilterOperators.Between
                    ? new JsonObject { ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2 }
                    : new JsonObject();
            return new JsonObject
            {
                ["type"] = "object",
                ["propertyNames"] = StringEnum(columns),
                ["additionalProperties"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = operators,
                },
                ["description"] =
                    "Column name to an operator object, e.g. {\"order_date\":{\"_between\":[\"2025-04-01\",\"2025-06-30\"]}}. " +
                    "Text columns take _eq and _contains; numbers and dates also _gt, _gte, _lt, _lte and _between.",
            };
        }
    }
}
