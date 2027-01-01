using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using Google.Protobuf.Reflection;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// What a mapped table method does, attached to its endpoint: the table it was mapped for and the
    /// action it needs (<see cref="PolicyAction.Read"/> for Get, List and Stream).
    /// </summary>
    internal sealed record GrpcTableRpc(IDbTable Mapped, PolicyAction Action);

    /// <summary>
    /// One admitted call of a table method: the caller, the caller's live model and the table in it.
    /// Set as a request feature by <see cref="GrpcListenerIsolation"/>, read by
    /// <see cref="BifrostDynamicGrpcService"/>.
    /// </summary>
    internal sealed record GrpcTableCall(IDictionary<string, object?> UserContext, IDbTable Table, IDbModel Model);

    /// <summary>
    /// Resolves — once — the contract the runtime gRPC front door dispatches against, and answers
    /// what of it one caller may use now. The data RPCs and server reflection both take the
    /// caller's model and tables from here, so what reflection describes is what the calls serve.
    ///
    /// <para><b>Full contract vs. reflection projection.</b> <see cref="EnsureBuiltAsync"/> reconciles the
    /// configured manifest against the WHOLE model (<see cref="GrpcSchemaVisibility.ProjectAll"/>) to
    /// pin every column's number and to enumerate the Get/List/Stream routes. The contract stays fixed
    /// until a restart; the rules it is used under do not. <see cref="DescribeAsync"/> answers the part
    /// of it the caller's live model (<see cref="GetModelAsync"/>) still serves, under the same
    /// numbers, so a table or column a reload adds is described after a restart. The build is
    /// also the fail-fast descriptor gate: a PK-less table throws <see cref="GrpcSchemaException"/>
    /// here at startup, aborting host start.</para>
    /// </summary>
    internal sealed class GrpcContractProvider
    {
        private readonly IQueryIntentExecutor _executor;
        private readonly GrpcWireOptions _options;
        // The answers reflection has given, per caller model: a reload replaces the model and drops them.
        private readonly ConditionalWeakTable<IDbModel, ConcurrentDictionary<string, FileDescriptorSet>> _described = new();
        private Task<Built>? _build;
        private volatile Built? _built;

        public GrpcContractProvider(IQueryIntentExecutor executor, GrpcWireOptions options)
        {
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        /// <summary>
        /// How many different answers are kept for one model. Callers of one model differ by what
        /// their roles let them see, so there are few; one more than this starts the collection over.
        /// </summary>
        internal const int MaxDescribedPerModel = 8;

        private sealed record Built(IDbModel Model, GrpcFieldNumberManifest FullManifest, GrpcContract FullContract);

        /// <summary>
        /// Resolves the endpoint model, reconciles the full manifest, and builds the full dispatch
        /// contract. Idempotent: every caller awaits the one shared build. Throws
        /// <see cref="GrpcSchemaException"/> on any schema fault (e.g. a table with no primary key),
        /// so startup fails fast rather than serving a broken contract. A faulted or canceled build
        /// is not kept: the next caller starts a fresh one, so a model load that failed while the
        /// database was down is retried. The token abandons only this caller's wait, never the
        /// shared build.
        /// </summary>
        public Task EnsureBuiltAsync(CancellationToken cancellationToken)
            => CurrentBuild().WaitAsync(cancellationToken);

        /// <summary>
        /// The shared build, starting one when none exists or the last one faulted or was canceled.
        /// Lock-free: a candidate build is created unstarted and published by compare-exchange, and
        /// only the caller whose candidate won starts it, so concurrent callers share one build.
        /// </summary>
        private Task<Built> CurrentBuild()
        {
            while (true)
            {
                var current = Volatile.Read(ref _build);
                if (current is { IsFaulted: false, IsCanceled: false })
                    return current;

                var start = new Task<Task<Built>>(BuildAsync);
                var candidate = start.Unwrap();
                if (ReferenceEquals(Interlocked.CompareExchange(ref _build, candidate, current), current))
                {
                    start.RunSynchronously();
                    return candidate;
                }
            }
        }

        private async Task<Built> BuildAsync()
        {
            var model = await GetModelAsync(userContext: null);
            var fullVisible = GrpcSchemaVisibility.ProjectAll(model);
            var fullManifest = _options.Manifest.Reconcile(fullVisible);
            // Include the write RPCs (for allow-listed tables) in the full dispatch contract only
            // when writes are globally enabled — otherwise the mutation surface is absent entirely.
            var fullContract = GrpcSchemaGenerator.BuildContract(fullVisible, fullManifest, _options.EnableWrites);
            var built = new Built(model, fullManifest, fullContract);
            _built = built;
            return built;
        }

        /// <summary>
        /// The built contract. <c>MapBifrostGrpcAsync</c> awaits the build before gRPC asks for the
        /// method set, so every reader runs after it. Reaching here first is a host wiring defect,
        /// reported as one rather than covered by a blocking model load.
        /// </summary>
        private Built RequireBuilt() => _built ?? throw new InvalidOperationException(
            "The gRPC contract has not been built. Map the gRPC routes with "
            + "'await app.MapBifrostGrpcAsync()', which loads the model before mapping.");

        public IDbModel Model => RequireBuilt().Model;

        /// <summary>The full dispatch contract (all tables/columns), keyed by field numbers the whole surface shares.</summary>
        public GrpcContract FullContract => RequireBuilt().FullContract;

        /// <summary>The service name every generated RPC lives under (e.g. <c>bifrostql.BifrostQuery</c>).</summary>
        public string ServiceFullName => $"{GrpcSchemaGenerator.Package}.{GrpcSchemaGenerator.ServiceName}";

        /// <summary>
        /// The model a caller's requests run on now: the endpoint's live model under the caller's
        /// profile, or the endpoint's own model for a null <paramref name="userContext"/>.
        /// </summary>
        public Task<IDbModel> GetModelAsync(IDictionary<string, object?>? userContext)
            => userContext is null
                ? _executor.GetModelAsync(_options.Endpoint)
                : _executor.GetModelAsync(_options.Endpoint, userContext);

        /// <summary>
        /// The call a caller makes of a mapped table method, or null when the method is not available
        /// to them: it then answers like a method that was never mapped (invariant 9).
        /// <para>The method set comes from the model loaded when the routes were mapped and stays fixed
        /// until a restart. The rules do not: they are read on every call from the live table (same
        /// schema and name), so a schema reload that removes the table, tightens its policy or
        /// withdraws <c>grpc-write</c> applies to the next call. A read needs a table the caller may
        /// read. A write needs the opt-in of both the endpoint's model and the caller's
        /// (<see cref="IsWritable"/>) and a policy that allows the caller that write. Which rows and
        /// columns the call reaches is the pipeline's decision (invariant 7).</para>
        /// </summary>
        public async Task<GrpcTableCall?> ResolveCallAsync(GrpcTableRpc rpc, IDictionary<string, object?> userContext)
        {
            var model = await GetModelAsync(userContext);
            if (rpc.Action == PolicyAction.Read)
                return FindReadable(model, rpc.Mapped, userContext) is { } readable
                    ? new GrpcTableCall(userContext, readable.Table, model)
                    : null;

            var endpointModel = await GetModelAsync(userContext: null);
            return IsWritable(endpointModel, model, rpc.Mapped)
                && model.TryGetTableFromDbName(rpc.Mapped.TableSchema, rpc.Mapped.DbName, out var live)
                && SchemaReadVisibility.AddressableTables(new[] { live }, rpc.Action, userContext).Count == 1
                && SchemaReadVisibility.Allows(live, rpc.Action, userContext)
                    ? new GrpcTableCall(userContext, live, model)
                    : null;
        }

        /// <summary>
        /// What the caller may read of a <paramref name="mapped"/> table in
        /// <paramref name="callerModel"/>, or null when that model does not have it or the caller
        /// may not read it.
        /// </summary>
        public static VisibleTable? FindReadable(
            IDbModel callerModel, IDbTable mapped, IDictionary<string, object?> userContext)
            => callerModel.TryGetTableFromDbName(mapped.TableSchema, mapped.DbName, out var live)
                ? SchemaReadVisibility.ProjectTable(live, userContext)
                : null;

        /// <summary>
        /// Whether a <paramref name="mapped"/> table takes writes from the caller now: both the
        /// endpoint's own live model and the caller's model opt it in. A profile can therefore
        /// close the write RPCs for its callers and never open them.
        /// </summary>
        public static bool IsWritable(IDbModel endpointModel, IDbModel callerModel, IDbTable mapped)
            => OptsIn(endpointModel, mapped) && OptsIn(callerModel, mapped);

        private static bool OptsIn(IDbModel model, IDbTable mapped)
            => model.TryGetTableFromDbName(mapped.TableSchema, mapped.DbName, out var live)
                && GrpcSchemaGenerator.GrpcWriteEnabled(live);

        /// <summary>
        /// The part of the mapped contract the caller may use now. This is what reflection serves,
        /// so a table or column the caller's model withholds is absent from what they can discover
        /// (invariant 4), and every field described has the number and type the data RPCs use.
        /// <para>What the caller may use is worked out on every call; only the descriptors built from it
        /// are kept, under a key that holds all of it. The returned set is shared: do not change it.</para>
        /// </summary>
        public async Task<FileDescriptorSet> DescribeAsync(IDictionary<string, object?> userContext)
        {
            var built = RequireBuilt();
            var callerModel = await GetModelAsync(userContext);
            var endpointModel = await GetModelAsync(userContext: null);

            var visible = new List<VisibleTable>();
            var addressable = new HashSet<IDbTable>();
            var writable = new HashSet<IDbTable>();
            // One character per mapped table and, for a visible one, one per column, in the mapped
            // order, which is fixed until a restart.
            var key = new StringBuilder();
            foreach (var mapped in built.Model.Tables)
            {
                if (FindReadable(callerModel, mapped, userContext) is not { } readable)
                {
                    key.Append('-');
                    continue;
                }
                // By database name alone: a column's GraphQL name can be another column's database name.
                var readableNames = readable.Columns.Select(c => c.DbName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (KeyNames(mapped).SetEquals(KeyNames(readable.Table)))
                    addressable.Add(mapped);
                if (_options.EnableWrites && GrpcSchemaGenerator.GrpcWriteEnabled(mapped)
                    && IsWritable(endpointModel, callerModel, mapped))
                    writable.Add(mapped);
                key.Append((addressable.Contains(mapped), writable.Contains(mapped)) switch
                {
                    (false, false) => 'r', (true, false) => 'k', (false, true) => 'w', (true, true) => 'b',
                });
                foreach (var column in mapped.Columns)
                    key.Append(readableNames.Contains(column.DbName) ? '1' : '0');
                visible.Add(new VisibleTable(mapped, mapped.Columns.Where(c => readableNames.Contains(c.DbName)).ToList())
                {
                    TypeMapper = built.Model.TypeMapper,
                });
            }

            var described = _described.GetOrCreateValue(callerModel);
            var view = key.ToString();
            if (described.TryGetValue(view, out var known))
                return known;
            var set = GrpcDescriptorSetWriter.Build(GrpcSchemaGenerator.BuildContract(
                visible, built.FullManifest, writable.Contains, addressable.Contains));
            if (described.Count >= MaxDescribedPerModel)
                described.Clear();
            return described.GetOrAdd(view, set);
        }

        private static HashSet<string> KeyNames(IDbTable table)
            => table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.DbName).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
