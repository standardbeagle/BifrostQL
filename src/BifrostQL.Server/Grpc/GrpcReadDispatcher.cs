using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Auth;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// Builds the programmatic read intent for a gRPC RPC and executes it THROUGH
    /// <see cref="IQueryIntentExecutor"/> — the same read seam every Bifrost adapter uses. There is
    /// no direct SQL, no <c>SqlExecutionManager</c>, and no GraphQL text here: the adapter hands a
    /// <see cref="GqlObjectQuery"/> tree to the executor and the transformer pipeline
    /// (tenant/soft-delete/policy row scope, column read guards) applies unconditionally.
    ///
    /// <para>The adapter builds NO predicate of its own beyond the positional primary key on a Get:
    /// List/Stream carry no WHERE at all, so tenant scope is ANDed on by the pipeline and an
    /// out-of-scope caller simply sees fewer/zero rows. A Get keys by ALL primary-key columns via
    /// <see cref="TableFilter.FromPrimaryKey"/> — never a first-column guess (composite-PK
    /// compliance).</para>
    /// </summary>
    internal static class GrpcReadDispatcher
    {
        /// <summary>Resolves a single row by its full primary key, or null when it is missing OR out of the caller's scope.</summary>
        public static async Task<IReadOnlyDictionary<string, object?>?> GetByKeyAsync(
            IQueryIntentExecutor executor,
            IDbTable table,
            IReadOnlyDictionary<string, object?> requestValues,
            IDictionary<string, object?> userContext,
            string? endpoint,
            CancellationToken cancellationToken)
        {
            var keyColumns = table.KeyColumns.ToList();
            var keyValues = KeyValues(table, requestValues, userContext);

            var query = BuildRowQuery(table, GrpcSchemaVisibility.ReadSelection(table, userContext));
            query.Filter = TableFilter.FromPrimaryKey(keyValues, keyColumns, table);
            query.Limit = 1;

            var result = await executor.ExecuteAsync(NewIntent(query, userContext, endpoint), cancellationToken);
            return result.Rows.Count > 0 ? result.Rows[0] : null;
        }

        /// <summary>
        /// The positional primary-key values of a request, in declared key-column order (composite-PK
        /// safe), for every RPC that addresses a row. A missing key field is an INVALID_ARGUMENT
        /// naming only the request field, never a column, table or SQL (invariant 3), and naming
        /// nothing when the caller may not see that column (invariant 4).
        /// </summary>
        internal static object?[] KeyValues(
            IDbTable table, IReadOnlyDictionary<string, object?> requestValues, IDictionary<string, object?> userContext)
        {
            var keyColumns = table.KeyColumns.ToList();
            var keyValues = new object?[keyColumns.Count];
            for (var i = 0; i < keyColumns.Count; i++)
            {
                if (!requestValues.TryGetValue(keyColumns[i].GraphQlName, out var value))
                    throw GrpcSchemaVisibility.VisibleReadColumns(table, userContext).Contains(keyColumns[i])
                        ? GrpcRequestException.InvalidField(
                            keyColumns[i].GraphQlName, "Required primary-key field is missing.")
                        : GrpcRequestException.InvalidArgument("A required primary-key field is missing.");
                keyValues[i] = value;
            }
            return keyValues;
        }

        /// <summary>
        /// Executes an ALREADY-COMPILED List/Stream query (built by
        /// <see cref="GrpcReadRequestCompiler"/> — the ONE compiler both RPCs share) through the read
        /// pipeline and returns its rows. The adapter never builds scope here: the compiled filter is
        /// AND-composed by the pipeline with tenant/soft-delete/policy, and the query's Limit bounds
        /// the row count so neither a unary List nor a server-streaming Stream is ever unbounded
        /// (invariant 6). The RPC's <see cref="CancellationToken"/> (deadline/cancel) threads straight
        /// into the executor.
        /// </summary>
        public static async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> RunAsync(
            IQueryIntentExecutor executor,
            GqlObjectQuery query,
            IDictionary<string, object?> userContext,
            string? endpoint,
            CancellationToken cancellationToken)
        {
            var result = await executor.ExecuteAsync(NewIntent(query, userContext, endpoint), cancellationToken);
            return result.Rows;
        }

        private static QueryIntent NewIntent(
            GqlObjectQuery query, IDictionary<string, object?> userContext, string? endpoint) => new()
            {
                Query = query,
                UserContext = UserContexts.Copy(userContext),
                Endpoint = endpoint,
            };

        /// <summary>
        /// The row query every gRPC read starts from (Get here, List/Stream in
        /// <see cref="GrpcReadRequestCompiler"/>): the table plus <paramref name="selection"/>,
        /// which is <see cref="GrpcSchemaVisibility.ReadSelection"/> — never the raw column list.
        /// </summary>
        internal static GqlObjectQuery BuildRowQuery(IDbTable table, IEnumerable<ColumnDto> selection)
        {
            var query = new GqlObjectQuery
            {
                DbTable = table,
                SchemaName = table.TableSchema,
                TableName = table.DbName,
                GraphQlName = table.GraphQlName,
                Path = table.GraphQlName,
            };
            foreach (var column in selection.OrderBy(c => c.OrdinalPosition))
                query.ScalarColumns.Add(new GqlObjectColumn(column.DbName));
            return query;
        }
    }
}
