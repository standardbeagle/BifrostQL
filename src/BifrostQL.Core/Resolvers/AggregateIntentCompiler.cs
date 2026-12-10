using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// What a front door supplies to <see cref="AggregateIntentCompiler"/>: the table it
    /// resolved, how it names things, how it resolves a caller-named column, and the exception
    /// its callers read. The compiler owns the aggregate vocabulary (group keys, grains,
    /// measures, order, limit) and the result shape; the surface owns everything about who may
    /// see which column and how a refusal reaches its client.
    /// </summary>
    public sealed class AggregateIntentSurface
    {
        /// <summary>The model the table belongs to (type mapper, dialect, row ceiling).</summary>
        public required IDbModel Model { get; init; }

        /// <summary>The resolved table the aggregate reads.</summary>
        public required IDbTable Table { get; init; }

        /// <summary>The table's name in refusals and in the payload's <c>table</c> field.</summary>
        public required string TableName { get; init; }

        /// <summary>
        /// Resolves a caller-named column for one argument (<c>groupBy</c>, <c>measures</c>, …)
        /// or throws the surface's own refusal. A column the caller may not read must resolve
        /// exactly like one that does not exist, and the refusal may name only readable columns.
        /// </summary>
        public required Func<string, string, ColumnDto> ResolveColumn { get; init; }

        /// <summary>True for a column the caller may read: the only columns a suggestion lists.</summary>
        public required Func<ColumnDto, bool> IsReadable { get; init; }

        /// <summary>A column's name in refusals.</summary>
        public required Func<ColumnDto, string> ColumnName { get; init; }

        /// <summary>Builds the surface's refusal from a message written for its caller.</summary>
        public required Func<string, Exception> Refuse { get; init; }
    }

    /// <summary>
    /// A compiled aggregate: the grouped <see cref="Query"/> to hand to
    /// <see cref="IQueryIntentExecutor"/> and what <see cref="AggregateIntentCompiler.Shape"/>
    /// needs to read its rows back.
    /// </summary>
    public sealed class AggregateIntentPlan
    {
        internal AggregateIntentPlan(
            AggregateIntentSurface surface,
            GqlObjectQuery query,
            RowProbeWindow window,
            bool limited,
            IReadOnlyList<AggregateGroupColumn> groupColumns,
            IReadOnlyList<(string Key, string Alias)> measureKeys)
        {
            Surface = surface;
            Query = query;
            Window = window;
            Limited = limited;
            GroupColumns = groupColumns;
            MeasureKeys = measureKeys;
        }

        internal AggregateIntentSurface Surface { get; }

        /// <summary>The grouped read, with <c>Limit</c> set to the probe window's fetch (cap + 1).</summary>
        public GqlObjectQuery Query { get; }

        /// <summary>The group window: <see cref="RowProbeWindow.Page"/> groups at most, one more fetched as the sentinel.</summary>
        public RowProbeWindow Window { get; }

        /// <summary>True when the caller asked for fewer groups than the cap (<c>limit</c>).</summary>
        internal bool Limited { get; }

        internal IReadOnlyList<AggregateGroupColumn> GroupColumns { get; }

        internal IReadOnlyList<(string Key, string Alias)> MeasureKeys { get; }
    }

    /// <summary>
    /// The one home of the JSON aggregate request shared by the non-GraphQL front doors: MCP's
    /// <c>bifrost_aggregate</c> and chat's <c>aggregate_&lt;table&gt;</c> (and the chat view
    /// tools). It compiles <c>groupBy</c>, <c>groupByGrain</c>, <c>measures</c>
    /// (<c>count</c>, <c>countDistinct</c>, <c>sum</c>, <c>avg</c>, <c>min</c>, <c>max</c>),
    /// <c>orderBy</c> and <c>limit</c> onto <see cref="GroupedAggregate"/>, the machinery the
    /// GraphQL <c>&lt;table&gt;Aggregate</c> field runs on, and shapes the grouped rows into
    /// the <c>{table, groups, returnedCount, truncated}</c> payload.
    /// <para>The query carries the cap as its limit, one past the page (<see cref="RowProbeWindow"/>):
    /// the database never groups more than the caller can be shown, and a full window reads as
    /// <c>truncated</c>, never as the complete answer. Callers execute it through
    /// <see cref="IQueryIntentExecutor"/>, so tenant isolation, soft-delete and the column read
    /// guards constrain the rows before grouping. No caller text reaches SQL: every name resolves
    /// to a model column, grains and functions to enums, and filter values bind as parameters.</para>
    /// </summary>
    public static class AggregateIntentCompiler
    {
        /// <summary>The most groups one call returns.</summary>
        public const int MaxGroups = 100;

        /// <summary>The measure functions, in the order refusals list them.</summary>
        public static readonly IReadOnlyList<string> MeasureFunctions =
            AggregateSurface.Measures.Select(m => m.Name).ToArray();

        /// <summary>The directions an <c>orderBy</c> entry takes.</summary>
        public static readonly IReadOnlyList<string> Directions = new[] { "asc", "desc" };

        /// <summary>The grain names a <c>groupByGrain</c> entry takes.</summary>
        public static readonly IReadOnlyList<string> GrainNames =
            Enum.GetValues<DateGrain>().Select(DateGrains.GraphQlName).ToArray();

        /// <summary>
        /// Compiles the aggregate arguments in <paramref name="arguments"/> (other keys are the
        /// caller's to validate) over <paramref name="filter"/>, which the surface compiled from
        /// its own filter vocabulary. Throws the surface's refusal for every bad argument.
        /// </summary>
        public static AggregateIntentPlan Compile(
            AggregateIntentSurface surface,
            IReadOnlyDictionary<string, JsonElement> arguments,
            TableFilter? filter)
        {
            ArgumentNullException.ThrowIfNull(surface);
            ArgumentNullException.ThrowIfNull(arguments);

            var groupColumns = CompileGroupColumns(surface, StringArray(surface, arguments, "groupBy"));
            groupColumns = groupColumns.Concat(CompileGrainColumns(surface, groupColumns, Argument(arguments, "groupByGrain"))).ToList();
            var (includeCount, valueColumns, measureKeys) = CompileMeasures(surface, Argument(arguments, "measures"));
            var order = CompileOrder(surface, Argument(arguments, "orderBy"));
            var limit = CompileLimit(surface, Argument(arguments, "limit"));

            var table = surface.Table;
            var query = new GqlObjectQuery
            {
                DbTable = table,
                SchemaName = table.TableSchema,
                TableName = table.DbName,
                GraphQlName = table.GraphQlName,
                Path = table.GraphQlName,
                Filter = filter,
                GroupedAggregate = new GroupedAggregate
                {
                    GroupColumns = groupColumns,
                    IncludeCount = includeCount,
                    ValueColumns = valueColumns,
                    OrderBy = order,
                },
            };
            // The cap rides on the query, so the database never groups more than the caller
            // can be shown. The server ceiling may narrow it further, and the same clamp the
            // SQL applies decides that here (one rule, not two), so a full window is
            // recognised as truncation rather than reported as the complete answer.
            var window = RowProbeWindow.For(surface.Model, limit ?? MaxGroups);
            query.Limit = window.Fetch;
            return new AggregateIntentPlan(surface, query, window, limit is not null, groupColumns, measureKeys);
        }

        /// <summary>
        /// Shapes the grouped rows of <paramref name="plan"/>'s query into
        /// <c>{table, groups: [{group, measures}], returnedCount, truncated, message?}</c>. Group
        /// keys are keyed by column GraphQL name, measures <c>count</c> or <c>&lt;fn&gt;_&lt;column&gt;</c>.
        /// A date-grain key reads back as its period start, as the GraphQL aggregate returns it.
        /// <paramref name="charCap"/>, when set, drops trailing groups until the serialized
        /// payload fits, and the drop is reported as truncation, never silently.
        /// </summary>
        public static JsonObject Shape(
            AggregateIntentPlan plan, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int? charCap = null)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(rows);

            var typeMapper = plan.Surface.Model.TypeMapper;
            // A full window means the group set is at least as large as the window, so the
            // answer is partial: say so. A partial result that looks complete is worse than an
            // explicit partial one.
            var truncated = plan.Window.HasMore(rows.Count);
            var groups = new List<JsonObject>();
            foreach (var row in rows.Take(plan.Window.Page))
            {
                var group = new JsonObject();
                foreach (var groupColumn in plan.GroupColumns)
                {
                    var raw = row.GetValueOrDefault(groupColumn.GraphQlName);
                    group[groupColumn.GraphQlName] = ToJsonNode(groupColumn.Grain is null
                        ? raw
                        : AggregateSurface.DateBucketValue(raw, groupColumn.Column, typeMapper));
                }
                var measures = new JsonObject();
                foreach (var (key, alias) in plan.MeasureKeys)
                    measures[key] = ToJsonNode(row.GetValueOrDefault(alias));
                groups.Add(new JsonObject { ["group"] = group, ["measures"] = measures });
            }

            var payload = Payload(plan, groups, groups.Count, truncated, payloadTrimmed: false);
            if (charCap is not { } cap || payload.ToJsonString().Length <= cap)
                return payload;

            // Each group is serialized once; the longest prefix that fits is found by summing.
            var sizes = groups.Select(g => g.ToJsonString().Length + 1).ToArray();
            var overhead = Payload(plan, new List<JsonObject>(), 0, true, payloadTrimmed: true).ToJsonString().Length + 8;
            var kept = 0;
            var used = overhead;
            while (kept < sizes.Length && used + sizes[kept] <= cap)
                used += sizes[kept++];
            return Payload(plan, groups.Take(kept).Select(g => (JsonObject)g.DeepClone()).ToList(), kept, true, payloadTrimmed: true);
        }

        private static JsonObject Payload(
            AggregateIntentPlan plan, IReadOnlyList<JsonObject> groups, int count, bool truncated, bool payloadTrimmed)
        {
            var array = new JsonArray();
            foreach (var group in groups)
                array.Add(group);
            var payload = new JsonObject
            {
                ["table"] = plan.Surface.TableName,
                ["groups"] = array,
                ["returnedCount"] = count,
                ["truncated"] = truncated,
            };
            if (payloadTrimmed)
            {
                payload["message"] =
                    $"Showing the first {count} groups; the rest did not fit the result size cap — " +
                    "add a filter or group by fewer / lower-cardinality columns.";
            }
            else if (truncated)
            {
                payload["message"] = plan.Limited
                    ? $"More groups match than the limit; showing the first {count} — " +
                      $"raise limit (at most {MaxGroups}), add a filter or group by fewer / lower-cardinality columns."
                    : $"More groups match than the server returns; showing the first {count} — " +
                      "add a filter or group by fewer / lower-cardinality columns.";
            }
            return payload;
        }

        private static JsonNode? ToJsonNode(object? value) =>
            value is null ? null : JsonSerializer.SerializeToNode(value, WireJson.Options);

        // ---- arguments -------------------------------------------------------------------

        private static JsonElement? Argument(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
            arguments.TryGetValue(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? value
                : null;

        private static IReadOnlyList<string>? StringArray(
            AggregateIntentSurface surface, IReadOnlyDictionary<string, JsonElement> arguments, string name)
        {
            if (Argument(arguments, name) is not { } element)
                return null;
            if (element.ValueKind != JsonValueKind.Array)
                throw surface.Refuse($"Argument '{name}' must be an array of strings.");
            var values = new List<string>();
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw surface.Refuse($"Argument '{name}' must contain only strings.");
                values.Add(item.GetString()!);
            }
            return values;
        }

        private static string? StringProperty(AggregateIntentSurface surface, JsonElement obj, string property)
        {
            if (!obj.TryGetProperty(property, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            if (value.ValueKind != JsonValueKind.String)
                throw surface.Refuse($"'{property}' must be a string.");
            return value.GetString();
        }

        private static void RejectUnknownProperties(
            AggregateIntentSurface surface, JsonElement obj, string argument, params string[] allowed)
        {
            foreach (var property in obj.EnumerateObject())
            {
                if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                    throw surface.Refuse(
                        $"Unknown property '{property.Name}' in a '{argument}' entry. Valid properties: {string.Join(", ", allowed)}.");
            }
        }

        // ---- group keys ------------------------------------------------------------------

        private static List<AggregateGroupColumn> CompileGroupColumns(
            AggregateIntentSurface surface, IReadOnlyList<string>? groupBy)
        {
            if (groupBy is null)
                return new List<AggregateGroupColumn>();
            if (groupBy.Count == 0)
                throw surface.Refuse("groupBy must be a non-empty array of column names, or be omitted.");

            var result = new List<AggregateGroupColumn>(groupBy.Count);
            foreach (var name in groupBy)
            {
                var column = surface.ResolveColumn(name, "groupBy");
                if (result.All(g => g.Column.DbName != column.DbName))
                    result.Add(new AggregateGroupColumn(column, column.GraphQlName));
            }
            return result;
        }

        /// <summary>
        /// <c>groupByGrain: [{column, grain}]</c>: a date or date-time column bucketed to the
        /// start of its period. A column the dialect cannot bucket, an unknown grain, or a
        /// column already grouped (two keys under one alias) is refused here, with the choices,
        /// before the SQL builder's own backstop would fault the read.
        /// </summary>
        private static IEnumerable<AggregateGroupColumn> CompileGrainColumns(
            AggregateIntentSurface surface, IReadOnlyList<AggregateGroupColumn> plainGroups, JsonElement? element)
        {
            if (element is not { } entries)
                return Array.Empty<AggregateGroupColumn>();
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
                throw surface.Refuse(
                    "groupByGrain must be a non-empty array of {\"column\":...,\"grain\":...} objects, or be omitted, " +
                    "e.g. [{\"column\":\"order_date\",\"grain\":\"month\"}].");

            var result = new List<AggregateGroupColumn>();
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw surface.Refuse("Each groupByGrain entry must be an object {\"column\":...,\"grain\":...}.");
                RejectUnknownProperties(surface, entry, "groupByGrain", "column", "grain");
                var columnName = StringProperty(surface, entry, "column")
                    ?? throw surface.Refuse("A groupByGrain entry is missing 'column'.");
                var grainName = StringProperty(surface, entry, "grain");
                var grain = DateGrains.FromGraphQlName(grainName)
                    ?? throw surface.Refuse(
                        $"Unknown grain '{grainName}'. Valid grains: {string.Join(", ", GrainNames)}.");

                var column = surface.ResolveColumn(columnName, "groupByGrain");
                if (!AggregateSurface.SupportsDateGrain(column, surface.Model.Dialect))
                {
                    var dateColumns = AggregateSurface.DateGrainColumns(surface.Table, surface.Model.Dialect)
                        .Where(surface.IsReadable)
                        .Select(surface.ColumnName)
                        .ToArray();
                    throw surface.Refuse(
                        $"Column '{surface.ColumnName(column)}' is not a date or date-time column, so it has no grain. " +
                        (dateColumns.Length > 0
                            ? $"Date columns on '{surface.TableName}': {string.Join(", ", dateColumns)}."
                            : $"Table '{surface.TableName}' has no date column a grain can bucket."));
                }
                if (plainGroups.Concat(result).Any(g => g.Column.DbName == column.DbName))
                    throw surface.Refuse(
                        $"Column '{surface.ColumnName(column)}' is grouped more than once; name it once, in groupBy or in groupByGrain.");
                result.Add(new AggregateGroupColumn(column, column.GraphQlName, grain));
            }
            return result;
        }

        // ---- measures --------------------------------------------------------------------

        /// <summary>
        /// Compiles the measures array into the grouped-aggregate spec plus the ordered response
        /// keys (<c>count</c> / <c>&lt;fn&gt;_&lt;column&gt;</c> → SQL alias). Duplicate measures
        /// collapse to one so the SQL never projects the same alias twice.
        /// </summary>
        private static (bool IncludeCount, IReadOnlyList<AggregateValueColumn> ValueColumns,
            IReadOnlyList<(string Key, string Alias)> MeasureKeys) CompileMeasures(
            AggregateIntentSurface surface, JsonElement? measuresElement)
        {
            if (measuresElement is not { ValueKind: JsonValueKind.Array } measures || measures.GetArrayLength() == 0)
                throw surface.Refuse(
                    "Missing or empty required argument 'measures'. Provide at least one measure, " +
                    "e.g. [{\"fn\":\"count\"}] or [{\"fn\":\"sum\",\"column\":\"total\"}].");

            var includeCount = false;
            var valueColumns = new List<AggregateValueColumn>();
            var measureKeys = new List<(string Key, string Alias)>();
            foreach (var measure in measures.EnumerateArray())
            {
                if (measure.ValueKind != JsonValueKind.Object)
                    throw surface.Refuse(
                        "Each measure must be an object {\"fn\":..., \"column\":...}, e.g. {\"fn\":\"sum\",\"column\":\"total\"}.");

                var (fn, operation, distinct, column) = CompileMeasure(surface, measure, "measures");
                if (column is null)
                {
                    if (!includeCount)
                    {
                        includeCount = true;
                        measureKeys.Add(("count", GroupedAggregate.CountAlias));
                    }
                    continue;
                }

                var opGroup = distinct ? AggregateSurface.CountDistinctField : "_" + fn;
                var alias = AggregateSurface.ValueAlias(opGroup, column.GraphQlName);
                if (valueColumns.All(v => v.SqlAlias != alias))
                {
                    valueColumns.Add(new AggregateValueColumn(operation, column, opGroup, alias, distinct));
                    measureKeys.Add(($"{fn}_{column.GraphQlName}", alias));
                }
            }

            return (includeCount, valueColumns, measureKeys);
        }

        /// <summary>
        /// One <c>{fn, column}</c> measure, as <c>measures</c> and <c>orderBy</c> both name it:
        /// <c>count</c> takes no column, <c>countDistinct</c> any readable column, and
        /// <c>sum</c>/<c>avg</c>/<c>min</c>/<c>max</c> a numeric one. A null column is <c>COUNT(*)</c>.
        /// </summary>
        private static (string Fn, AggregateOperationType Operation, bool Distinct, ColumnDto? Column) CompileMeasure(
            AggregateIntentSurface surface, JsonElement measure, string argument)
        {
            var requested = StringProperty(surface, measure, "fn")
                ?? throw surface.Refuse(
                    $"Measure is missing 'fn'. Supported functions: {string.Join(", ", MeasureFunctions)}.");
            var match = AggregateSurface.Measures.FirstOrDefault(
                m => string.Equals(m.Name, requested, StringComparison.OrdinalIgnoreCase));
            if (match.Name is null)
                throw surface.Refuse(
                    $"Unknown measure function '{requested}'. Supported functions: {string.Join(", ", MeasureFunctions)}.");
            var fn = match.Name;
            var columnName = StringProperty(surface, measure, "column");

            if (match.Operation == AggregateOperationType.Count && !match.Distinct)
            {
                if (columnName is not null)
                    throw surface.Refuse(
                        "count counts rows and does not take a column; omit 'column' (use {\"fn\":\"count\"}).");
                return (fn, match.Operation, false, null);
            }

            if (columnName is null)
                throw surface.Refuse(
                    $"Measure '{fn}' requires 'column', e.g. {{\"fn\":\"{fn}\",\"column\":\"total\"}}.");

            var column = surface.ResolveColumn(columnName, argument);
            if (!match.Distinct && !AggregateSurface.IsNumeric(surface.Model.TypeMapper.GetGraphQlType(column.EffectiveDataType)))
            {
                // Suggest only NUMERIC columns the caller may read: a read-denied numeric
                // column's name must not surface even on an otherwise-readable table (invariant 4).
                var numeric = AggregateSurface.NumericColumns(surface.Table, surface.Model.TypeMapper)
                    .Where(surface.IsReadable)
                    .Select(surface.ColumnName)
                    .ToArray();
                throw surface.Refuse(
                    $"Column '{surface.ColumnName(column)}' ({column.DataType}) is not numeric, so '{fn}' cannot aggregate it. " +
                    (numeric.Length > 0
                        ? $"Numeric columns on '{surface.TableName}': {string.Join(", ", numeric)}."
                        : $"Table '{surface.TableName}' has no numeric columns; only count and countDistinct are available."));
            }
            return (fn, match.Operation, match.Distinct, column);
        }

        // ---- order and limit -------------------------------------------------------------

        /// <summary>
        /// <c>orderBy: [{fn, column?, direction?}]</c>: the measures the groups are ordered by,
        /// before the group keys. Top-N is <c>orderBy</c> plus <c>limit</c>. A measure need not
        /// be one of <c>measures</c>.
        /// </summary>
        private static IReadOnlyList<AggregateOrder> CompileOrder(AggregateIntentSurface surface, JsonElement? element)
        {
            if (element is not { } entries)
                return Array.Empty<AggregateOrder>();
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
                throw surface.Refuse(
                    "orderBy must be a non-empty array of {\"fn\":...,\"column\":...,\"direction\":\"asc\"|\"desc\"} objects, or be omitted, " +
                    "e.g. [{\"fn\":\"sum\",\"column\":\"total\",\"direction\":\"desc\"}].");

            var result = new List<AggregateOrder>();
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw surface.Refuse("Each orderBy entry must be an object {\"fn\":...,\"column\":...,\"direction\":...}.");
                RejectUnknownProperties(surface, entry, "orderBy", "fn", "column", "direction");
                var direction = StringProperty(surface, entry, "direction") ?? "asc";
                if (!Directions.Contains(direction, StringComparer.Ordinal))
                    throw surface.Refuse($"Unknown orderBy direction '{direction}'. Valid directions: asc, desc.");
                var (_, operation, distinct, column) = CompileMeasure(surface, entry, "orderBy");
                result.Add(new AggregateOrder(operation, column, distinct, direction == "desc"));
            }
            return result;
        }

        private static int? CompileLimit(AggregateIntentSurface surface, JsonElement? element)
        {
            if (element is not { } value)
                return null;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var limit) && limit is >= 1 and <= MaxGroups)
                return limit;
            throw surface.Refuse($"'limit' must be an integer from 1 to {MaxGroups}.");
        }
    }
}
