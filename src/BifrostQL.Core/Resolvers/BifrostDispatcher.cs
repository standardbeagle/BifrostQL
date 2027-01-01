using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Observers;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using GraphQL;
using GraphQL.Resolvers;
using GraphQL.Types;
using GraphQL.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Universal resolver dispatcher that routes field resolution based on DbModel.
    /// Builds a resolver map from the model and attaches itself as the IFieldResolver
    /// on every field in the schema, delegating to the appropriate IBifrostResolver.
    ///
    /// Also serves as the entry point for protocol-agnostic IBifrostRequest processing.
    /// Any frontend can produce IBifrostRequest intents and convert them to GqlObjectQuery
    /// via <see cref="ToObjectQueries"/>, bypassing the GraphQL AST entirely.
    /// </summary>
    public sealed class BifrostDispatcher : IBifrostResolver, IFieldResolver
    {
        private readonly IDbModel _model;
        private readonly Dictionary<(string typeName, string fieldName), IBifrostResolver> _resolvers;

        private readonly IReadOnlyList<Operations.ExposedOperation> _operations;

        public BifrostDispatcher(IDbModel model)
            : this(model, Array.Empty<Operations.ExposedOperation>())
        {
        }

        internal BifrostDispatcher(IDbModel model, IReadOnlyList<Operations.ExposedOperation> operations)
        {
            _model = model;
            _operations = operations;
            _resolvers = BuildResolverMap(model, operations);
        }

        /// <summary>
        /// Converts protocol-agnostic request intents into GqlObjectQuery objects
        /// suitable for the SQL generation pipeline. This is the bridge between
        /// any IProtocolFrontend's parsed output and the existing SQL engine.
        ///
        /// When an IBifrostRequest has a pre-built Filter (e.g., from a non-GraphQL frontend),
        /// it is merged into the generated GqlObjectQuery's filter chain.
        /// </summary>
        public IReadOnlyList<GqlObjectQuery> ToObjectQueries(IReadOnlyList<IBifrostRequest> requests)
        {
            var queries = new List<GqlObjectQuery>(requests.Count);
            foreach (var request in requests)
            {
                var queryField = BifrostRequestAdapter.ToQueryField(request);
                var query = queryField.ToSqlData(_model);
                ApplyPreBuiltFilters(request, query);
                queries.Add(query);
            }
            return queries;
        }

        /// <summary>
        /// Applies pre-built filters from IBifrostRequest to the generated GqlObjectQuery.
        /// This supports non-GraphQL frontends that construct TableFilter directly
        /// instead of passing filter dictionaries through Arguments.
        /// </summary>
        private static void ApplyPreBuiltFilters(IBifrostRequest request, GqlObjectQuery query)
        {
            if (request.Filter == null) return;

            if (query.Filter == null)
            {
                query.Filter = request.Filter;
            }
            else
            {
                query.Filter = new TableFilter
                {
                    And = new List<TableFilter> { query.Filter, request.Filter },
                    FilterType = FilterType.And,
                };
            }
        }

        public ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
        {
            return DbJoinFieldResolver.Instance.ResolveAsync(context);
        }

        async ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
        {
            var parentTypeName = context.ParentType.Name;
            var fieldName = context.FieldDefinition.Name;
            var isRoot = _resolvers.TryGetValue((parentTypeName, fieldName), out var resolver);
            // Every mutation root field is one write request (MutationIntentExecutor is the other
            // entry), so it is counted here, whatever it writes underneath.
            using var write = isRoot && parentTypeName == MutationTypeName ? StartWrite(context, resolver!) : null;

            try
            {
                var result = await DispatchAsync();
                write?.Succeeded();
                return result;
            }
            catch (BifrostExecutionError ex)
            {
                write?.Failed(ex);
                // The batch action index is the pipeline's, not the mapper's: a host mapper's
                // replacement error keeps it.
                throw BifrostGraphQlError.From(DatabaseErrorMapping.Apply(ex, context.RequestServices, _model, context.UserContext), ex.ActionIndex);
            }
            catch (Exception ex)
            {
                write?.Failed(ex);
                throw;
            }

            async ValueTask<object?> DispatchAsync()
            {
                if (isRoot)
                {
                    if (resolver is IFieldResolver fieldResolver)
                        return await fieldResolver.ResolveAsync(context);
                    return await resolver!.ResolveAsync(new BifrostFieldContextAdapter(context));
                }

                var value = await DbJoinFieldResolver.Instance.ResolveAsync(new BifrostFieldContextAdapter(context));
                return StringScalarValue.ForField(context.FieldDefinition.ResolvedType, value, () => ColumnDataType(parentTypeName, fieldName));
            }
        }

        private const string MutationTypeName = "databaseInput";

        private static EngineWriteMeasurement? StartWrite(IResolveFieldContext context, IBifrostResolver resolver)
            => EngineWriteMeasurement.Start(
                context.RequestServices?.GetService(typeof(EngineMetrics)) as EngineMetrics,
                ownsIntents: resolver is ApprovalDecisionResolver or DeferredUndoResolver or DeferredReviewResolver);

        /// <summary>The declared type of the column behind a row field, when the field is one.</summary>
        private string? ColumnDataType(string rowTypeName, string fieldName)
            => _model.TryGetTableByFullGraphQlName(rowTypeName, out var table)
                ? table.Columns.FirstOrDefault(c => string.Equals(c.GraphQlName, fieldName, StringComparison.Ordinal))?.EffectiveDataType
                : null;

        /// <summary>
        /// Wires this dispatcher as the resolver for all fields via the SchemaBuilder API.
        /// Must be called inside the Schema.For callback (before schema initialization).
        /// </summary>
        public void WireResolvers(SchemaBuilder builder)
        {
            const string queryType = "database";
            const string mutationType = "databaseInput";

            var query = builder.Types.For(queryType);
            var mut = builder.Types.For(mutationType);

            var historyTargets = Schema.HistorySurface.ResolveTargets(_model);
            var offersBatch = Modules.MutationFormsConfig.FromModel(_model).HasFlag(Modules.MutationForms.Batch);

            foreach (var table in _model.Tables)
            {
                // History targets are system tables: SchemaGenerator emits no root
                // query/mutation/aggregate/pivot field for them, so there is nothing
                // to wire. Their TYPE fields (columns, _agg) below ARE wired — the
                // `<table>History` trail fields resolve rows of that type.
                if (!historyTargets.Contains(table))
                {
                    query.FieldFor(table.GraphQlName).Resolver = this;
                    mut.FieldFor(table.GraphQlName).Resolver = this;
                    if (offersBatch)
                        mut.FieldFor($"{table.GraphQlName}_batch").Resolver = this;

                    WireAggregateResolvers(builder, table);
                    WirePivotResolver(builder, table);
                }

                var tableType = builder.Types.For(table.GraphQlName);
                tableType.FieldFor("_agg").Resolver = this;

                WireHistoryResolver(builder, table);

                foreach (var column in table.Columns)
                    tableType.FieldFor(column.GraphQlName).Resolver = this;

                foreach (var column in ComputedColumnConfigCollector.FromTable(table, _model))
                    tableType.FieldFor(column.Name).Resolver = this;

                foreach (var singleLink in table.SingleLinks)
                {
                    // Enum-FK single-links are not emitted to the schema (the FK
                    // column surfaces as the enum scalar instead), so there is no
                    // navigation field to wire — mirror TableSchemaGenerator via the
                    // shared EnumColumnMap.IsEnumLink predicate.
                    if (_model.EnumColumns != null
                        && _model.EnumColumns.IsEnumLink(table, singleLink.Value))
                        continue;
                    tableType.FieldFor(singleLink.Value.ParentFieldName).Resolver = this;
                }

                foreach (var multiLink in table.MultiLinks)
                    tableType.FieldFor(multiLink.Value.ChildFieldName).Resolver = this;

                foreach (var m2mLink in table.ManyToManyLinks)
                    tableType.FieldFor(m2mLink.Key).Resolver = this;

                // No dynamic-join resolvers: the schema generator emits neither
                // per-pair `_join_<table>`/`_single_<table>` fields nor the bare
                // `_join`/`_single` containers (the containers were removed in
                // M10 because their `on: [String!]` shape could never execute).
                // Only the FK/metadata relationship fields wired above are
                // navigable; a dynamic-join surface needs schema codegen and a
                // resolver wired here together.
            }

            query.FieldFor("_dbSchema").Resolver = this;
            query.FieldFor(CanCreateResolver.FieldName).Resolver = this;
            query.FieldFor("_grants").Resolver = this;
            query.FieldFor("_policyGrants").Resolver = this;
            query.FieldFor(Schema.SchemaGenerator.MaxQueryRowsFieldName).Resolver = this;

            if (SchemaGenerator.IsRawSqlEnabled(_model))
                query.FieldFor("_rawQuery").Resolver = this;

            if (SchemaGenerator.IsGenericTableEnabled(_model))
            {
                query.FieldFor("_table").Resolver = this;

                // Their sources are the plain result objects, not the row readers this dispatcher reads.
                var genericResultType = builder.Types.For("GenericTableResult");
                foreach (var fieldName in new[] { "tableName", "columns", "rows", "totalCount" })
                    genericResultType.FieldFor(fieldName).Resolver = NameFieldResolver.Instance;

                var genericColumnType = builder.Types.For("GenericColumnMetadata");
                foreach (var fieldName in new[] { "name", "dataType", "isNullable", "isPrimaryKey" })
                    genericColumnType.FieldFor(fieldName).Resolver = NameFieldResolver.Instance;
            }

            if (FileStorageSchemaExtensions.IsFileStorageEnabled(_model))
            {
                query.FieldFor("_fileDownload").Resolver = this;
                mut.FieldFor("_fileUpload").Resolver = this;
                mut.FieldFor("_fileUploadTarget").Resolver = this;
                mut.FieldFor("_fileDelete").Resolver = this;
            }

            if (_model.Tables.Any(table => ApprovalConfig.FromTable(table).RequiresApproval))
            {
                mut.FieldFor("approve").Resolver = this;
                mut.FieldFor("reject").Resolver = this;
            }

            if (_model.Tables.Any(table => DeferredConfig.FromTable(table).IsDeferrable))
                mut.FieldFor("undo").Resolver = this;

            if (SchemaGenerator.HasDeferredReviewQueue(_model))
            {
                query.FieldFor("deferredReviewQueue").Resolver = this;
                mut.FieldFor("approveDeferredChangeSet").Resolver = this;
                mut.FieldFor("rejectDeferredChangeSet").Resolver = this;
            }

            foreach (var operation in _operations)
            {
                var root = operation.Operation.Kind == Operations.BifrostOperationKind.Query ? query : mut;
                root.FieldFor(operation.Operation.Name).Resolver = this;
                foreach (var (typeName, fieldName) in Operations.OperationValueResolver.DeclaredObjectFields(operation.Operation))
                    builder.Types.For(typeName).FieldFor(fieldName).Resolver = Operations.OperationValueResolver.Instance;
            }
        }

        /// <summary>
        /// Wires the GROUP BY aggregate surface for one table: the root
        /// <c>&lt;table&gt;Aggregate</c> field to a dedicated
        /// <see cref="AggregateTableResolver"/>, and every field on the aggregate
        /// output types to the shared <see cref="AggregateFieldResolver"/>. These
        /// bypass the join dispatcher because their sources are plain aggregate-row
        /// objects, not the row/lookup readers <see cref="DbJoinFieldResolver"/> reads.
        /// The value op groups and the aggregate-values type exist only when the table
        /// has a numeric column — mirroring <see cref="TableSchemaGenerator"/>.
        /// </summary>
        private void WireAggregateResolvers(SchemaBuilder builder, IDbTable table)
        {
            const string queryType = "database";
            builder.Types.For(queryType).FieldFor(AggregateSurface.AggregateFieldName(table)).Resolver =
                new AggregateTableResolver(table);

            var rowType = builder.Types.For(AggregateSurface.AggregateRowTypeName(table));
            var groupRowResolver = AggregateFieldResolver.ForGroupRow(table);
            foreach (var column in AggregateSurface.GroupableColumns(table))
                rowType.FieldFor(column.GraphQlName).Resolver = groupRowResolver;
            rowType.FieldFor(AggregateSurface.CountField).Resolver = AggregateFieldResolver.Instance;

            var groupable = AggregateSurface.GroupableColumns(table).ToList();
            if (groupable.Count > 0)
            {
                rowType.FieldFor(AggregateSurface.CountDistinctField).Resolver = AggregateFieldResolver.Instance;
                var distinctType = builder.Types.For(AggregateSurface.CountDistinctTypeName(table));
                foreach (var column in groupable)
                    distinctType.FieldFor(column.GraphQlName).Resolver = AggregateFieldResolver.Instance;
            }

            var numericColumns = AggregateSurface.NumericColumns(table, _model.TypeMapper).ToList();
            if (numericColumns.Count == 0)
                return;

            foreach (var (opGroup, _) in AggregateSurface.ValueOps)
                rowType.FieldFor(opGroup).Resolver = AggregateFieldResolver.Instance;

            var fieldsType = builder.Types.For(AggregateSurface.AggregateFieldsTypeName(table));
            foreach (var column in numericColumns)
                fieldsType.FieldFor(column.GraphQlName).Resolver = AggregateFieldResolver.Instance;
        }

        /// <summary>
        /// Wires the PIVOT surface for one table: the root <c>&lt;table&gt;Pivot</c>
        /// field to a dedicated <see cref="PivotTableResolver"/>. The field returns the
        /// JSON scalar (dynamic pivot columns), so there are no per-field output-type
        /// resolvers to wire — the scalar serializes the resolver's payload directly.
        /// </summary>
        private void WirePivotResolver(SchemaBuilder builder, IDbTable table)
        {
            const string queryType = "database";
            builder.Types.For(queryType).FieldFor(Schema.PivotSurface.PivotFieldName(table)).Resolver =
                new PivotTableResolver(table);
        }

        /// <summary>
        /// Wires the trail read surface for one table: the root
        /// <c>&lt;table&gt;History</c> field to a dedicated <see cref="HistoryTableResolver"/>.
        /// Wired ONLY when <see cref="Schema.HistorySurface.ResolveReadTarget"/> resolves —
        /// the identical condition <see cref="Schema.TableSchemaGenerator"/> emits the
        /// field under, so the SDL and the wiring cannot drift. The target's row/paged
        /// types need no extra wiring: the history table is an ordinary published table
        /// whose type fields are already dispatched above.
        /// </summary>
        private void WireHistoryResolver(SchemaBuilder builder, IDbTable table)
        {
            var target = Schema.HistorySurface.ResolveReadTarget(_model, table);
            if (target is null)
                return;

            const string queryType = "database";
            builder.Types.For(queryType).FieldFor(Schema.HistorySurface.HistoryFieldName(table)).Resolver =
                new HistoryTableResolver(table, target);
        }

        private sealed class DeferredUndoResolver : IBifrostResolver
        {
            public async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
            {
                var request = new BifrostContextAdapter(context);
                var mutations = context.RequestServices?.GetService<IMutationIntentExecutor>()
                    ?? throw new BifrostExecutionError("Deferred undo requires the mutation intent executor.");
                return await new DeferredUndoEngine(request.Model, request.ConnFactory, mutations, endpoint: request.Endpoint).UndoAsync(
                    context.GetArgument<long>("changeSetId"), request.UserContext, context.CancellationToken);
            }
        }

        private sealed class DeferredReviewResolver : IBifrostResolver
        {
            public async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
            {
                var request = new BifrostContextAdapter(context);
                var mutations = context.RequestServices?.GetService<IMutationIntentExecutor>()
                    ?? throw new BifrostExecutionError("Deferred review requires the mutation intent executor.");
                var identity = PolicyIdentity.FromUserContext(request.UserContext,
                    Modules.TenantFilterTransformer.ResolveTenantContextKey(request.Model));
                var queue = new DeferredReviewQueue(request.Model, request.ConnFactory, mutations, new PolicyEvaluator(),
                    endpoint: request.Endpoint,
                    logger: context.RequestServices?.GetService<ILogger<DeferredReviewQueue>>());
                var id = context.FieldName == "deferredReviewQueue"
                    ? 0
                    : context.GetArgument<long>("changeSetId");

                return context.FieldName switch
                {
                    "deferredReviewQueue" => await queue.ListAsync(identity, context.CancellationToken),
                    "approveDeferredChangeSet" => await queue.ApproveAsync(id, identity, context.CancellationToken),
                    _ => await queue.RejectAsync(id, identity, context.CancellationToken),
                };
            }
        }

        private sealed class ApprovalDecisionResolver : IBifrostResolver
        {
            public async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
            {
                var request = new BifrostContextAdapter(context);
                var mutations = context.RequestServices?.GetService<IMutationIntentExecutor>()
                    ?? throw new BifrostExecutionError("Approval decisions require the mutation intent executor.");
                var service = new ApprovalDecisionService(request.Model, request.ConnFactory, mutations, endpoint: request.Endpoint)
                {
                    Reader = context.RequestServices?.GetService<IQueryIntentExecutor>(),
                };
                var id = context.GetArgument<long>("pendingChangeId");

                if (string.Equals(context.FieldName, "approve", StringComparison.Ordinal))
                    await service.ApproveAsync(id, request.UserContext, context.CancellationToken);
                else
                    await service.RejectAsync(id, context.GetArgument<string>("reason") ?? string.Empty,
                        request.UserContext, context.CancellationToken);
                return true;
            }
        }

        private static Dictionary<(string typeName, string fieldName), IBifrostResolver> BuildResolverMap(
            IDbModel model, IReadOnlyList<Operations.ExposedOperation> operations)
        {
            var map = new Dictionary<(string, string), IBifrostResolver>();

            const string queryType = "database";
            const string mutationType = "databaseInput";

            // One instance for every field that stores or reads a file, so all of them resolve a
            // column to the same bucket.
            var fileStorageService = new Storage.FileStorageService();
            var historyTargets = Schema.HistorySurface.ResolveTargets(model);
            foreach (var table in model.Tables)
            {
                // No root fields exist for history targets (system tables), so no
                // root resolvers either — mirroring SchemaGenerator/WireResolvers.
                if (historyTargets.Contains(table))
                    continue;
                map[(queryType, table.GraphQlName)] = new DbTableResolver(table);
                map[(mutationType, table.GraphQlName)] = new DbTableMutateResolver(table, fileStorageService);
                map[(mutationType, $"{table.GraphQlName}_batch")] = new DbTableBatchResolver(table);
            }

            map[(queryType, "_dbSchema")] = new MetaSchemaResolver(model);
            map[(queryType, CanCreateResolver.FieldName)] = new CanCreateResolver(model);
            map[(queryType, "_grants")] = new CallerGrantsResolver();
            map[(queryType, "_policyGrants")] = new PolicyGrantCatalogueResolver(model);
            map[(queryType, Schema.SchemaGenerator.MaxQueryRowsFieldName)] = new MaxQueryRowsResolver(model);

            if (SchemaGenerator.IsRawSqlEnabled(model))
                map[(queryType, "_rawQuery")] = new RawSqlQueryResolver(model);

            if (SchemaGenerator.IsGenericTableEnabled(model))
            {
                var config = GenericTableConfig.FromModel(model);
                map[(queryType, "_table")] = new GenericTableQueryResolver(model, config);
            }

            if (FileStorageSchemaExtensions.IsFileStorageEnabled(model))
            {
                map[(queryType, "_fileDownload")] = new FileDownloadResolver(fileStorageService);
                map[(mutationType, "_fileUpload")] = new FileUploadResolver(fileStorageService);
                map[(mutationType, "_fileUploadTarget")] = new FileUploadTargetResolver(fileStorageService);
                map[(mutationType, "_fileDelete")] = new FileDeleteResolver(fileStorageService);
            }

            if (model.Tables.Any(table => ApprovalConfig.FromTable(table).RequiresApproval))
            {
                map[(mutationType, "approve")] = new ApprovalDecisionResolver();
                map[(mutationType, "reject")] = new ApprovalDecisionResolver();
            }

            if (model.Tables.Any(table => DeferredConfig.FromTable(table).IsDeferrable))
                map[(mutationType, "undo")] = new DeferredUndoResolver();

            if (SchemaGenerator.HasDeferredReviewQueue(model))
            {
                var review = new DeferredReviewResolver();
                map[(queryType, "deferredReviewQueue")] = review;
                map[(mutationType, "approveDeferredChangeSet")] = review;
                map[(mutationType, "rejectDeferredChangeSet")] = review;
            }

            foreach (var operation in operations)
            {
                var rootType = operation.Operation.Kind == Operations.BifrostOperationKind.Query ? queryType : mutationType;
                // A name a generated root field already uses would silently replace that
                // field's resolver; refuse it at schema build instead.
                if (!map.TryAdd((rootType, operation.Operation.Name), new Operations.OperationResolver(operation)))
                    throw new InvalidOperationException(
                        $"Server operation '{operation.Operation.Name}' has the name of a generated {rootType} field.");
            }

            return map;
        }
    }
}
