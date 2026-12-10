using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// The chat aggregate connector: every <c>chat-connector: explore</c> table also becomes one
    /// <c>aggregate_&lt;table&gt;</c> tool, so the model answers "how much", "how many" and
    /// "top N" questions from a GROUP BY the database runs, not by adding up the 50 rows an
    /// explore call returns. Grouping by columns and by a date column's grain, the measures
    /// <c>count</c>, <c>countDistinct</c>, <c>sum</c>, <c>avg</c>, <c>min</c> and <c>max</c>,
    /// <c>orderBy</c> a measure, <c>limit</c> (at most 100 groups) and the explore filters.
    /// <para>The request compiles in <see cref="AggregateIntentCompiler"/>, the one home MCP's
    /// <c>bifrost_aggregate</c> shares, and runs through <see cref="IQueryIntentExecutor"/>
    /// under the caller's auth context: tenant isolation, soft-delete and policy row scope
    /// constrain the rows before grouping. Columns are the explore tool's predicate columns
    /// (<c>visibility: hidden</c> and encrypted columns are on no part of the surface), narrowed
    /// at execution to what the caller may read. A refusal is a
    /// <see cref="ChatToolInputException"/> that names only the columns the tool offers; any
    /// other failure reaches the model as its type name only. A full group window is reported as
    /// <c>truncated: true</c>, never as the complete answer.</para>
    /// </summary>
    public sealed class AggregateChatConnector : IChatConnector
    {
        /// <summary>The tool-name prefix.</summary>
        public const string ToolNamePrefix = "aggregate_";

        private static readonly string[] ValidArguments =
            { "groupBy", "groupByGrain", "measures", "orderBy", "filters", "limit" };

        private readonly IQueryIntentExecutor _reads;
        private readonly ChatConnectorOptions _options;

        public AggregateChatConnector(IQueryIntentExecutor reads, ChatConnectorOptions? options = null)
        {
            _reads = reads ?? throw new ArgumentNullException(nameof(reads));
            _options = options ?? new ChatConnectorOptions();
        }

        /// <inheritdoc />
        public int Priority => 105;

        /// <summary>The aggregate tool name for a table: <c>aggregate_&lt;GraphQL name&gt;</c>.</summary>
        public static string ToolName(IDbTable table) => ToolNamePrefix + table.GraphQlName;

        /// <inheritdoc />
        public IReadOnlyList<ChatToolDefinition> GetToolDefinitions(IDbModel model, ChatConnectorBinding binding)
        {
            if (model is null)
                throw new ArgumentNullException(nameof(model));
            if (binding is null)
                throw new ArgumentNullException(nameof(binding));
            if (!binding.Config.Explore)
                return Array.Empty<ChatToolDefinition>();

            var table = binding.Table;
            return new[]
            {
                new ChatToolDefinition(
                    ToolName(table),
                    BuildDescription(table, binding.Config),
                    BuildInputSchema(model, table)),
            };
        }

        /// <inheritdoc />
        public async Task<ChatToolResult> ExecuteAsync(
            string toolName,
            string inputJson,
            string? endpoint,
            IDictionary<string, object?> authContext,
            CancellationToken cancellationToken)
        {
            if (authContext is null)
                throw new ArgumentNullException(nameof(authContext));

            var model = await _reads.GetModelAsync(endpoint, authContext);
            var table = ResolveTable(model, toolName);
            var surface = Surface(model, table, authContext);

            using var document = ParseObject(inputJson);
            var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!ValidArguments.Contains(property.Name, StringComparer.Ordinal))
                    throw new ChatToolInputException(
                        $"Unknown argument '{property.Name}'. Valid arguments: {string.Join(", ", ValidArguments)}.");
                arguments[property.Name] = property.Value;
            }

            var filter = arguments.TryGetValue("filters", out var filters)
                ? ConnectorQuerySchema.ParseFilters(table, filters, ReadableGuard(surface))
                : null;
            var plan = AggregateIntentCompiler.Compile(surface, arguments, filter);

            var result = await _reads.ExecuteAsync(new QueryIntent
            {
                Query = plan.Query,
                UserContext = authContext,
                Endpoint = endpoint,
            }, cancellationToken);

            var payload = AggregateIntentCompiler.Shape(plan, result.Rows, _options.ExplorePayloadCharCap);
            return new ChatToolResult { TextPayload = payload.ToJsonString() };
        }

        // ---- tool definition ------------------------------------------------------

        private static string BuildDescription(IDbTable table, ChatConnectorConfig config)
        {
            var description =
                $"Call this to count, total, average or rank {table.GraphQlName} " +
                $"(table {table.TableSchema}.{table.DbName}): \"how many\", \"how much\", \"top N\", \"by month\". " +
                "Runs a read-only GROUP BY in the database and returns the groups as JSON; groups by columns " +
                "or by a date column's year/quarter/month/week/day/hour, measures count, countDistinct, sum, avg, " +
                $"min and max, orders by a measure, and returns at most {AggregateIntentCompiler.MaxGroups} groups " +
                "(truncated: true when more exist). Use it instead of adding up explore rows.";
            return ConnectorQuerySchema.ToolDescription(
                description, table, config, ConnectorQuerySchema.PredicateColumns(table));
        }

        private static string BuildInputSchema(IDbModel model, IDbTable table)
        {
            var columns = ConnectorQuerySchema.PredicateColumns(table).ToList();
            var numeric = AggregateSurface.NumericColumns(table, model.TypeMapper)
                .Where(c => !ConnectorQuerySchema.IsEncrypted(c))
                .ToList();
            var dateColumns = AggregateSurface.DateGrainColumns(table, model.Dialect)
                .Where(c => !ConnectorQuerySchema.IsEncrypted(c))
                .ToList();

            var properties = new JsonObject
            {
                ["groupBy"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["items"] = ColumnEnum(columns),
                    ["description"] = "Columns to group by, in order. Omit for one whole-table group.",
                },
            };
            if (dateColumns.Count > 0)
            {
                properties["groupByGrain"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["properties"] = new JsonObject
                        {
                            ["column"] = ColumnEnum(dateColumns),
                            ["grain"] = StringEnum(AggregateIntentCompiler.GrainNames),
                        },
                        ["required"] = new JsonArray("column", "grain"),
                    },
                    ["description"] =
                        "Date columns grouped by the start of their period; each group key reads back as that start " +
                        "(quarter of 2025-05-14 is 2025-04-01).",
                };
            }
            properties["measures"] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["items"] = MeasureSchema(columns, withDirection: false),
                ["description"] =
                    "count counts rows (no column); countDistinct takes any column; sum, avg, min and max take a numeric column" +
                    (numeric.Count > 0 ? $" ({string.Join(", ", numeric.Select(c => c.GraphQlName))})." : " (this table has none)."),
            };
            properties["orderBy"] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["items"] = MeasureSchema(columns, withDirection: true),
                ["description"] = "Order the groups by measures (with limit: a top-N), e.g. [{\"fn\":\"sum\",\"column\":\"total\",\"direction\":\"desc\"}].",
            };
            properties["filters"] = ConnectorQuerySchema.FiltersSchema(columns);
            properties["limit"] = new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 1,
                ["maximum"] = AggregateIntentCompiler.MaxGroups,
            };

            return new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = properties,
                ["required"] = new JsonArray("measures"),
            }.ToJsonString();
        }

        private static JsonObject MeasureSchema(IReadOnlyList<ColumnDto> columns, bool withDirection)
        {
            var properties = new JsonObject
            {
                ["fn"] = StringEnum(AggregateIntentCompiler.MeasureFunctions),
                ["column"] = ColumnEnum(columns),
            };
            if (withDirection)
                properties["direction"] = StringEnum(AggregateIntentCompiler.Directions);
            return new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = properties,
                ["required"] = new JsonArray("fn"),
            };
        }

        private static JsonObject ColumnEnum(IEnumerable<ColumnDto> columns) => new()
        {
            ["type"] = "string",
            ["enum"] = ConnectorQuerySchema.ColumnNameArray(columns),
        };

        private static JsonObject StringEnum(IEnumerable<string> values) => new()
        {
            ["type"] = "string",
            ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()),
        };

        // ---- execution (the model is an untrusted caller) --------------------------------

        private static IDbTable ResolveTable(IDbModel model, string toolName)
        {
            foreach (var binding in ChatConnectorConfig.FromModel(model))
            {
                if (binding.Config.Explore && ToolName(binding.Table) == toolName)
                    return binding.Table;
            }
            throw new ChatToolInputException(
                $"Unknown aggregate tool '{toolName}'; no explore-connector table generates it.");
        }

        /// <summary>
        /// The tool's columns narrowed to what this caller may read: the predicate columns the
        /// schema advertised (no hidden, no encrypted column) that the caller's policy projection
        /// keeps. Anything else resolves like a column that does not exist, and the refusal lists
        /// only these, so it discloses nothing the tool did not already advertise to this caller.
        /// </summary>
        internal static AggregateIntentSurface Surface(
            IDbModel model, IDbTable table, IDictionary<string, object?> authContext)
        {
            var projected = SchemaReadVisibility.ProjectTable(table, authContext);
            var readable = ConnectorQuerySchema.PredicateColumns(table)
                .Where(c => projected?.HasColumn(c.ColumnName) == true)
                .ToList();
            var readableNames = new HashSet<string>(readable.Select(c => c.GraphQlName), StringComparer.Ordinal);

            return new AggregateIntentSurface
            {
                Model = model,
                Table = table,
                TableName = table.GraphQlName,
                ResolveColumn = (name, argument) =>
                    table.GraphQlLookup.TryGetValue(name, out var column) && readableNames.Contains(column.GraphQlName)
                        ? column
                        : throw new ChatToolInputException(
                            $"Unknown column '{name}' in '{argument}' on {table.GraphQlName}. " +
                            $"Valid columns: {string.Join(", ", readable.Select(c => c.GraphQlName))}."),
                IsReadable = column => readableNames.Contains(column.GraphQlName),
                ColumnName = column => column.GraphQlName,
                Refuse = message => new ChatToolInputException(message),
            };
        }

        /// <summary>A filter names columns like any other argument, so it resolves through the same readable set.</summary>
        internal static ConnectorQuerySchema.PredicateGuard ReadableGuard(AggregateIntentSurface surface) =>
            (column, argument) => surface.ResolveColumn(column.GraphQlName, argument);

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
    }
}
