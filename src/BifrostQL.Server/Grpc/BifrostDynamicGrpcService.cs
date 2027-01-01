using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using Grpc.Core;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// The per-call handler behind every dynamically-registered Get/List/Stream RPC. It is resolved
    /// from DI for each gRPC call; the concrete method (which table, which op, which row message) is
    /// bound by the closure <see cref="BifrostGrpcServiceMethodProvider"/> registers, so one handler
    /// class serves the whole generated surface without compiled stubs.
    ///
    /// <para>Every op class resolves identity through the SHARED <see cref="IBifrostAuthContextFactory"/>
    /// off the HTTP/2 request, executes reads through <see cref="IQueryIntentExecutor"/>, and funnels
    /// all faults through <see cref="GrpcStatusMapper"/>. A call with no valid identity is refused as
    /// UNAUTHENTICATED by <see cref="GrpcIdentityGate"/> before any intent is built.</para>
    /// </summary>
    internal sealed class BifrostDynamicGrpcService
    {
        /// <summary>
        /// Response trailer a <c>Stream</c> sets to <c>true</c> when it stopped at its page size (or
        /// the endpoint's max-query-rows ceiling) while more matching rows existed. A complete
        /// stream carries no such trailer.
        /// </summary>
        internal const string TruncatedTrailer = "bifrost-truncated";

        private readonly GrpcContractProvider _contracts;
        private readonly IQueryIntentExecutor _executor;
        private readonly IMutationIntentExecutor _mutations;
        private readonly IBifrostAuthContextFactory _authFactory;
        private readonly GrpcWireOptions _options;
        private readonly GrpcPageTokenKey _pageTokenKey;
        private readonly ILogger<BifrostDynamicGrpcService> _logger;

        public BifrostDynamicGrpcService(
            GrpcContractProvider contracts,
            IQueryIntentExecutor executor,
            IMutationIntentExecutor mutations,
            IBifrostAuthContextFactory authFactory,
            GrpcWireOptions options,
            GrpcPageTokenKey pageTokenKey,
            ILogger<BifrostDynamicGrpcService> logger)
        {
            _contracts = contracts ?? throw new ArgumentNullException(nameof(contracts));
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _mutations = mutations ?? throw new ArgumentNullException(nameof(mutations));
            _authFactory = authFactory ?? throw new ArgumentNullException(nameof(authFactory));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _pageTokenKey = pageTokenKey ?? throw new ArgumentNullException(nameof(pageTokenKey));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public Task<byte[]> GetAsync(
            IDbTable table, GrpcMessage requestMessage, GrpcMessage rowMessage,
            byte[] request, ServerCallContext context)
            => GrpcStatusMapper.GuardAsync(context, _logger, async () =>
            {
                var (userContext, live, _) = await ResolveReaderAsync(table, context);
                var values = GrpcMessageCodec.DecodeRequest(requestMessage, request);
                var row = await GrpcReadDispatcher.GetByKeyAsync(
                    _executor, live, values, userContext, _options.Endpoint, context.CancellationToken);

                // A missing row and an out-of-scope row are indistinguishable — no existence oracle.
                if (row is null)
                    throw new RpcException(new Status(StatusCode.NotFound, GrpcStatusMapper.RowNotFoundMessage));

                return GrpcMessageCodec.EncodeGetResponse(rowMessage, row);
            },
            // A row-addressed Get hides an authorization denial as NOT_FOUND so it is indistinguishable
            // from a missing row — see GrpcStatusMapper (criterion 3).
            denialIsNotFound: true);

        public Task<byte[]> ListAsync(
            IDbTable table, GrpcMessage requestMessage, GrpcMessage rowMessage, byte[] request, ServerCallContext context)
            => GrpcStatusMapper.GuardAsync(context, _logger, async () =>
            {
                var (userContext, live, model) = await ResolveReaderAsync(table, context);
                var compiled = Compile(model, live, requestMessage, request, userContext);
                var rows = await GrpcReadDispatcher.RunAsync(
                    _executor, compiled.Query, userContext, _options.Endpoint, context.CancellationToken);

                return GrpcMessageCodec.EncodeListResponse(
                    rowMessage, PageOf(rows, compiled.Window), NextPageToken(rows.Count, compiled));
            });

        public Task StreamAsync(
            IDbTable table, GrpcMessage requestMessage, GrpcMessage rowMessage, byte[] request,
            IServerStreamWriter<byte[]> responseStream, ServerCallContext context)
            => GrpcStatusMapper.GuardAsync(context, _logger, async () =>
            {
                var (userContext, live, model) = await ResolveReaderAsync(table, context);

                // Stream shares the SAME compiler as List, so the same filter/sort/page yields the same
                // ordered rows (criterion 4). The compiled query's Limit (page size, itself clamped to
                // MaxStreamRows and max-query-rows, plus the sentinel row) hard-bounds the stream, so a
                // full-table stream can never emit unbounded rows (invariant 6). WriteAsync provides
                // HTTP/2 flow-control backpressure.
                var compiled = Compile(model, live, requestMessage, request, userContext);
                var rows = await GrpcReadDispatcher.RunAsync(
                    _executor, compiled.Query, userContext, _options.Endpoint, context.CancellationToken);

                foreach (var row in PageOf(rows, compiled.Window))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    await responseStream.WriteAsync(GrpcMessageCodec.EncodeRow(rowMessage, row));
                }

                // A stream has no continuation, so a cut is reported explicitly rather than ending
                // like a complete answer (protocol-adapter-security: never truncate silently).
                if (compiled.Window.HasMore(rows.Count))
                    context.ResponseTrailers.Add(TruncatedTrailer, "true");
            });

        /// <summary>
        /// Insert/Update/Delete share this spine: resolve identity FIRST (fail-closed before any intent —
        /// an anonymous/invalid credential never reaches the executor), decode the request, route the
        /// write through <see cref="IMutationIntentExecutor"/>, and encode the uniform result. The
        /// method is only registered at all when writes are globally enabled AND the table is
        /// allow-listed, so a disabled or non-allow-listed surface builds ZERO intent by construction —
        /// this handler cannot even be reached (criterion 1/3). Faults funnel through
        /// <see cref="GrpcStatusMapper"/> exactly like reads, so a concurrency/validation/policy fault
        /// is sanitized (invariant 3) and a scoped-away write reports the same as an absent row.
        /// </summary>
        public Task<byte[]> InsertAsync(
            IDbTable table, GrpcMessage requestMessage, GrpcMessage responseMessage,
            byte[] request, ServerCallContext context)
            => WriteAsync(table, requestMessage, responseMessage, request, context, PolicyAction.Create, GrpcMutationDispatcher.InsertAsync);

        public Task<byte[]> UpdateAsync(
            IDbTable table, GrpcMessage requestMessage, GrpcMessage responseMessage,
            byte[] request, ServerCallContext context)
            => WriteAsync(table, requestMessage, responseMessage, request, context, PolicyAction.Update, GrpcMutationDispatcher.UpdateAsync);

        public Task<byte[]> DeleteAsync(
            IDbTable table, GrpcMessage requestMessage, GrpcMessage responseMessage,
            byte[] request, ServerCallContext context)
            => WriteAsync(table, requestMessage, responseMessage, request, context, PolicyAction.Delete, GrpcMutationDispatcher.DeleteAsync);

        private delegate Task<GrpcMutationOutcome> MutationOp(
            IMutationIntentExecutor executor, IDbTable table,
            IReadOnlyDictionary<string, object?> requestValues, IDictionary<string, object?> userContext,
            string? endpoint, string? operationId, CancellationToken cancellationToken);

        private Task<byte[]> WriteAsync(
            IDbTable table, GrpcMessage requestMessage, GrpcMessage responseMessage,
            byte[] request, ServerCallContext context, PolicyAction action, MutationOp op)
            => GrpcStatusMapper.GuardAsync(context, _logger, async () =>
            {
                // Identity first, as for a method that is not registered (GrpcListenerIsolation), so a
                // withdrawn opt-in answers every caller, anonymous included, like a missing method.
                var userContext = await ResolveIdentityAsync(context);
                var live = await ResolveWrittenTableAsync(table, action, userContext);
                var values = GrpcMessageCodec.DecodeRequest(requestMessage, request);
                var outcome = await op(
                    _mutations, live, values, userContext, _options.Endpoint,
                    GrpcOperationIdMetadata.Read(context), context.CancellationToken);
                return GrpcMessageCodec.EncodeMutationResponse(responseMessage, outcome);
            });

        /// <summary>
        /// The write methods were mapped for tables that carried <c>grpc-write: enabled</c> when the
        /// routes were mapped. The opt-in is re-read on every call from the live table (same schema and
        /// name) of both the endpoint's model and the caller's (<see cref="GrpcContractProvider.IsWritable"/>),
        /// so a schema reload that withdraws it, a removed table, or a profile without it closes
        /// Insert/Update/Delete, answering like a method that was never registered. The
        /// pipeline then runs on the table of the caller's own model, as reads do; a table that
        /// model does not have, or that is closed to the caller, answers the same way before the
        /// request is decoded (invariant 9). Which rows and columns the caller may write is the
        /// pipeline's decision (invariant 7).
        /// </summary>
        private async Task<IDbTable> ResolveWrittenTableAsync(
            IDbTable registered, PolicyAction action, IDictionary<string, object?> userContext)
        {
            var model = await _contracts.GetModelAsync(userContext);
            var endpointModel = await _contracts.GetModelAsync(userContext: null);
            return GrpcContractProvider.IsWritable(endpointModel, model, registered)
                && model.TryGetTableFromDbName(registered.TableSchema, registered.DbName, out var live)
                && SchemaReadVisibility.AddressableTables(new[] { live }, action, userContext).Count == 1
                ? live
                : throw UnimplementedMethod();
        }

        /// <summary>The answer the gRPC host gives a method that is not registered at all.</summary>
        private static RpcException UnimplementedMethod()
            => new(new Status(StatusCode.Unimplemented, GrpcStatusMapper.UnimplementedMethodMessage));

        /// <summary>
        /// Compiles a decoded List/Stream request into a programmatic read through the ONE shared
        /// <see cref="GrpcReadRequestCompiler"/>. Field/sort names are validated against the caller's
        /// identity-VISIBLE columns (a hidden column is rejected, not an oracle — invariant 4); every
        /// depth/count/size cap is enforced before the query is built (invariant 6). Both the default
        /// and maximum page size are the endpoint's own bounds, so a caller can never widen the cap and
        /// a Stream stays bounded by MaxStreamRows.
        /// </summary>
        private GrpcCompiledRead Compile(
            IDbModel model, IDbTable table, GrpcMessage requestMessage, byte[] request,
            IDictionary<string, object?> userContext)
        {
            var values = GrpcMessageCodec.DecodeRequest(requestMessage, request);
            var visibleColumns = GrpcSchemaVisibility.VisibleReadColumns(table, userContext);
            return GrpcReadRequestCompiler.Compile(
                model, table, visibleColumns, values,
                defaultPageSize: _options.ListPageSize,
                maxPageSize: _options.MaxStreamRows,
                identity: userContext,
                tokenSecret: _pageTokenKey.Secret,
                now: DateTimeOffset.UtcNow,
                ttl: _pageTokenKey.Ttl);
        }

        /// <summary>The rows a List page or a Stream returns: at most the window's page, sentinel dropped.</summary>
        private static IReadOnlyList<IReadOnlyDictionary<string, object?>> PageOf(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, RowProbeWindow window)
            => window.HasMore(rows.Count) ? rows.Take(window.Page).ToList() : rows;

        /// <summary>
        /// Mints the next-page cursor ONLY when the sentinel row came back (more rows exist); a page
        /// that ends exactly at the last row carries no token, so a client never pays a round trip
        /// for an empty final page. The offset advances by the window's page, which the
        /// max-query-rows ceiling may have narrowed below the requested size, so no row is skipped.
        /// An empty page (a ceiling of 1) never advances, so it carries no token either. The token
        /// encodes POSITION only, bound to this table/query/identity — a forged or replayed token
        /// still re-runs through the live pipeline, so it can at most reposition within the caller's
        /// own visible rows (criterion 3).
        /// </summary>
        private string? NextPageToken(int rowCount, GrpcCompiledRead compiled)
            => compiled.Window.HasMore(rowCount) && compiled.Window.Page > 0
                ? GrpcPageCursor.Issue(
                    compiled.Offset + compiled.Window.Page, DateTimeOffset.UtcNow, compiled.Binding, _pageTokenKey.Secret)
                : null;

        /// <summary>
        /// Resolves the caller through <see cref="GrpcIdentityGate"/> — the ONE identity gate every
        /// op class on this port shares, reflection included, so no surface can drift onto a weaker
        /// check (protocol-adapter-security invariants 4, 9, 10).
        /// </summary>
        private Task<IDictionary<string, object?>> ResolveIdentityAsync(ServerCallContext context)
            => GrpcIdentityGate.ResolveIdentityAsync(context, _authFactory, _logger);

        /// <summary>
        /// <see cref="ResolveIdentityAsync"/> for a read RPC, refusing a table the caller may not read
        /// with the status the gRPC host gives a method that is not registered at all, before the
        /// request is decoded. A missing table has no method, so a denied table must answer the
        /// same way or Get/List/Stream become an existence oracle (invariant 9). Writes resolve
        /// through <see cref="ResolveWrittenTableAsync"/>, which also admits a table the caller may
        /// write but not read (invariant 7).
        /// <para>The table the method was registered for comes from the model loaded when the routes
        /// were mapped, and the contract stays fixed until a restart. Its metadata does not: the read
        /// runs on the endpoint's live table (same schema and name), so a schema reload that tightens
        /// policy, tenant or soft-delete metadata applies to the next gRPC call, as it does on every
        /// other front door. A table the reload removed answers like a method that does not exist.</para>
        /// </summary>
        private async Task<(IDictionary<string, object?> UserContext, IDbTable Table, IDbModel Model)> ResolveReaderAsync(
            IDbTable registered, ServerCallContext context)
        {
            var userContext = await ResolveIdentityAsync(context);
            var model = await _contracts.GetModelAsync(userContext);
            if (GrpcContractProvider.FindReadable(model, registered, userContext) is not { } readable)
                throw UnimplementedMethod();
            return (userContext, readable.Table, model);
        }
    }
}
