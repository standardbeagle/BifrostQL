using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

namespace BifrostQL.Mcp;

/// <summary>
/// Compiles declarative root selections against a database model. Compilation
/// resolves every identifier once; request-time binding supplies values only.
/// </summary>
public static class DeclarativeQueryToolCompiler
{
    /// <summary>
    /// Built-in ceiling for a declared collection include (mirrors the generic data
    /// tool's 200-row page cap). A declared include limit can only NARROW this
    /// ceiling, never widen it; an absent limit gets the ceiling. The query carries
    /// <c>ceiling + 1</c> as a truncation sentinel — never a client-side Take, which
    /// would bound the response but not the database work.
    /// </summary>
    internal const int IncludeRowLimitCap = 200;

    /// <summary>
    /// Built-in ceiling for the m2m junction read that feeds a declared include
    /// (mirrors the search tool's 50-row candidate cap). Bounded for the same reason:
    /// the junction read materializes one row per relation edge before any target-side
    /// limit could apply.
    /// </summary>
    internal const int JunctionRowLimitCap = 50;

    internal static int EffectiveIncludeLimit(int? declared) =>
        declared is > 0 ? Math.Min(declared.Value, IncludeRowLimitCap) : IncludeRowLimitCap;


    public static CompiledDeclarativeQueryTool Compile(
        DeclarativeToolDefinition definition,
        IDbModel model,
        IQueryIntentExecutor executor,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(executor);

        var (table, keyColumns, columns, includes) = Check(definition, model);
        return new CompiledDeclarativeQueryTool(
            definition.Name, definition.Root.ById, DetailDefault(definition), table, keyColumns, columns, includes, model, executor, endpoint);
    }

