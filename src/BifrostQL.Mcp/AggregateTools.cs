using BifrostQL.Core.Auth;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using ModelContextProtocol.Protocol;
using static BifrostQL.Mcp.ToolJson;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// The <c>bifrost_aggregate</c> MCP tool: GROUP BY aggregation over one
    /// table, compiled onto the existing grouped-aggregate query machinery
    /// (<see cref="GroupedAggregate"/>) and executed through
    /// <see cref="IQueryIntentExecutor"/> — so tenant isolation and soft-delete
    /// filters constrain the rows BEFORE grouping, exactly like the GraphQL
    /// aggregate surface, and no model input ever reaches SQL text.
    /// </summary>
    internal static class AggregateTools
    {
        internal const string ToolName = "bifrost_aggregate";

        private static readonly JsonElement InputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": {
                  "type": "string",
                  "description": "Database table name exactly as listed by bifrost_schema_overview."
                },
                "groupBy": {
                  "type": "array",
                  "items": { "type": "string" },
                  "description": "Columns to group by, in order. Omit for a single whole-table group."
                },
                "groupByGrain": {
                  "type": "array",
                  "minItems": 1,
                  "items": {
                    "type": "object",
                    "properties": {
                      "column": { "type": "string", "description": "A date or date-time column." },
                      "grain": { "type": "string", "enum": ["year", "quarter", "month", "week", "day", "hour"] }
                    },
                    "required": ["column", "grain"],
                    "additionalProperties": false
                  },
                  "description": "Date columns to group by the start of their period, e.g. [{\"column\":\"order_date\",\"grain\":\"quarter\"}]. Each group key reads back as the period start."
                },
                "measures": {
                  "type": "array",
                  "minItems": 1,
                  "items": {
                    "type": "object",
                    "properties": {
                      "fn": { "type": "string", "enum": ["count", "countDistinct", "sum", "avg", "min", "max"] },
                      "column": { "type": "string", "description": "Column to aggregate. Numeric for sum/avg/min/max, any column for countDistinct; omit for count (counts rows)." }
                    },
                    "required": ["fn"],
                    "additionalProperties": false
                  },
                  "description": "Aggregate measures, e.g. [{\"fn\":\"count\"},{\"fn\":\"sum\",\"column\":\"total\"}]."
                },
                "orderBy": {
                  "type": "array",
                  "minItems": 1,
                  "items": {
                    "type": "object",
                    "properties": {
                      "fn": { "type": "string", "enum": ["count", "countDistinct", "sum", "avg", "min", "max"] },
                      "column": { "type": "string" },
                      "direction": { "type": "string", "enum": ["asc", "desc"] }
                    },
                    "required": ["fn"],
                    "additionalProperties": false
                  },
                  "description": "Order groups by measures before the group keys; with limit this is a top-N, e.g. [{\"fn\":\"sum\",\"column\":\"total\",\"direction\":\"desc\"}]."
                },
                "limit": {
                  "type": "integer",
                  "minimum": 1,
                  "maximum": 100,
                  "description": "Most groups to return (default and maximum 100)."
                },
                "filter": {
                  "type": "object",
                  "description": "Same structured filter as bifrost_query: {column: {_op: value}}, applied before grouping. Values always bind as SQL parameters."
                }
              },
              "required": ["table", "measures"],
              "additionalProperties": false
            }
            """);

        private static readonly JsonElement OutputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": { "type": "string" },
                "groups": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "group": { "type": "object", "description": "Group-key values, keyed by groupBy column. Empty object when groupBy was omitted." },
                      "measures": { "type": "object", "description": "Measure values keyed 'count' or '<fn>_<column>' (e.g. 'sum_total', 'countDistinct_customer_id')." }
                    },
                    "required": ["group", "measures"]
                  }
                },
                "returnedCount": { "type": "integer" },
                "truncated": { "type": "boolean", "description": "True when more groups match than were returned; page with a narrower filter or fewer group columns." },
                "message": { "type": "string", "description": "Steering guidance when groups were truncated." }
              },
              "required": ["table", "groups", "returnedCount", "truncated"]
            }
            """);

        public static Tool ToolDefinition() => new()
        {
            Name = ToolName,
            Title = "Aggregate table rows",
            Description =
                "GROUP BY aggregation over one table: count rows, count distinct values and sum/avg/min/max numeric " +
                "columns, optionally grouped by columns or by a date column's year/quarter/month/week/day/hour, ordered " +
                "by a measure for a top-N, and constrained by the same structured filter as bifrost_query. All reads pass " +
                "through the server's security pipeline — tenant scoping and soft-delete hiding constrain the rows " +
                "before grouping.",
            InputSchema = InputSchema,
            OutputSchema = OutputSchema,
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true },
        };

        public static async Task<JsonObject> ExecuteAsync(
            IQueryIntentExecutor executor,
            string? endpoint,
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider,
            CallToolRequestParams parameters,
            CancellationToken cancellationToken)
        {
            var args = parameters.Arguments;
            var tableName = GetStringArgument(args, "table")
                ?? throw new ToolPromptException(
                    "Missing required argument 'table'. Call bifrost_schema_overview to list the available tables.");

            var userContext = await userContextProvider(cancellationToken).ConfigureAwait(false);
            var model = await executor.GetModelAsync(endpoint, userContext);
            // Resolve through the caller's readable projection: a read-denied table is
            // "Unknown table", indistinguishable from a non-existent one, so its columns/keys
            // are never enumerated in the argument prompts below (invariant 4), exactly as
            // bifrost_describe_table answers.
            var visibleTable = ResolveVisibleTable(model, userContext, tableName);
            var table = visibleTable.Table;
            var visibleColumnNames = new HashSet<string>(
                visibleTable.Columns.Select(c => c.ColumnName), StringComparer.OrdinalIgnoreCase);

            // The aggregate vocabulary and its result shape live in Core (one home, shared
            // with chat's aggregate_<table>); this tool owns only the table and column
            // resolution its callers see, and the MCP filter shape.
            var surface = new AggregateIntentSurface
            {
                Model = model,
                Table = table,
                TableName = table.DbName,
                ResolveColumn = (name, _) => QueryToolCompiler.ResolveColumn(table, name, visibleColumnNames),
                IsReadable = column => visibleColumnNames.Contains(column.ColumnName),
                ColumnName = column => column.ColumnName,
                Refuse = message => new ToolPromptException(message),
            };
            var arguments = args is null
                ? new Dictionary<string, JsonElement>()
                : new Dictionary<string, JsonElement>(args);
            TableFilter? filter = null;
            if (GetArgument(args, "filter") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } filterElement)
                filter = QueryToolCompiler.CompileFilter(table, filterElement, visibleColumnNames);
            var plan = AggregateIntentCompiler.Compile(surface, arguments, filter);

            var result = await executor.ExecuteAsync(new QueryIntent
            {
                Query = plan.Query,
                UserContext = UserContexts.Copy(userContext),
                Endpoint = endpoint,
            }, cancellationToken);

            return AggregateIntentCompiler.Shape(plan, result.Rows);
        }
    }
}
