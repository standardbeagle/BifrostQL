using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Schema;
using GraphQL;
using GraphQL.Resolvers;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Root resolver for a table's GROUP BY aggregate field
    /// (<c>&lt;table&gt;Aggregate(filter, groupBy) { ... }</c>). Builds a grouped
    /// <see cref="GqlObjectQuery"/> from the field's arguments and selection set,
    /// then hands it to <see cref="ISqlExecutionManager.ResolveAggregateAsync"/> which
    /// applies the same filter transformers (tenant isolation, soft-delete) as row
    /// queries before the SQL runs. Wired directly (not via the join dispatcher)
    /// because it needs the raw selection set to know which ops were requested.
    /// </summary>
    public sealed class AggregateTableResolver : IFieldResolver
    {
        private readonly IDbTable _table;

        public AggregateTableResolver(IDbTable table) => _table = table;

        public async ValueTask<object?> ResolveAsync(IResolveFieldContext context)
        {
            try
            {
                var bifrost = new BifrostContextAdapter(context);
                var query = BuildQuery(context, bifrost.Model.TypeMapper);
                return await bifrost.Executor.ResolveAggregateAsync(new BifrostFieldContextAdapter(context), _table, query);
            }
            catch (BifrostExecutionError ex)
            {
                throw BifrostGraphQlError.From(ex);
            }
        }

        private GqlObjectQuery BuildQuery(IResolveFieldContext context, ITypeMapper typeMapper)
        {
            var filterArg = context.GetArgument<Dictionary<string, object?>>("filter");
            var filter = filterArg is { Count: > 0 }
                ? TableFilter.FromObject(filterArg, _table)
                : null;

            var groupColumns = ResolveGroupColumns(context).Concat(ResolveGrainColumns(context)).ToList();
            RefuseUngroupedSelections(context, groupColumns);
            var grouped = new GroupedAggregate
            {
                GroupColumns = groupColumns,
                IncludeCount = SelectionWalk.SelectedFieldNodes(context).ContainsKey(AggregateSurface.CountField),
                ValueColumns = ResolveValueColumns(context, typeMapper),
                OrderBy = ResolveOrder(context, typeMapper),
            };

            return new GqlObjectQuery
            {
                DbTable = _table,
                TableName = _table.DbName,
                SchemaName = _table.TableSchema,
                GraphQlName = _table.GraphQlName,
                FieldName = AggregateSurface.AggregateFieldName(_table),
                Alias = context.FieldAst.Alias?.Name?.StringValue,
                // The shape every transformer sees: a link read (LinkRead.TryScope) refuses an
                // aggregate, which a Standard read would let through to a link caller.
                QueryType = QueryType.Aggregate,
                Filter = filter,
                GroupedAggregate = grouped,
                // Paging arguments for the GROUP window. They are clamped to the
                // model's max-query-rows ceiling when the SQL is built, so a client
                // can only narrow the window the server already bounds.
                Limit = context.GetArgument<int?>("limit"),
                Offset = context.GetArgument<int?>("offset"),
            };
        }

        /// <summary>
        /// A column selected on the group row but not grouped by has no per-group value. That is a
        /// fault of the request, so it is refused once, before any SQL, rather than by
        /// <see cref="AggregateFieldResolver"/> once per group row.
        /// </summary>
        private static void RefuseUngroupedSelections(IResolveFieldContext context, IReadOnlyList<AggregateGroupColumn> groupColumns)
        {
            foreach (var name in SelectionWalk.SelectedFieldNodes(context).Keys)
            {
                if (name.StartsWith("__", StringComparison.Ordinal)
                    || name == AggregateSurface.CountField
                    || name == AggregateSurface.CountDistinctField
                    || AggregateSurface.ValueOps.Any(op => op.OpGroup == name)
                    || groupColumns.Any(c => c.Column.GraphQlName == name))
                    continue;
                throw new BifrostExecutionError(AggregateFieldResolver.NotGroupedMessage(name));
            }
        }

        /// <summary>
        /// Resolves the <c>groupBy</c> enum members to model columns, preserving
        /// request order. Each member is a schema-derived column-enum value, so it
        /// always maps to a real column; an unmapped value is a schema/client bug and
        /// fails fast rather than reaching SQL.
        /// </summary>
        private IReadOnlyList<AggregateGroupColumn> ResolveGroupColumns(IResolveFieldContext context)
        {
            var groupBy = context.GetArgument<List<object?>>("groupBy");
            if (groupBy is not { Count: > 0 })
                return Array.Empty<AggregateGroupColumn>();

            var result = new List<AggregateGroupColumn>(groupBy.Count);
            foreach (var member in groupBy)
            {
                var graphQlName = member?.ToString()
                    ?? throw new BifrostExecutionError($"Null groupBy column on aggregate of '{_table.GraphQlName}'.");
                if (!_table.GraphQlLookup.TryGetValue(graphQlName, out var column))
                    throw new BifrostExecutionError($"Unknown groupBy column '{graphQlName}' on aggregate of '{_table.GraphQlName}'.");
                result.Add(new AggregateGroupColumn(column, column.GraphQlName));
            }
            return result;
        }

        /// <summary>
        /// Resolves the <c>groupByGrain</c> entries to grained group keys, after the plain
        /// <c>groupBy</c> keys. The column is a member of the table's date-column enum and the
        /// grain a <c>DateGrain</c> value, so neither is client text; the dialect renders the
        /// bucket when the SQL is built.
        /// </summary>
        private IReadOnlyList<AggregateGroupColumn> ResolveGrainColumns(IResolveFieldContext context)
        {
            if (!context.HasArgument("groupByGrain"))
                return Array.Empty<AggregateGroupColumn>();
            var entries = context.GetArgument<List<object?>>("groupByGrain")?.OfType<IDictionary<string, object?>>().ToList();
            if (entries is not { Count: > 0 })
                return Array.Empty<AggregateGroupColumn>();

            var result = new List<AggregateGroupColumn>(entries.Count);
            foreach (var entry in entries)
            {
                var column = ColumnOf(Field(entry, "column"), "groupByGrain");
                var grain = DateGrains.FromGraphQlName(Field(entry, "grain")?.ToString())
                    ?? throw new BifrostExecutionError($"Unknown date grain on aggregate of '{_table.GraphQlName}'.");
                result.Add(new AggregateGroupColumn(column, column.GraphQlName, grain));
            }
            return result;
        }

        /// <summary>
        /// Resolves the <c>orderBy</c> entries. Each names one measure: <c>count</c> takes no
        /// column; <c>countDistinct</c> takes any groupable column; <c>sum</c>, <c>avg</c>,
        /// <c>min</c> and <c>max</c> take a numeric one, as their selections do. A measure need
        /// not be selected to order by it.
        /// </summary>
        private IReadOnlyList<AggregateOrder> ResolveOrder(IResolveFieldContext context, ITypeMapper typeMapper)
        {
            if (!context.HasArgument("orderBy"))
                return Array.Empty<AggregateOrder>();
            var entries = context.GetArgument<List<object?>>("orderBy")?.OfType<IDictionary<string, object?>>().ToList();
            if (entries is not { Count: > 0 })
                return Array.Empty<AggregateOrder>();

            var numeric = AggregateSurface.NumericColumns(_table, typeMapper)
                .Select(c => c.GraphQlName)
                .ToHashSet(StringComparer.Ordinal);
            var result = new List<AggregateOrder>(entries.Count);
            foreach (var entry in entries)
            {
                var measureName = Field(entry, "measure")?.ToString();
                var measure = AggregateSurface.Measures.FirstOrDefault(m => m.Name == measureName);
                if (measure.Name is null)
                    throw new BifrostExecutionError($"Unknown orderBy measure on aggregate of '{_table.GraphQlName}'.");
                var descending = Field(entry, "direction")?.ToString() == "desc";
                var columnValue = Field(entry, "column");

                if (measure.Operation == AggregateOperationType.Count && !measure.Distinct)
                {
                    if (columnValue is not null)
                        throw new BifrostExecutionError(
                            $"orderBy measure 'count' takes no column on aggregate of '{_table.GraphQlName}'.");
                    result.Add(new AggregateOrder(AggregateOperationType.Count, null, false, descending));
                    continue;
                }

                var column = ColumnOf(columnValue, $"orderBy {measure.Name}");
                if (!measure.Distinct && !numeric.Contains(column.GraphQlName))
                    throw new BifrostExecutionError(
                        $"orderBy measure '{measure.Name}' needs a numeric column; '{column.GraphQlName}' is not one on aggregate of '{_table.GraphQlName}'.");
                result.Add(new AggregateOrder(measure.Operation, column, measure.Distinct, descending));
            }
            return result;
        }

        /// <summary>
        /// The visible column a schema-derived column-enum member names. Every member maps to
        /// a real column, so a miss is a schema/client bug and fails fast before SQL.
        /// </summary>
        private ColumnDto ColumnOf(object? member, string argument)
        {
            var graphQlName = member?.ToString()
                ?? throw new BifrostExecutionError($"{argument} on aggregate of '{_table.GraphQlName}' needs a column.");
            if (!_table.GraphQlLookup.TryGetValue(graphQlName, out var column) || !AggregateSurface.IsVisible(column))
                throw new BifrostExecutionError($"Unknown {argument} column '{graphQlName}' on aggregate of '{_table.GraphQlName}'.");
            return column;
        }

        /// <summary>
        /// Builds the value projections: for every selected op group (<c>_sum</c>, …)
        /// one aggregate over each of THAT op group's selected sub-fields. Columns
        /// the client did not select contribute nothing, so the SQL stays as narrow
        /// as the request and the column read guard never sees (or denies on) an
        /// unselected column — a policy-read-denied sibling must not block
        /// <c>_sum { amount }</c>.
        /// </summary>
        private IReadOnlyList<AggregateValueColumn> ResolveValueColumns(IResolveFieldContext context, ITypeMapper typeMapper)
        {
            var selected = SelectionWalk.SelectedFieldNodes(context);
            var numericByName = AggregateSurface.NumericColumns(_table, typeMapper)
                .ToDictionary(c => c.GraphQlName, StringComparer.Ordinal);
            var result = new List<AggregateValueColumn>();
            foreach (var (opGroup, operation) in AggregateSurface.ValueOps)
            {
                if (!selected.TryGetValue(opGroup, out var opFields))
                    continue;
                foreach (var columnName in SelectionWalk.SelectedSubFieldNames(context, opFields))
                {
                    if (!numericByName.TryGetValue(columnName, out var column))
                        throw new BifrostExecutionError($"Unknown aggregate column '{columnName}' under '{opGroup}' on aggregate of '{_table.GraphQlName}'.");
                    result.Add(new AggregateValueColumn(operation, column, opGroup, AggregateSurface.ValueAlias(opGroup, column.GraphQlName)));
                }
            }

            // _countDistinct { col }: COUNT(DISTINCT col) over any groupable column, read
            // back like the value op groups (and guarded like them: it is a ValueColumn).
            if (selected.TryGetValue(AggregateSurface.CountDistinctField, out var distinctFields))
            {
                var groupableByName = AggregateSurface.GroupableColumns(_table)
                    .ToDictionary(c => c.GraphQlName, StringComparer.Ordinal);
                foreach (var columnName in SelectionWalk.SelectedSubFieldNames(context, distinctFields))
                {
                    if (!groupableByName.TryGetValue(columnName, out var column))
                        throw new BifrostExecutionError($"Unknown aggregate column '{columnName}' under '{AggregateSurface.CountDistinctField}' on aggregate of '{_table.GraphQlName}'.");
                    result.Add(new AggregateValueColumn(AggregateOperationType.Count, column, AggregateSurface.CountDistinctField,
                        AggregateSurface.ValueAlias(AggregateSurface.CountDistinctField, column.GraphQlName), Distinct: true));
                }
            }
            return result;
        }

        /// <summary>One field of an input-object argument entry, or null when it was not given.</summary>
        private static object? Field(IDictionary<string, object?> entry, string name)
            => entry.TryGetValue(name, out var value) ? value : null;
    }
}
