using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.QueryModel
{
    public interface IQueryField
    {
        string? Alias { get; init; }
        string Name { get; init; }
        object? Value { get; set; }
        List<IQueryField> Fields { get; init; }
        List<QueryArgument> Arguments { get; init; }
        List<string> Fragments { get; init; }
        string ToString();
        /// <param name="parentTable">The already-resolved table of the enclosing node, or
        /// null for a root field. A link field resolves against it, never by name.</param>
        GqlObjectQuery ToSqlData(IDbModel model, IDbTable? parentTable = null, string basePath = "");
        TableJoin ToJoin(IDbModel model, GqlObjectQuery parent);
        FieldType Type { get; }
        GqlObjectColumn ToScalarSql(IDbTable dbTable, IDbModel model);
        GqlAggregateColumn ToAggregateSql(IDbTable dbTable, IDbModel model);


    }

    public enum FieldType
    {
        Scalar,
        Join,
        Link,
        Aggregate,
        System,
    }

    public sealed class QueryField : IQueryField
    {
        public string? Alias { get; init; }
        public string Name { get; init; } = null!;
        public string RefName => Alias ?? Name;
        public object? Value { get; set; }
        public bool IncludeResult { get; set; }
        public List<IQueryField> Fields { get; init; } = new();
        public List<QueryArgument> Arguments { get; init; } = new();
        public List<string> Fragments { get; init; } = new();
        public override string ToString() => $"{Alias}:{Name}={Value}({Arguments.Count})/{Fields.Count}/{Fragments.Count}";

        public FieldType Type => this switch
        {
            { Fields: var fields, Name: var n } when fields.Any() && IsSpecialColumn(n) => FieldType.Join,
            { Fields: var fields, Name: var n } when fields.Any() && IsSpecialColumn(n) == false => FieldType.Link,
            { Name: "_agg" } => FieldType.Aggregate,
            { Name: var n } when n.StartsWith("__") => FieldType.System,
            _ => FieldType.Scalar,
        };

        public string GetUniqueName()
        {
            return Alias ?? Name;
        }

        public GqlObjectQuery ToSqlData(IDbModel model, IDbTable? parentTable = null, string basePath = "")
        {
            var path = string.IsNullOrWhiteSpace(basePath)
                switch
            { true => GetUniqueName(), false => basePath + "->" + GetUniqueName() };
            var dbTable = ResolveNodeTable(model, parentTable, out var linkKind);
            var rawSort = (IEnumerable<object?>?)Arguments.FirstOrDefault(a => a.Name == "sort")?.Value;
            var sort = rawSort?.Cast<string>()?.ToList() ?? new List<string>();

            // Nested multi-link collections now carry the same paged contract as
            // top-level queries: a `<child>_paged` wrapper with a `data` selection
            // plus `total/offset/limit`. Flagging IncludeResult here makes the
            // child node emit a per-parent total and routes its `data` sub-selection
            // through the same unwrapping the top-level query uses below.
            // Single-links keep their bare object shape; many-to-many keep arrays.
            if (linkKind is ResolvedLinkKind.Multi or ResolvedLinkKind.ManyToMany)
                IncludeResult = true;

            var dataFields = Fields.FirstOrDefault(f => f.Name == "data")?.Fields ?? new List<IQueryField>();
            var queryFields = (IncludeResult ? dataFields : Fields);
            var standardFields = queryFields.Where(f => f.Type != FieldType.System).ToList();
            FieldType TypeOf(IQueryField f) => TypeOn(f, dbTable, model);
            var queryType = GetQueryType(Name);
            if (queryType == QueryType.Aggregate)
            {
                var agg = Arguments.FirstOrDefault(a => a.Name == "operation")?.Value?.ToString() ?? throw new BifrostExecutionError("Aggregate query missing operation argument.");
                var aggType = (AggregateOperationType)Enum.Parse(typeof(AggregateOperationType), agg, true);
                var value = Arguments.FirstOrDefault(a => a.Name == "value")?.Value?.ToString() ?? throw new BifrostExecutionError("Aggregate query missing value argument.");
            }

            var result = new GqlObjectQuery
            {
                Alias = Alias,
                DbTable = dbTable,
                TableName = dbTable.DbName,
                SchemaName = dbTable.TableSchema,
                FieldName = NormalizeColumnName(Name),
                GraphQlName = dbTable.GraphQlName,
                Path = path,
                QueryType = queryType,
                IsFragment = false,
                IncludeResult = IncludeResult,
                TotalNotSelected = IncludeResult && Fields.All(f => f.Name != "total"),
                RowsWithoutColumns = IncludeResult && standardFields.Count == 0 && Fields.Any(f => f.Name == "data"),
                ScalarColumns = standardFields.Where(f => TypeOf(f) == FieldType.Scalar).Select(f => f.ToScalarSql(dbTable, model)).ToList(),
                AggregateColumns = standardFields.Where(f => TypeOf(f) == FieldType.Aggregate).Select(f => f.ToAggregateSql(dbTable, model)).ToList(),
                Sort = sort,
                Limit = (int?)Arguments.FirstOrDefault(a => a.Name == "limit")?.Value,
                Offset = (int?)Arguments.FirstOrDefault(a => a.Name == "offset")?.Value,
                Filter = BuildCombinedFilter(Arguments, dbTable),
                Links = standardFields
                            .Where((f) => TypeOf(f) == FieldType.Link)
                            .Select(f => f.ToSqlData(model, dbTable, path))
                            .ToList(),
            };
            result.Joins.AddRange(
                standardFields
                    .Where((f) => TypeOf(f) == FieldType.Join)
                    .Select(f => f.ToJoin(model, result))
                );
            // Capture module query arguments (e.g. _includeDeleted / _onlyDeleted)
            // off this field's arguments so they can be scoped into the user
            // context per node — nested join fields included, not just the root.
            result.ModuleQueryArguments =
                Modules.ModuleApiRegistry.CaptureQueryArguments(BuildArgumentLookup(Arguments), dbTable);
            if (parentTable == null)
                result.ConnectLinks(model);
            return result;
        }

        /// <summary>
        /// <see cref="Type"/> is model-free, so a field carrying a sub-selection always
        /// reads as a link. An object-typed provider computed column (<c>_can { update delete }</c>)
        /// carries one too, and is a scalar of <paramref name="table"/>: its value is
        /// produced by the provider after the read and its sub-selection is resolved by
        /// GraphQL on that object, never by a join. Without this, the sub-selection is
        /// taken for a linked table and the document fails with a table miss.
        /// </summary>
        private static FieldType TypeOn(IQueryField field, IDbTable table, IDbModel model)
        {
            var type = field.Type;
            if (type != FieldType.Link)
                return type;
            return ComputedColumnConfigCollector.Find(table, field.Name, model) is { Kind: ComputedColumnKind.Provider }
                ? FieldType.Scalar
                : type;
        }

        /// <summary>
        /// True when this ROOT field names a table row query — the only shape
        /// <see cref="ToSqlData"/> can build. Fail-closed: a field counts as a table query
        /// only when the model resolves its normalized name to a table, so an unrecognized
        /// root field is skipped by the SQL context rather than executed as one. Asks the
        /// same lookup <see cref="ResolveTable"/> later uses, so both agree on the table.
        /// </summary>
        public static bool IsTableRootField(IDbModel model, IQueryField field)
            => model.TryGetTableByFullGraphQlName(NormalizeColumnName(field.Name), out _);

        /// <summary>
        /// Resolves the table backing a query node via a positive lookup. A miss is a
        /// client-shape fault: it maps to the adapter-owned execution error with no
        /// identifier in its text (the throwing model lookup's message carries the
        /// caller-supplied name; finding M31, protocol-adapter-security invariant 3).
        /// </summary>
        private static IDbTable ResolveTable(IDbModel model, string tableName)
        {
            if (!model.TryGetTableByFullGraphQlName(tableName, out var table))
                throw BifrostErrorSink.LookupMiss(
                    "A requested field does not name a queryable table.",
                    $"Query-field table miss: '{tableName}'.",
                    nameof(QueryField));
            return table;
        }

        /// <summary>
        /// Resolves the table behind this node. A root field names a table. A link
        /// field names a relationship of <paramref name="parentTable"/>, the parent
        /// node's already-resolved table: its field name (<c>billing_address</c>,
        /// <c>categories_children</c>) is a link name, not a table name, so it is
        /// never looked up in the model. Which of several links to the same table
        /// was navigated is recovered by field name in ConnectLinks.
        /// <paramref name="linkKind"/> is <see cref="ResolvedLinkKind.None"/> for a root.
        /// </summary>
        private IDbTable ResolveNodeTable(IDbModel model, IDbTable? parentTable, out ResolvedLinkKind linkKind)
        {
            var fieldName = NormalizeColumnName(Name);
            if (parentTable == null)
            {
                linkKind = ResolvedLinkKind.None;
                return ResolveTable(model, fieldName);
            }

            var link = TableLinkResolver.TryResolveLink(parentTable, fieldName);
            linkKind = link.Kind;
            return link.TargetTable ?? throw BifrostErrorSink.LookupMiss(
                "A requested field does not name a queryable table.",
                $"Query-field link miss: '{fieldName}' on table '{parentTable.GraphQlName}'.",
                nameof(QueryField));
        }

        public TableJoin ToJoin(IDbModel model, GqlObjectQuery parent)
        {
            var onArg = Arguments.FirstOrDefault(a => a.Name == "on");

            if (onArg == null)
                throw new BifrostExecutionError("A join field is missing its 'on' argument.");

            var columns = (onArg.Value as IDictionary<string, object?>) ?? throw new BifrostExecutionError("A join 'on' argument must be an object mapping one column to an operator pair.");
            if (columns.Keys.Count != 1)
                throw new BifrostExecutionError("A join 'on' argument supports exactly one column per table.");
            var relation = columns.Values.First() as IDictionary<string, object?> ?? throw new BifrostExecutionError("A join 'on' value must be an object mapping an operator to a column.");
            if (relation.Keys.Count != 1)
                throw new BifrostExecutionError("A join 'on' value must name exactly one operator.");
            // The join vocabulary is equality only. The operator is spliced into the
            // ON clause via dialect.GetOperator, so an unvalidated client operator
            // would reach SQL text; anything outside _eq/_neq is a shape fault.
            var joinOperator = relation.Keys.First();
            if (joinOperator is not ("_eq" or "_neq"))
                throw new BifrostExecutionError("A join 'on' operator must be _eq or _neq.");
            var connected = ToSqlData(model);

            var fromGraphQlName = columns.Keys.First();
            var connectedGraphQlName = relation.Values?.First()?.ToString() ?? throw new BifrostExecutionError("A join 'on' value must name a column.");

            // The `on:` argument names columns by their GraphQL field names. Map them
            // to real DB column names so an explicit `_join_` works on tables whose
            // GraphQL names differ from DB names (a renamed column was previously
            // emitted verbatim as a DB identifier, producing an invalid-column error).
            // Fall back to the given name when it is not a mapped scalar (e.g. it is
            // already a DB name in a directly-constructed query).
            var fromDbColumn = parent.DbTable.GraphQlLookup.TryGetValue(fromGraphQlName, out var fromCol)
                ? fromCol.DbName : fromGraphQlName;
            var connectedDbColumn = connected.DbTable.GraphQlLookup.TryGetValue(connectedGraphQlName, out var connectedCol)
                ? connectedCol.DbName : connectedGraphQlName;

            return new TableJoin
            {
                Name = Name,
                Alias = Alias,
                FromTable = parent,
                ConnectedTable = connected,
                FromColumn = fromDbColumn,
                ConnectedColumn = connectedDbColumn,
                Operator = joinOperator,
                QueryType = GetQueryType(Name),
            };
        }

        public GqlObjectColumn ToScalarSql(IDbTable dbTable, IDbModel model)
        {
            var computed = ComputedColumnConfigCollector.Find(dbTable, Name, model);
            if (computed != null)
                return new GqlObjectColumn(computed, RefName);

            return new GqlObjectColumn(dbTable.GraphQlLookup[Name].DbName, RefName);
        }


        public GqlAggregateColumn ToAggregateSql(IDbTable dbTable, IDbModel model)
        {
            var agg = Arguments.FirstOrDefault(a => a.Name == "operation")?.Value?.ToString() ?? throw new BifrostExecutionError("Aggregate query missing operation argument.");
            var aggType = (AggregateOperationType)Enum.Parse(typeof(AggregateOperationType), agg, true);

            var links = new List<(LinkDirection direction, TableLinkDto link)>();
            var value = Arguments.FirstOrDefault(a => a.Name == "value")?.Value;
            var currentTable = dbTable;
            while (value is IDictionary<string, object?> objVal)
            {
                if (objVal.Keys.Count != 1)
                    throw new BifrostExecutionError("Aggregations only support one join per aggregation");
                var linkName = objVal.Keys.First();
                if (linkName == "column")
                {
                    value = objVal.Values.First();
                    continue;
                }

                // Aggregate paths walk single and multi links only; a many-to-many
                // hop has no aggregate correlation and is reported as unmatched.
                var resolved = TableLinkResolver.TryResolveLink(currentTable, linkName);
                switch (resolved.Kind)
                {
                    case ResolvedLinkKind.Single:
                        TableLinkResolver.RequireSingleColumnKey(resolved.Link!, linkName, "an _agg path");
                        links.Add((LinkDirection.ManyToOne, resolved.Link!));
                        break;
                    case ResolvedLinkKind.Multi:
                        TableLinkResolver.RequireSingleColumnKey(resolved.Link!, linkName, "an _agg path");
                        links.Add((LinkDirection.OneToMany, resolved.Link!));
                        break;
                    default:
                        throw new BifrostExecutionError($"Unable to find link {linkName} on table {currentTable.GraphQlName}");
                }
                currentTable = resolved.TargetTable!;

                value = objVal.Values.First();
            }
            var aggColumn = value?.ToString() ?? throw new BifrostExecutionError("Aggregate query value must be a column enum.");
            var column = currentTable.GraphQlLookup[aggColumn];

            return new GqlAggregateColumn(links, column.DbName, GetUniqueName(), aggType)
            {
                ResultScalar = AggregateSurface.RowAggregateScalar(aggType, model.TypeMapper.GetGraphQlType(column.EffectiveDataType)),
            };

        }

        public static void SyncFieldFragments(IQueryField queryField, IDictionary<string, IQueryField> fragmentList)
        {
            foreach (var fragmentField in queryField.Fragments.SelectMany(f => FragmentFields(f, fragmentList)))
            {
                queryField.Fields.Add(CopyField(fragmentField));
            }
            foreach (var subField in queryField.Fields)
            {
                SyncFieldFragments(subField, fragmentList);
            }
        }

        /// <summary>
        /// The fields fragment <paramref name="name"/> contributes where it is spread: its own
        /// fields, then those of every fragment it spreads directly in its body, transitively.
        /// </summary>
        public static IEnumerable<IQueryField> FragmentFields(string name, IDictionary<string, IQueryField> fragmentList)
        {
            var fragment = fragmentList[name];
            return fragment.Fields.Concat(fragment.Fragments.SelectMany(f => FragmentFields(f, fragmentList)));
        }

        /// <summary>
        /// GraphQL merges the fields of one selection set that share a response key (alias,
        /// else name) into one field whose selection is the union, recursively; validation
        /// has already refused same-key fields whose arguments differ. Without this merge a
        /// key reached twice (written twice, or once inline and once through a fragment) built
        /// two query nodes, the resolver bound the first, and a column selected only by a later
        /// occurrence was never read. Run after fragments are spliced in. Same-key fields with
        /// different arguments throw: merging them would drop one field's filter or window, and
        /// only a document that skipped validation can carry them.
        /// </summary>
        public static List<IQueryField> MergeSameResponseKey(IEnumerable<IQueryField> fields)
        {
            var merged = new List<QueryField>();
            var byResponseKey = new Dictionary<string, QueryField>(StringComparer.Ordinal);
            foreach (var field in fields)
            {
                var responseKey = field.Alias ?? field.Name;
                if (byResponseKey.TryGetValue(responseKey, out var first))
                {
                    if (!SameArguments(first.Arguments, field.Arguments))
                        throw new BifrostExecutionError("Two fields with one response key carry different arguments.");
                    first.Fields.AddRange(field.Fields);
                    continue;
                }
                var copy = new QueryField
                {
                    Name = field.Name,
                    Alias = field.Alias,
                    Value = field.Value,
                    IncludeResult = field is QueryField { IncludeResult: true },
                    Arguments = field.Arguments,
                    Fields = field.Fields.ToList(),
                    Fragments = field.Fragments,
                };
                byResponseKey.Add(responseKey, copy);
                merged.Add(copy);
            }
            foreach (var field in merged)
            {
                var children = MergeSameResponseKey(field.Fields);
                field.Fields.Clear();
                field.Fields.AddRange(children);
            }
            return merged.Cast<IQueryField>().ToList();
        }

        private static bool SameArguments(List<QueryArgument> left, List<QueryArgument> right)
        {
            if (left.Count != right.Count)
                return false;
            var rightByName = right.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal);
            return left.All(a => rightByName.TryGetValue(a.Name, out var value) && SameArgumentValue(a.Value, value));
        }

        private static bool SameArgumentValue(object? left, object? right) => (left, right) switch
        {
            (IDictionary<string, object?> l, IDictionary<string, object?> r) =>
                l.Count == r.Count && l.All(e => r.TryGetValue(e.Key, out var v) && SameArgumentValue(e.Value, v)),
            (string, _) or (_, string) => Equals(left, right),
            (System.Collections.IEnumerable l, System.Collections.IEnumerable r) =>
                l.Cast<object?>().SequenceEqual(r.Cast<object?>(), ArgumentValueComparer.Instance),
            _ => Equals(left, right),
        };

        private sealed class ArgumentValueComparer : IEqualityComparer<object?>
        {
            public static readonly ArgumentValueComparer Instance = new();
            public new bool Equals(object? x, object? y) => SameArgumentValue(x, y);
            public int GetHashCode(object? obj) => 0;
        }

        public static IQueryField CopyField(IQueryField queryField) => CopyField(queryField, includeResult: false);

        public static QueryField CopyField(IQueryField queryField, bool includeResult)
        {
            return new QueryField()
            {
                Name = queryField.Name,
                Alias = queryField.Alias,
                Value = queryField.Value,
                IncludeResult = includeResult,
                Arguments = queryField.Arguments,
                Fields = queryField.Fields.Select(f => CopyField(f)).ToList(),
                Fragments = queryField.Fragments,
            };
        }

        private static readonly (string, QueryType)[] ColumnTypeMap = new[]
        {
            ("_join_", QueryType.Join),
            ("_single_", QueryType.Single),
            ("_agg", QueryType.Aggregate),
        };

        private static string NormalizeColumnName(string name)
        {
            // Only strip a query-type marker when it is a *leading* prefix. A blanket
            // string Replace corrupted any name that merely contained the token —
            // e.g. `order_aggregates` became `orderregates` because "_agg" appears
            // mid-string. The markers are only meaningful at the start of the field.
            foreach (var (prefix, _) in ColumnTypeMap)
            {
                if (name.StartsWith(prefix, StringComparison.Ordinal))
                    return name.Substring(prefix.Length);
            }
            return name;
        }

        private static bool IsSpecialColumn(string name)
        {
            foreach (var (prefix, _) in ColumnTypeMap)
            {
                if (name.StartsWith(prefix))
                    return true;
            }
            return false;
        }

        private static QueryType GetQueryType(string name)
        {
            foreach (var (prefix, type) in ColumnTypeMap)
            {
                if (name.StartsWith(prefix))
                    return type;
            }
            return QueryType.Standard;
        }

        // Flattens this field's arguments into a name → value lookup for module
        // query-argument capture. Last write wins if a name repeats (it should not).
        private static IReadOnlyDictionary<string, object?> BuildArgumentLookup(List<QueryArgument> arguments)
        {
            var lookup = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var arg in arguments)
                lookup[arg.Name] = arg.Value;
            return lookup;
        }

        private static TableFilter? BuildCombinedFilter(List<QueryArgument> arguments, IDbTable dbTable)
        {
            var filterArg = arguments.FirstOrDefault(a => a is { Name: "filter", Value: not null });
            var pkArg = arguments.FirstOrDefault(a => a is { Name: "_primaryKey", Value: not null });

            TableFilter? filterResult = filterArg != null
                ? TableFilter.FromObject(filterArg.Value, dbTable)
                : null;

            TableFilter? pkResult = null;
            if (pkArg?.Value is IEnumerable<object?> pkValues)
            {
                pkResult = TableFilter.FromPrimaryKey(pkValues, dbTable.KeyColumns, dbTable);
            }

            if (filterResult != null && pkResult != null)
                return TableFilter.CombineAnd(filterResult, pkResult);

            return filterResult ?? pkResult;
        }
    }
}