    /// <summary>
    /// Resolves everything <paramref name="definition"/> declares against <paramref name="model"/>,
    /// throwing <see cref="InvalidOperationException"/> naming the tool and the mistake. The one
    /// compile: host start, tools/list and each call all go through it.
    /// </summary>
    internal static (IDbTable Table, ColumnDto[] KeyColumns, ColumnDto[] Columns, CompiledInclude[] Includes) Check(
        DeclarativeToolDefinition definition, IDbModel model)
    {
        var table = model.Tables.FirstOrDefault(candidate =>
            string.Equals($"{candidate.TableSchema}.{candidate.DbName}", definition.Root.Table,
                StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Tool '{definition.Name}' references unknown root table '{definition.Root.Table}'.");

        if (!definition.Params.TryGetValue(definition.Root.ById, out var idParameter))
            throw new InvalidOperationException(
                $"Tool '{definition.Name}' root.byId references undeclared parameter '{definition.Root.ById}'.");
        if (!string.Equals(idParameter.Type, "id", StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Tool '{definition.Name}' root.byId parameter '{definition.Root.ById}' must have type 'id'.");
        var keyColumns = table.KeyColumns.ToArray();
        if (keyColumns.Length == 0)
            throw new InvalidOperationException(
                $"Tool '{definition.Name}' root.byId requires a primary key on '{definition.Root.Table}', which has none.");
        if (idParameter.Table is not null &&
            !string.Equals(idParameter.Table, definition.Root.Table, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Tool '{definition.Name}' root.byId parameter '{definition.Root.ById}' targets '{idParameter.Table}', not root table '{definition.Root.Table}'.");

        if (definition.Params.TryGetValue("detail", out var detailParameter) && detailParameter.Default is { } detailDefault &&
            (detailDefault.ValueKind != JsonValueKind.String || detailDefault.GetString() is not ("summary" or "full")))
            throw new InvalidOperationException(
                $"Tool '{definition.Name}' at params.detail.default must be \"summary\" or \"full\".");

        var columns = definition.Root.Fields.Select(field => ResolveColumn(table, field, definition.Name)).ToArray();
        var includes = definition.Include
            .Select((include, index) => CompileInclude(definition.Name, table, columns, include, index))
            .ToArray();
        return (table, keyColumns, columns, includes);
    }

    private static string DetailDefault(DeclarativeToolDefinition definition) =>
        definition.Params.TryGetValue("detail", out var detail) && detail.Default is { } value && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "summary" : "summary";

    private static CompiledInclude CompileInclude(
        string toolName, IDbTable root, IReadOnlyList<ColumnDto> rootColumns, DeclarativeToolInclude include, int index)
    {
        var path = $"Tool '{toolName}' at include[{index}]";
        var link = root.SingleLinks.TryGetValue(include.Relation, out var single) ? single
            : root.MultiLinks.TryGetValue(include.Relation, out var multi) ? multi
            : null;
        var manyToMany = root.ManyToManyLinks.TryGetValue(include.Relation, out var many) ? many : null;
        if (link is null && manyToMany is null)
            throw new InvalidOperationException($"Tool '{toolName}' include relation '{include.Relation}' is not a model relationship on '{root.TableSchema}.{root.DbName}'.");

        // A table that references itself is both ends of its link: only the collection the
        // name came from says which way it is followed.
        var toOne = single is not null;
        var related = manyToMany?.TargetTable ?? (toOne ? link!.ParentTable : link!.ChildTable);
        if (manyToMany is not null)
            At($"{path}.relation", () =>
            {
                TableLinkResolver.RequireSingleColumnKey(manyToMany, include.Relation, "a many-to-many include");
                return true;
            });
        var fields = (include.Fields ?? []).Select(field => ResolveColumn(related, field, toolName)).ToArray();
        var sort = include.Sort is null ? null : At($"{path}.sort", () => CompileIncludeSort(related, include.Sort));
        if (include.Filter is { } filter)
            At($"{path}.filter", () => QueryToolCompiler.CompileFilter(related, filter));
        var compiled = new CompiledInclude(include, link, toOne, manyToMany, related, fields, sort);
        // Attach it to a throwaway root, as a call does: aggregates resolve only then.
        At(path, () =>
        {
            compiled.Apply(QueryToolCompiler.BuildQuery(root, rootColumns));
            return true;
        });
        return compiled;
    }

    private static T At<T>(string path, Func<T> compile)
    {
        try
        {
            return compile();
        }
        catch (Exception ex) when (ex is ToolPromptException or BifrostExecutionError or InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException($"{path}: {ex.Message}", ex);
        }
    }

    private static string CompileIncludeSort(IDbTable table, string sort)
    {
        var descending = sort.StartsWith("-", StringComparison.Ordinal);
        var column = QueryToolCompiler.ResolveColumn(table, descending ? sort[1..] : sort);
        return column.GraphQlName + (descending ? "_desc" : "_asc");
    }

    private static ColumnDto ResolveColumn(IDbTable table, string name, string toolName)
    {
        if (table.ColumnLookup.TryGetValue(name, out var dbColumn))
            return dbColumn;
        if (table.GraphQlLookup.TryGetValue(name, out var graphQlColumn))
            return graphQlColumn;
        throw new InvalidOperationException(
            $"Tool '{toolName}' root.fields references unknown column '{name}' on table '{table.TableSchema}.{table.DbName}'.");
    }
}

public sealed class CompiledDeclarativeQueryTool
{
    private readonly IDbTable _table;
    private readonly IReadOnlyList<ColumnDto> _keyColumns;
    private readonly IReadOnlyList<ColumnDto> _columns;
    private readonly IReadOnlyList<CompiledInclude> _includes;
    private readonly IDbModel _model;
    private readonly IQueryIntentExecutor _executor;
    private readonly string? _endpoint;
    private readonly string _defaultDetail;

    internal CompiledDeclarativeQueryTool(
        string name,
        string idParameterName,
        string defaultDetail,
        IDbTable table,
        IReadOnlyList<ColumnDto> keyColumns,
        IReadOnlyList<ColumnDto> columns,
        IReadOnlyList<CompiledInclude> includes,
        IDbModel model,
        IQueryIntentExecutor executor,
        string? endpoint)
    {
        Name = name;
        IdParameterName = idParameterName;
        _defaultDetail = defaultDetail;
        _table = table;
        _keyColumns = keyColumns;
        _columns = columns;
        _includes = includes;
        _model = model;
        _executor = executor;
        _endpoint = endpoint;
    }

    public string Name { get; }
    public string IdParameterName { get; }

    /// <summary>
    /// Binds the root query with every applicable include attached (collection includes
    /// as connected joins, aggregate includes as aggregate columns), for SQL inspection.
    /// <see cref="ExecuteAsync"/> runs the root without the collection joins: those
    /// collections are read by <see cref="ExecuteCollectionIncludesAsync"/>.
    /// </summary>
    public GqlObjectQuery Bind(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var query = BindRoot(arguments, includeCollections: true);
        query.ConnectLinks(_model);
        return query;
    }

    private GqlObjectQuery BindRoot(IReadOnlyDictionary<string, JsonElement> arguments, bool includeCollections)
    {
        if (!arguments.TryGetValue(IdParameterName, out var id))
            throw new ToolPromptException($"Missing required parameter '{IdParameterName}' for tool '{Name}'.");

        var keyValues = ParseKeyValues(id);
        var query = QueryToolCompiler.BuildQuery(_table, _columns);
        query.QueryType = QueryType.Single;
        query.Filter = TableFilter.FromPrimaryKey(keyValues, _keyColumns, _table);
        var detail = Detail(arguments);
        foreach (var include in _includes.Where(include => include.Definition.DetailGate != "full" || detail == "full"))
            include.Apply(query, includeCollections);
        return query;
    }

    private string Detail(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        if (!arguments.TryGetValue("detail", out var argument) || argument.ValueKind == JsonValueKind.Null)
            return _defaultDetail;
        var detail = argument.ValueKind == JsonValueKind.String ? argument.GetString()! : argument.GetRawText();
        return argument.ValueKind == JsonValueKind.String && detail is "summary" or "full"
            ? detail
            : throw new ToolPromptException($"Invalid detail '{detail}'. Allowed values: summary, full.");
    }

    public Task<QueryIntentResult> ExecuteAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default)
    {
        // The root carries the aggregate includes only. Collection includes are read
        // by ExecuteCollectionIncludesAsync, each as its own scoped, row-bounded query;
        // joining them here too ran every collection twice and threw the first result away.
        var query = BindRoot(arguments, includeCollections: false);
        return _executor.ExecuteAsync(new QueryIntent
        {
            Query = query,
            UserContext = userContext,
            Endpoint = _endpoint,
        }, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>>> ExecuteCollectionIncludesAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default)
    {
        var withCounts = await RunCollectionsAsync(arguments, userContext, includeTotalCount: false, cancellationToken);
        return withCounts.ToDictionary(entry => entry.Key, entry => entry.Value.Rows, StringComparer.Ordinal);
    }

    /// <summary>
    /// Same as <see cref="ExecuteCollectionIncludesAsync"/> but also reports each
    /// collection's total match count (before the include's row limit), computed on
    /// the SAME transformer-applied query as the rows — so the count carries the
    /// identical tenant/soft-delete/policy scope as the rows it summarizes, never a
    /// wider one. Used by the generic row-context tool for its child summaries.
    /// </summary>
    public Task<IReadOnlyDictionary<string, DeclarativeCollectionResult>> ExecuteCollectionIncludesWithCountsAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default)
        => RunCollectionsAsync(arguments, userContext, includeTotalCount: true, cancellationToken);

    private async Task<IReadOnlyDictionary<string, DeclarativeCollectionResult>> RunCollectionsAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        IDictionary<string, object?> userContext,
        bool includeTotalCount,
        CancellationToken cancellationToken)
    {
        if (!arguments.TryGetValue(IdParameterName, out var id))
            throw new ToolPromptException($"Missing required parameter '{IdParameterName}' for tool '{Name}'.");
        var rootKeyValues = ParseKeyValues(id);
        var rootKeyByDbName = BuildKeyMap(rootKeyValues);
        var detail = Detail(arguments);
        var output = new Dictionary<string, DeclarativeCollectionResult>(StringComparer.Ordinal);
        foreach (var include in _includes.Where(item => item.Definition.Fields is not null &&
                     (item.Definition.DetailGate != "full" || detail == "full")))
        {
            output[include.Definition.As] = await ExecuteCollectionAsync(
                include, rootKeyByDbName, rootKeyValues, userContext, includeTotalCount, cancellationToken);
        }
        return output;
    }

    private async Task<DeclarativeCollectionResult> ExecuteCollectionAsync(
        CompiledInclude include,
        IReadOnlyDictionary<string, object?> rootKeyByDbName,
        IReadOnlyList<object?> rootKeyValues,
        IDictionary<string, object?> userContext,
        bool includeTotalCount,
        CancellationToken cancellationToken)
    {
        var query = QueryToolCompiler.BuildQuery(include.RelatedTable, include.Fields);
        // cap+1 sentinel through the same clamp the SQL applies, so a server ceiling
        // below the tool cap is still recognised as truncation.
        var window = RowProbeWindow.For(_model, DeclarativeQueryToolCompiler.EffectiveIncludeLimit(include.Definition.Limit));
        query.Limit = window.Fetch;
        query.IncludeResult = includeTotalCount;
        if (include.Sort is not null) query.Sort.Add(include.Sort);

        if (include.ManyToMany is { } many)
        {
            // Junction bridge is single-column by model design (ManyToManyLink
            // carries scalar source/target columns). A composite-PK root still
            // works: resolve the one junction-source value from the root key.
            var sourceValue = rootKeyByDbName[many.SourceColumn.DbName];
            var junction = QueryToolCompiler.BuildQuery(many.JunctionTable, [many.JunctionTargetColumn]);
            junction.Filter = RelationFilter(many.JunctionTable, many.JunctionSourceColumn, [sourceValue], null);
            var junctionWindow = RowProbeWindow.For(_model, DeclarativeQueryToolCompiler.JunctionRowLimitCap);
            junction.Limit = junctionWindow.Fetch;
            var junctionRows = await ExecuteQueryAsync(junction, userContext, cancellationToken);
            var junctionTruncated = junctionWindow.HasMore(junctionRows.Count);
            var targetIds = junctionRows.Take(junctionWindow.Page)
                .Select(row => row[many.JunctionTargetColumn.DbName]).ToArray();
            if (targetIds.Length == 0) return DeclarativeCollectionResult.Empty;
            query.Filter = RelationFilter(include.RelatedTable, many.TargetColumn, targetIds, include.Definition.Filter);
            return await ExecuteCollectionResultAsync(query, userContext, window, junctionTruncated, cancellationToken);
        }

        var link = include.Link!;
        // ParentIds/ChildIds are index-aligned column pairs. When the root is the
        // parent (one → many), match children by ALL child FK columns against the
        // root's parent-key values; when the root is the child (many → one), match
        // the parent by ALL parent-key columns against the root's FK values. Every
        // pair is ANDed — never index-zero a composite FK.
        var (fromColumns, matchColumns) = include.ToOne
            ? (link.ChildIds, link.ParentIds)
            : (link.ParentIds, link.ChildIds);

        var fromValues = await ResolveRootValuesAsync(
            fromColumns, rootKeyByDbName, rootKeyValues, userContext, cancellationToken);
        if (fromValues is null || fromValues.Any(value => value is null))
            return DeclarativeCollectionResult.Empty;

        query.Filter = CompositeMatchFilter(include.RelatedTable, matchColumns, fromValues, include.Definition.Filter);
        return await ExecuteCollectionResultAsync(query, userContext, window, upstreamTruncated: false, cancellationToken);
    }

    private async Task<DeclarativeCollectionResult> ExecuteCollectionResultAsync(
        GqlObjectQuery query, IDictionary<string, object?> userContext, RowProbeWindow window,
        bool upstreamTruncated, CancellationToken cancellationToken)
    {
        var result = await _executor.ExecuteAsync(new QueryIntent
        {
            Query = query, UserContext = userContext, Endpoint = _endpoint,
        }, cancellationToken);
        // Receiving the sentinel row means the collection was cut. Report it: a
        // silently partial collection reads as complete. The sentinel row is dropped.
        var truncated = upstreamTruncated || window.HasMore(result.Rows.Count);
        var rows = window.HasMore(result.Rows.Count)
            ? result.Rows.Take(window.Page).ToList()
            : result.Rows;
        return new DeclarativeCollectionResult(rows, result.TotalCount, truncated);
    }

    /// <summary>
    /// Resolves the root row's values for <paramref name="fromColumns"/>. Columns
    /// that are part of the primary key come straight from the parsed key (no
    /// query — single-column child collections stay a single round-trip); any
    /// remaining columns (FK columns in the many → one direction) are read off the
    /// root row within the caller's access scope. Returns null when the root row
    /// is out of scope, so the include yields no children rather than leaking.
    /// </summary>
    private async Task<IReadOnlyList<object?>?> ResolveRootValuesAsync(
        IReadOnlyList<ColumnDto> fromColumns,
        IReadOnlyDictionary<string, object?> rootKeyByDbName,
        IReadOnlyList<object?> rootKeyValues,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken)
    {
        var missing = fromColumns.Where(column => !rootKeyByDbName.ContainsKey(column.DbName)).ToArray();
        IReadOnlyDictionary<string, object?>? rootRow = null;
        if (missing.Length > 0)
        {
            var lookup = QueryToolCompiler.BuildQuery(_table, missing);
            lookup.QueryType = QueryType.Single;
            lookup.Filter = TableFilter.FromPrimaryKey(rootKeyValues, _keyColumns, _table);
            var rows = await ExecuteQueryAsync(lookup, userContext, cancellationToken);
            if (rows.Count == 0) return null;
            rootRow = rows[0];
        }

        var values = new List<object?>(fromColumns.Count);
        foreach (var column in fromColumns)
        {
            if (rootKeyByDbName.TryGetValue(column.DbName, out var keyValue))
                values.Add(keyValue);
            else if (rootRow is not null && rootRow.TryGetValue(column.DbName, out var rowValue))
                values.Add(rowValue);
            else
                return null;
        }
        return values;
    }

    private IReadOnlyDictionary<string, object?> BuildKeyMap(IReadOnlyList<object?> keyValues)
    {
        var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _keyColumns.Count; i++)
            map[_keyColumns[i].DbName] = keyValues[i];
        return map;
    }

    /// <summary>
    /// Parses the id argument into the full ordered primary-key value list — an
    /// array in key order, a 'v1|v2' delimited string, or a single scalar for a
    /// single-column key — through the shared arity-aware
    /// <see cref="ToolJson.ParseKeyValues"/> (no bespoke key parser). Arity mismatches
    /// name the key columns and both accepted forms, mirroring bifrost_row_context.
    /// </summary>
    private IReadOnlyList<object?> ParseKeyValues(JsonElement idElement)
    {
        var raw = ToolJson.ParseKeyValues(idElement, _keyColumns.Count, IdParameterName);

        if (raw.Count != _keyColumns.Count)
            throw new ToolPromptException(
                $"Table '{_table.DbName}' has a primary key of {_keyColumns.Count} column(s) " +
                $"({string.Join(", ", _keyColumns.Select(column => column.ColumnName))}) but '{IdParameterName}' " +
                $"supplied {raw.Count} value(s). Pass an array in that column order, or a '|'-delimited string.");

        return raw.Select((value, i) => QueryToolCompiler.CoerceKeyValue(_keyColumns[i], value)).ToList();
    }

    /// <summary>
    /// Builds an AND-of-equalities predicate matching <paramref name="columns"/>
    /// (a single- or multi-column FK) against <paramref name="values"/>, combined
    /// with any declared include filter. All values bind as SQL parameters through
    /// <see cref="QueryToolCompiler.CompileFilter"/>.
    /// </summary>
    private static TableFilter CompositeMatchFilter(
        IDbTable table, IReadOnlyList<ColumnDto> columns, IReadOnlyList<object?> values, JsonElement? declaredFilter)
    {
        JsonNode match;
        if (columns.Count == 1)
        {
            match = new JsonObject
            {
                [columns[0].GraphQlName] = new JsonObject { ["_eq"] = JsonSerializer.SerializeToNode(values[0]) },
            };
        }
        else
        {
            var pairs = new JsonArray();
            for (var i = 0; i < columns.Count; i++)
                pairs.Add(new JsonObject
                {
                    [columns[i].GraphQlName] = new JsonObject { ["_eq"] = JsonSerializer.SerializeToNode(values[i]) },
                });
            match = new JsonObject { ["and"] = pairs };
        }

        JsonNode filter = declaredFilter is { } declared
            ? new JsonObject { ["and"] = new JsonArray(JsonNode.Parse(declared.GetRawText()), match) }
            : match;
        return QueryToolCompiler.CompileFilter(table, JsonSerializer.SerializeToElement(filter));
    }

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteQueryAsync(
        GqlObjectQuery query, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
    {
        var result = await _executor.ExecuteAsync(new QueryIntent
        {
            Query = query, UserContext = userContext, Endpoint = _endpoint,
        }, cancellationToken);
        return result.Rows;
    }

    private static TableFilter RelationFilter(
        IDbTable table, ColumnDto column, IReadOnlyList<object?> values, JsonElement? declaredFilter)
    {
        var relation = new JsonObject
        {
            [column.GraphQlName] = new JsonObject
            {
                [values.Count == 1 ? "_eq" : "_in"] = values.Count == 1
                    ? JsonSerializer.SerializeToNode(values[0])
                    : JsonSerializer.SerializeToNode(values),
            },
        };
        JsonNode filter = declaredFilter is { } declared
            ? new JsonObject { ["and"] = new JsonArray(JsonNode.Parse(declared.GetRawText()), relation) }
            : relation;
        return QueryToolCompiler.CompileFilter(table, JsonSerializer.SerializeToElement(filter));
    }
}

/// <summary>
/// One declared collection include's execution result: the (limited) rows plus the
/// total number of matches within the caller's access scope, both from the same
/// transformer-applied query so the count can never report a wider scope than the rows.
/// <see cref="Truncated"/> is true when the built-in ceiling (or a declared limit that
/// narrows it) cut the collection — never silently partial.
/// </summary>
public sealed record DeclarativeCollectionResult(
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    int? TotalCount,
    bool Truncated = false)
{
    public static DeclarativeCollectionResult Empty { get; } = new([], 0);
}

internal sealed record CompiledInclude(
    DeclarativeToolInclude Definition,
    TableLinkDto? Link,
    bool ToOne,
    ManyToManyLink? ManyToMany,
    IDbTable RelatedTable,
    IReadOnlyList<ColumnDto> Fields,
    string? Sort)
{
    public void Apply(GqlObjectQuery root, bool includeCollection = true)
    {
        if (includeCollection && Definition.Fields is not null)
        {
            var child = QueryToolCompiler.BuildQuery(RelatedTable, Fields);
            child.GraphQlName = Definition.Relation;
            child.FieldName = Definition.Relation;
            child.Alias = Definition.As;
            child.Limit = DeclarativeQueryToolCompiler.EffectiveIncludeLimit(Definition.Limit);
            if (Sort is not null)
                child.Sort.Add(Sort);
            if (Definition.Filter is { } filter)
                child.Filter = QueryToolCompiler.CompileFilter(RelatedTable, filter);
            root.Links.Add(child);
        }

        if (Definition.Aggregate is { } aggregate)
        {
            AddAggregate(root, aggregate.Count ? AggregateOperationType.Count : null,
                RelatedTable.KeyColumns.FirstOrDefault(), "count");
            AddAggregate(root, aggregate.Sum is null ? null : AggregateOperationType.Sum,
                ResolveAggregateColumn(aggregate.Sum), "sum");
            AddAggregate(root, aggregate.Avg is null ? null : AggregateOperationType.Avg,
                ResolveAggregateColumn(aggregate.Avg), "avg");
            AddAggregate(root, aggregate.Min is null ? null : AggregateOperationType.Min,
                ResolveAggregateColumn(aggregate.Min), "min");
            AddAggregate(root, aggregate.Max is null ? null : AggregateOperationType.Max,
                ResolveAggregateColumn(aggregate.Max), "max");
        }
    }

    private ColumnDto? ResolveAggregateColumn(string? name) =>
        name is null ? null : QueryToolCompiler.ResolveColumn(RelatedTable, name);

    private void AddAggregate(GqlObjectQuery root, AggregateOperationType? operation, ColumnDto? column, string suffix)
    {
        if (operation is null)
            return;
        if (column is null)
            throw new InvalidOperationException($"Aggregate '{Definition.As}.{suffix}' requires a key column on '{RelatedTable.DbName}'.");
        List<(LinkDirection Direction, TableLinkDto Link)> links;
        if (ManyToMany is { } many)
        {
            var sourceToJunction = new TableLinkDto
            {
                Name = Definition.Relation,
                ParentTable = many.SourceTable,
                ChildTable = many.JunctionTable,
                ParentId = many.SourceColumn,
                ChildId = many.JunctionSourceColumn,
                ParentIds = [many.SourceColumn],
                ChildIds = [many.JunctionSourceColumn],
            };
            var junctionToTarget = new TableLinkDto
            {
                Name = Definition.Relation,
                ParentTable = many.TargetTable,
                ChildTable = many.JunctionTable,
                ParentId = many.TargetColumn,
                ChildId = many.JunctionTargetColumn,
                ParentIds = [many.TargetColumn],
                ChildIds = [many.JunctionTargetColumn],
            };
            links = [(LinkDirection.OneToMany, sourceToJunction), (LinkDirection.ManyToOne, junctionToTarget)];
        }
        else
        {
            links = [(ToOne ? LinkDirection.ManyToOne : LinkDirection.OneToMany, Link!)];
        }

        var aggregate = new GqlAggregateColumn(links, column.DbName,
            $"{Definition.As}_{suffix}", operation.Value);
        var declaredFilter = Definition.Filter is { } filter
            ? QueryToolCompiler.CompileFilter(RelatedTable, filter)
            : null;
        for (var i = 0; i < links.Count; ++i)
            aggregate.DeclaredLinkFilters.Add(i == links.Count - 1 ? declaredFilter : null);
        root.AggregateColumns.Add(aggregate);
    }
}
