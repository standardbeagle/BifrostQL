using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Modules.StateAudit;
using BifrostQL.Core.QueryModel;
using BifrostQL.Model;
using GraphQL;
using GraphQL.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using static BifrostQL.Core.Resolvers.DbParameterBinder;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// GraphQL entry point for single-row mutations. Argument extraction (verb
    /// selection, <c>_primaryKey</c>, module arguments) happens here; execution —
    /// the mutation transformer chain, hooks, parameterized SQL — is delegated to
    /// <see cref="TableMutationPipeline"/>, the seam shared with the protocol-adapter
    /// mutation-intent path.
    /// </summary>
    public sealed class DbTableMutateResolver : IBifrostResolver, IFieldResolver
    {
        private readonly IDbTable _table;
        private readonly Storage.FileStorageService _storageService;

        public DbTableMutateResolver(IDbTable table, Storage.FileStorageService? storageService = null)
        {
            _table = table;
            _storageService = storageService ?? new Storage.FileStorageService();
        }

        public async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
        {
            var bifrost = new BifrostContextAdapter(context);
            var conFactory = bifrost.ConnFactory;
            var model = bifrost.Model;
            var dialect = conFactory.Dialect;
            var table = _table;
            // Filter the write-path transformer set by the request's active profile so a
            // named profile governs writes and reads symmetrically (the read path applies
            // the same FilterBy). Fail-closed: security/data-integrity transformers below
            // the application floor are always retained.
            var mutationTransformers = BifrostProfileRegistry.FilterBy(
                context.RequestServices!.GetRequiredService<IMutationTransformers>(), context.UserContext);

            var action = MutationActionSelector.FromContext(context);
            if (action == MutationAction.InsertWithFiles)
                return Coerce(await InsertWithFilesObject(context, table, mutationTransformers, model, conFactory, Coerce));

            // A write in a workflow transaction belongs to it whatever id the request carried: the id
            // path below opens and commits a scope of its own.
            var ambient = OperationWriteScope.Ambient(context.UserContext);

            // A write carrying a caller operation id runs inside one operation scope that also
            // claims and records the id, so the record commits with the write or not at all.
            var operationId = OperationIdExecution.Resolve(context, table);
            if (operationId is not null && ambient is null)
            {
                if (action is not (MutationAction.Insert or MutationAction.Update or MutationAction.Upsert
                    or MutationAction.Delete or MutationAction.Save))
                    throw new BifrostExecutionError("This mutation cannot record an operation id.")
                    { ErrorCode = OperationIdExecution.UnsupportedCode };
                var fingerprint = Fingerprint(context, table, action);
                // A replayed result is coerced like the original was; coercion is idempotent,
                // so a written result passes through it twice unchanged.
                return Coerce(await OperationIdExecution.ExecuteAsync(
                    model, conFactory, context.UserContext, operationId, OperationIdExecution.FieldOf(context), fingerprint,
                    () => AuthorizeReplay(context, model.TypeMapper, table, action),
                    async scope => Coerce(await DispatchAsync(action, context, table, mutationTransformers, model, conFactory, dialect, scope)),
                    context.CancellationToken));
            }

            // A gated write commits a pending row and then fails, which cannot be one step of an
            // all-or-nothing transaction; server operations refuse it the same way.
            if (ambient is not null && Modules.Approval.ApprovalConfig.FromTable(table).RequiresApproval)
                throw new BifrostExecutionError(
                    $"'{table.GraphQlName}' cannot be written in a workflow transaction: the table is approval-gated, " +
                    "and a gated write is queued for approval rather than applied.");
            return Coerce(await DispatchAsync(action, context, table, mutationTransformers, model, conFactory, dialect, ambient));

            // This field carries two different meanings — the affected row's KEY, or
            // an affected-row COUNT for a delete or a composite key — through ONE
            // declared scalar. Coercing here, by the same rule that chose the
            // declaration, is what stops a value the scalar cannot serialize from
            // throwing AFTER the write has already committed.
            object? Coerce(object? result) => MutationResultScalar.Coerce(result, MutationResultScalar.Name(table, model.TypeMapper));
        }

        private async Task<object?> DispatchAsync(MutationAction action, IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model, IDbConnFactory conFactory, ISqlDialect dialect,
            OperationWriteScope? writeScope)
            => action switch
            {
                MutationAction.Sync => await SyncObject(context, table, mutationTransformers, model, conFactory, dialect),
                MutationAction.Save => await SaveObject(context, table, mutationTransformers, model, conFactory, dialect, writeScope),
                MutationAction.Insert => await InsertObject(context, table, mutationTransformers, model, conFactory, writeScope),
                MutationAction.Update => await UpdateObject(context, table, mutationTransformers, model, conFactory, writeScope),
                MutationAction.Delete => await DeleteObject(context, mutationTransformers, table, model, conFactory, writeScope),
                MutationAction.Upsert => await UpsertObject(context, table, mutationTransformers, model, conFactory, dialect, writeScope),
                // updateWhere returns an affected-row COUNT — the same second meaning the
                // declared scalar already carries for delete, coerced by the same rule.
                MutationAction.UpdateWhere => await UpdateWhereObject(context, table, mutationTransformers, model, conFactory),
                // delta returns the batch's total affected COUNT, coerced like delete's.
                MutationAction.Delta => await DeltaObject(context, table, mutationTransformers, model, conFactory),
                _ => null,
            };

        /// <summary>
        /// The fingerprint a single-row write or a save with an operation id is recorded under: the
        /// verb's input object (a save's whole tree), <c>_primaryKey</c> (except on an insert or a
        /// save, which ignore it) and every module
        /// argument the field carries (the operation id itself excepted), and the key the write
        /// addresses.
        /// </summary>
        private static OperationFingerprint Fingerprint(IBifrostFieldContext context, IDbTable table, MutationAction action)
        {
            var verb = action.ToString().ToLowerInvariant();
            var input = context.GetArgument<Dictionary<string, object?>>(verb) ?? new();
            // An insert and a save never read _primaryKey, so neither does their fingerprint: a
            // stray one must not fail the write or change its hash only because an id is present.
            var primaryKey = action is MutationAction.Insert or MutationAction.Save ? null : ReadPrimaryKeyValues(context);
            var arguments = new Dictionary<string, object?>(StringComparer.Ordinal) { [verb] = input };
            if (primaryKey is not null)
                arguments["_primaryKey"] = primaryKey;
            OperationIdExecution.AddModuleArguments(arguments, ModuleApiRegistry.CaptureMutationArguments(context, table));
            var targetKey = MutationArgumentBinder.SplitProperties(table, input, primaryKey).keyData;
            return OperationFingerprint.Of(table, verb, targetKey, arguments);
        }

        /// <summary>
        /// The authorization a replayed write still passes
        /// (<see cref="OperationIdExecution.AuthorizeReplay"/>): for a save, per node of the
        /// recorded tree with the operation that node states; otherwise for the field's verb.
        /// </summary>
        private static void AuthorizeReplay(IBifrostFieldContext context, ITypeMapper typeMapper, IDbTable table, MutationAction action)
        {
            if (action == MutationAction.Save)
            {
                var tree = context.GetArgument<Dictionary<string, object?>>("save") ?? new();
                foreach (var operation in new SaveTreeBuilder().BuildOperations(table, tree))
                    OperationIdExecution.AuthorizeReplay(
                        operation.Table, typeMapper, TreeNodeAction(operation.OperationType), operation.Data, null, context.UserContext);
                return;
            }
            var verb = action.ToString().ToLowerInvariant();
            var input = context.GetArgument<Dictionary<string, object?>>(verb) ?? new();
            OperationIdExecution.AuthorizeReplay(table, typeMapper, action, input, ReadPrimaryKeyValues(context), context.UserContext);
        }

        private static MutationAction TreeNodeAction(TreeSyncOperationType type) => type switch
        {
            TreeSyncOperationType.Insert => MutationAction.Insert,
            TreeSyncOperationType.Update => MutationAction.Update,
            TreeSyncOperationType.Delete => MutationAction.Delete,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };

        private async Task<object?> UpsertObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model,
            IDbConnFactory conFactory, ISqlDialect dialect, OperationWriteScope? writeScope)
        {
            var propertyInfo = GetPropertyInfo(context, _table, "upsert");
            // An empty upsert writes nothing, answered only after the update chain: a caller
            // the chain refuses gets the refusal, never a 0 that reads as a write that ran.
            if (!propertyInfo.data.Any())
            {
                await TableMutationPipeline.ThrowIfChainRefusesNoOpAsync(table, MutationType.Update, propertyInfo.data,
                    BuildPipelineContext(context, model, conFactory, mutationTransformers, writeScope: writeScope));
                return 0;
            }

            // A true upsert is routed through the real Insert-or-Update decision
            // rather than a native single-statement UpsertSql. A single statement
            // (ON CONFLICT / MERGE) cannot express a transformer's AdditionalFilter
            // — tenant/policy row-scope, soft-delete IS NULL — as a guard on its
            // INSERT branch, so a caller could take over a row in another tenant or
            // resurrect a soft-deleted one. It also runs the pipeline as Update with
            // no CurrentRow, which skips created-* stamps, state-machine
            // current-state validation and insert-required checks. Probing existence
            // by primary key and dispatching to InsertObject / UpdateObject makes
            // every one of those enforcements apply exactly as for a plain
            // insert/update, and rebuilds the column list from post-transform data.
            //
            // The probe is a read outside the write transaction; the database's
            // primary-key / unique constraint is the real arbiter (a lost insert
            // race fails the INSERT, a lost update race affects 0 rows), so a
            // concurrent writer cannot cause silent data corruption here.
            if (propertyInfo.keyData.Any()
                && await RowExistsAsync(conFactory, dialect, table, propertyInfo.keyData, context.CancellationToken))
            {
                // The probe says the row physically exists; the transformer row
                // scope (tenant/policy, soft-delete IS NULL) decides whether the
                // UPDATE can actually reach it. UpdateObject answers a zero-row
                // update with the not-found response (0), never the victim's key,
                // so a scoped-away upsert shares that answer by construction.
                // A key-only upsert of an existing row is insert-or-nothing: nothing
                // to SET, so it answers that same 0 instead of reaching the update,
                // which refuses a key-only update. Columns only the server sets count as none.
                if (!propertyInfo.standardData.Any()
                    || AuditMutationTransformer.SetsOnlyServerColumns(table, propertyInfo.standardData.Keys))
                {
                    // Same rule as the empty upsert: the update chain answers first.
                    await TableMutationPipeline.ThrowIfChainRefusesNoOpAsync(table, MutationType.Update, propertyInfo.data,
                        BuildPipelineContext(context, model, conFactory, mutationTransformers, writeScope: writeScope));
                    return 0;
                }
                return await UpdateObject(context, table, mutationTransformers, model, conFactory, writeScope, "upsert");
            }

            // The insert branch writes the same bound row the probe and the update branch
            // addressed: propertyInfo.data carries _primaryKey's values over the input's key
            // columns, so a row that does not exist yet is created under the requested key.
            return await InsertObject(context, table, mutationTransformers, model, conFactory, writeScope, "upsert", propertyInfo.data);
        }

        ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
        {
            return ResolveAsync(new BifrostFieldContextAdapter(context));
        }

        /// <summary>
        /// Builds the shared pipeline context from the GraphQL field context: the
        /// request's user context, the request-scoped service provider (hooks,
        /// observers), and optional module arguments (delete's <c>_hardDelete</c>).
        /// </summary>
        private static MutationPipelineContext BuildPipelineContext(
            IBifrostFieldContext context, IDbModel model, IDbConnFactory conFactory,
            IMutationTransformers mutationTransformers,
            IReadOnlyDictionary<string, object?>? moduleArguments = null,
            OperationWriteScope? writeScope = null, IStoredContent? storedContent = null, bool recordsOperationId = false)
            => new()
            {
                WriteScope = writeScope,
                StoredContent = storedContent,
                // This resolver opens a write scope only for a write carrying an operation id
                // (OperationIdExecution.ExecuteAsync), so the scope is the id's evidence, unless it is
                // the ambient one of a workflow transaction, which records no id. A check run ahead
                // of that scope says so itself.
                RecordsOperationId = recordsOperationId
                    || writeScope is not null && !ReferenceEquals(writeScope, OperationWriteScope.Ambient(context.UserContext)),
                Model = model,
                ConnFactory = conFactory,
                Transformers = mutationTransformers,
                UserContext = context.UserContext,
                Services = context.RequestServices,
                ModuleArguments = moduleArguments ?? ModuleApiRegistry.EmptyArguments,
                CancellationToken = context.CancellationToken,
            };

        // Reads the mutation argument dictionary and optional positional _primaryKey
        // off the GraphQL context, then delegates the (pure) key/standard split to
        // MutationArgumentBinder — which is directly unit-tested.
        private (Dictionary<string, object?> data, Dictionary<string, object?> keyData, Dictionary<string, object?> standardData) GetPropertyInfo(IBifrostFieldContext context, IDbTable table, string parameterName)
        {
            var baseData = context.GetArgument<Dictionary<string, object?>>(parameterName) ?? new();
            return MutationArgumentBinder.SplitProperties(table, baseData, ReadPrimaryKeyValues(context));
        }

        private static Dictionary<string, object?>? ResolvePrimaryKeyArgument(IBifrostFieldContext context, IDbTable table)
            => MutationArgumentBinder.ResolvePrimaryKey(table, ReadPrimaryKeyValues(context));

        private static IReadOnlyList<object?>? ReadPrimaryKeyValues(IBifrostFieldContext context)
            => context.HasArgument("_primaryKey")
                ? context.GetArgument<List<object?>>("_primaryKey")
                : null;

        // Probes whether a row keyed by the given primary-key values already exists,
        // so the upsert path can dispatch to the safe Insert or Update executor. The
        // probe uses its own connection; the database's PK/unique constraint remains
        // the authority under a concurrent writer (see the upsert call site).
        private static async Task<bool> RowExistsAsync(
            IDbConnFactory connFactory, ISqlDialect dialect, IDbTable table,
            Dictionary<string, object?> keyData, CancellationToken cancellationToken)
        {
            if (keyData.Count == 0)
                return false;

            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
            var whereClause = MutationCommandExecutor.BuildKeyPredicate(dialect, table, keyData);
            var sql = $"SELECT 1 FROM {tableRef} WHERE {whereClause};";

            try
            {
                var (conn, result) = await WriteConnection.OpenAsync(connFactory, async c =>
                {
                    await using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    AddParameters(cmd, keyData);
                    return await cmd.ExecuteScalarAsync(cancellationToken);
                }, cancellationToken);
                await conn.DisposeAsync();
                return result != null && result != DBNull.Value;
            }
            catch (DbException ex)
            {
                throw BifrostExecutionError.FromDatabaseException(ex);
            }
        }

        private async Task<object?> DeleteObject(IBifrostFieldContext context,
            IMutationTransformers mutationTransformers, IDbTable table, IDbModel model,
            IDbConnFactory conFactory, OperationWriteScope? writeScope)
        {
            // An empty delete still reaches the pipeline: it answers 0 only after the chain.
            var data = context.GetArgument<Dictionary<string, object?>>("delete") ?? new();

            var pkKeyData = ResolvePrimaryKeyArgument(context, table);
            if (pkKeyData != null)
            {
                MutationArgumentBinder.RequireAgreeingKey(table, model.TypeMapper, data, pkKeyData);
                foreach (var kv in pkKeyData)
                    data[kv.Key] = kv.Value;
            }

            var ctx = BuildPipelineContext(context, model, conFactory, mutationTransformers,
                ModuleApiRegistry.CaptureMutationArguments(context, table), writeScope);
            return await TableMutationPipeline.DeleteAsync(table, data, ctx);
        }

        private async Task<object?> UpdateObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model,
            IDbConnFactory conFactory, OperationWriteScope? writeScope, string parameterName = "update")
        {
            if (parameterName == "update")
                MutationArgumentBinder.RequireAgreeingKey(table, model.TypeMapper,
                    context.GetArgument<Dictionary<string, object?>>(parameterName) ?? new(), ResolvePrimaryKeyArgument(context, table));
            var propertyInfo = GetPropertyInfo(context, table, parameterName);
            var ctx = BuildPipelineContext(context, model, conFactory, mutationTransformers,
                TransitionReason.ArgumentsOf(ModuleApiRegistry.CaptureMutationArguments(context, table)), writeScope);
            var (value, affectedRows) = await TableMutationPipeline.UpdateWithAffectedRowsAsync(table, propertyInfo, ctx);
            Workflows.WorkflowUpdateCount.Report(context.UserContext, affectedRows);
            // A scoped-away (tenant/policy/soft-delete) or vanished row affects zero
            // rows, and Value is the KEY on a single-key table, not a count
            // (invariant 8(b)). A no-op update therefore answers 0 — the not-found
            // response the upsert update branch reuses — never the key of a row the
            // caller did not touch.
            return affectedRows == 0 ? 0 : value;
        }

        // Filtered set-update: { set: fieldset, where: filter } — argument extraction
        // only; every gate (opt-in, hooks, state machine, token, column guards, empty
        // where, max-affected) lives in FilteredUpdatePipeline so no caller can reach
        // the SQL without them.
        private static async Task<object?> UpdateWhereObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model, IDbConnFactory conFactory)
        {
            var argument = context.GetArgument<Dictionary<string, object?>>("updateWhere") ?? new();
            var setData = argument.TryGetValue("set", out var setObj) && setObj is Dictionary<string, object?> set
                ? set
                : new Dictionary<string, object?>();
            argument.TryGetValue("where", out var whereArg);

            var ctx = BuildPipelineContext(context, model, conFactory, mutationTransformers);
            return await FilteredUpdatePipeline.UpdateByFilterAsync(table, setData, whereArg, ctx);
        }

        // Collection-diff save: { inserted, updated, deleted } flattens onto the batch
        // pipeline in that order — one transaction, batch-max-size, duplicate policy,
        // and the set-based bulk fast path all apply unchanged.
        private static async Task<object?> DeltaObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model, IDbConnFactory conFactory)
        {
            var delta = context.GetArgument<Dictionary<string, object?>>("delta") ?? new();
            var actions = DeltaArgumentBinder.Bind(delta);
            if (actions.Count == 0)
                return 0;

            var ctx = BuildPipelineContext(context, model, conFactory, mutationTransformers,
                ModuleApiRegistry.CaptureMutationArguments(context, table));
            return await BatchMutationPipeline.ExecuteBatchAsync(table, actions, ctx);
        }

        // Explicit-ops graph save: every node states its own operation (or defaults —
        // key-present updates, key-absent inserts), nothing is inferred from database
        // state, and unlisted children are untouched. No current-state load is needed,
        // so a save is cheaper than a sync; execution reuses the TreeSync executor
        // (per-node transformer chain, instance-scoped FK flow, one transaction).
        //
        // With an operation id the tree runs on the id's scope (writeScope): one transaction for
        // the claim, every node and the record, and the notification waits for its commit.
        private static async Task<object?> SaveObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model, IDbConnFactory conFactory, ISqlDialect dialect,
            OperationWriteScope? writeScope)
        {
            var tree = context.GetArgument<Dictionary<string, object?>>("save") ?? new();
            if (tree.Count == 0)
                return null;

            var builder = new SaveTreeBuilder();
            var operations = builder.BuildOperations(table, tree);

            var executor = new TreeSyncExecutor(dialect)
            {
                ModuleArguments = TransitionReason.ArgumentsOf(ModuleApiRegistry.CaptureMutationArguments(context, table)),
            };
            var (rootId, rootWrite) = writeScope is null
                ? await executor.ExecuteWithRootWriteAsync(
                    operations, conFactory, mutationTransformers, model, context.UserContext, context.RequestServices,
                    context.CancellationToken)
                : await executor.ExecuteInScopeAsync(
                    operations, writeScope, conFactory, mutationTransformers, model, context.UserContext, context.RequestServices,
                    context.CancellationToken);
            rootId ??= RootKeyValue(table, tree);

            // Observers hear the root's own verb and affected rows, and only when it changed a
            // row: an explicit update or delete whose key matched nothing (or that a tenant or
            // policy filter scoped away) is not an error, but it wrote nothing, so no event.
            if (rootWrite is { } write)
            {
                if (writeScope is null)
                    await MutationNotifier.NotifyMutationAsync(context.RequestServices, model, table, write.Type, tree, rootId,
                        context.UserContext, write.AffectedRows);
                else
                    writeScope.AfterCommit(async () => await MutationNotifier.NotifyMutationAsync(
                        context.RequestServices, model, table, write.Type, tree, rootId, context.UserContext, write.AffectedRows));
            }
            return rootId;
        }

        // Nested ("tree") sync: accepts a parent object with nested child
        // collections and reconciles it against current database state — inserting
        // new rows, updating changed rows, and deleting orphaned rows — in one
        // transaction. When the root carries a primary key, its existing subtree is
        // loaded and diffed; otherwise the whole tree is a fresh insert.
        //
        // Child links are auto-wired: a conventional FK receives the parent's PK,
        // and a polymorphic link additionally gets its discriminator stamped, so a
        // note synced under a company resolves back through that company's notes.
        // Orphan loading/deletion is scoped per parent (and per discriminator for
        // polymorphic links), so reconciling one parent never touches another's.
        //
        // Each inferred operation is routed through the mutation-transformer
        // pipeline (TreeSyncExecutor) before its SQL is built, so soft-delete,
        // authorization policy, and audit-populate apply to nested and orphan
        // operations exactly as they do to a single-row mutation. In particular an
        // orphaned child on a soft-delete table is rewritten Delete → UPDATE
        // (deleted_at stamped) instead of being physically removed.
        //
        // NOTE (remaining sub-item): _hardDelete is not yet capturable on the sync
        // field — opting a soft-delete orphan into a real DELETE would require
        // emitting + capturing the module arg on the sync mutation field. The
        // default (soft-delete orphans become UPDATE) is correct without it.
        private static async Task<object?> SyncObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model, IDbConnFactory conFactory, ISqlDialect dialect)
        {
            var tree = context.GetArgument<Dictionary<string, object?>>("sync") ?? new();
            if (tree.Count == 0)
                return null;

            // Model + user context + services are what let the loader apply each
            // table's read chain. They were previously omitted here, so the loader's
            // whole row-security path was inert in production: submitting another
            // tenant's root primary key loaded and diffed that tenant's row.
            var loader = new TreeSyncStateLoader(
                dialect, model, context.UserContext, context.RequestServices);
            // Load, diff and write share one connection and one transaction (SyncAsync),
            // so a concurrent writer cannot slip a change in between the load and the writes.
            var executor = new TreeSyncExecutor(dialect)
            {
                ModuleArguments = TransitionReason.ArgumentsOf(ModuleApiRegistry.CaptureMutationArguments(context, table)),
            };
            var (rootId, rootWrite) = await executor.SyncWithRootWriteAsync(
                table, tree, loader, new TreeSyncEngine(model), conFactory, mutationTransformers, model,
                context.UserContext, context.RequestServices, context.CancellationToken);
            // On a pure insert the executor returns the generated PK; on an update
            // the root already has one, so fall back to the submitted key value.
            rootId ??= RootKeyValue(table, tree);
            // Observers hear what the root row actually went through (an update is an Update),
            // and only when it changed rows: a sync that left the root as it was raises no event.
            if (rootWrite is { } write)
                await MutationNotifier.NotifyMutationAsync(context.RequestServices, model, table, write.Type, tree, rootId,
                    context.UserContext, write.AffectedRows);
            return rootId;
        }

        private static object? RootKeyValue(IDbTable table, Dictionary<string, object?> tree)
        {
            var keys = table.KeyColumns.ToList();
            if (keys.Count != 1)
                return null;
            var data = new Dictionary<string, object?>(tree, StringComparer.OrdinalIgnoreCase);
            return data.TryGetValue(keys[0].ColumnName, out var v) ? v : null;
        }

        private async Task<object?> InsertObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model,
            IDbConnFactory conFactory, OperationWriteScope? writeScope, string parameterName = "insert",
            Dictionary<string, object?>? boundData = null)
        {
            var data = boundData ?? context.GetArgument<Dictionary<string, object?>>(parameterName) ?? new();
            var ctx = BuildPipelineContext(context, model, conFactory, mutationTransformers, writeScope: writeScope);
            return InsertedValue(conFactory.Dialect, table, data, await TableMutationPipeline.InsertAsync(table, data, ctx));
        }

        // An insert whose file columns carry file contents: an ordinary insert of the row with
        // server-made pointers in those columns (FileInsert), and the bytes stored inside its
        // transaction. Whatever ends the write without a commit removes what it stored.
        private Task<object?> InsertWithFilesObject(IBifrostFieldContext context, IDbTable table,
            IMutationTransformers mutationTransformers, IDbModel model, IDbConnFactory conFactory, Func<object?, object?> coerce)
        {
            var input = context.GetArgument<Dictionary<string, object?>>(MutationActionSelector.InsertWithFilesArgument) ?? new();
            var insert = FileInsert.Bind(_storageService, table, model, input);
            return insert.RunAsync(async () =>
            {
                // Cheapest first, and nothing of the content read before the policy allows the
                // create: the caller, every file's limits, then the whole chain.
                Authorize();
                insert.CheckFiles();
                var operationId = OperationIdExecution.Resolve(context, table);
                var field = OperationIdExecution.FieldOf(context);
                // A retry answers the recorded row, so it stores nothing, and is not judged by a
                // chain that may read the data as it is now.
                var recorded = operationId is not null && await OperationIdExecution.IsRecordedAsync(
                    model, conFactory, context.UserContext, operationId, field, context.CancellationToken);
                if (!recorded)
                {
                    try
                    {
                        await insert.MakePointersAsync(new BifrostContextAdapter(context), context.CancellationToken);
                        await TableMutationPipeline.ThrowIfInsertRefusedAsync(
                            table, insert.Data, PipelineContext(recordsOperationId: operationId is not null));
                        // No transaction is open here: a slow store holds no connection and no lock.
                        await insert.StoreAsync(context.CancellationToken);
                    }
                    catch (Exception ex) when (operationId is not null && ex is not OperationCanceledException)
                    {
                        // A request with the same id that overlapped this one may have committed since:
                        // it used the upload token, or took a unique value, and this one is its retry.
                        recorded = await OperationIdExecution.IsRecordedAsync(
                            model, conFactory, context.UserContext, operationId, field, context.CancellationToken);
                        if (!recorded)
                            throw;
                    }
                }
                if (operationId is null)
                    return await WriteAsync(null);
                var arguments = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [MutationActionSelector.InsertWithFilesArgument] = insert.FingerprintInput(),
                };
                OperationIdExecution.AddModuleArguments(arguments, ModuleApiRegistry.CaptureMutationArguments(context, table));
                var fingerprint = OperationFingerprint.Of(table, MutationActionSelector.InsertWithFilesArgument,
                    MutationArgumentBinder.SplitProperties(table, input, null).keyData, arguments);
                return await OperationIdExecution.ExecuteAsync(
                    model, conFactory, context.UserContext, operationId, field, fingerprint, Authorize,
                    async scope => recorded
                        ? throw new BifrostExecutionError("This operation id's record was removed while it was read. Send the write again.")
                        : coerce(await WriteAsync(scope)),
                    context.CancellationToken);
            });

            void Authorize()
                => OperationIdExecution.AuthorizeReplay(table, model.TypeMapper, MutationAction.Insert, input, null, context.UserContext);

            MutationPipelineContext PipelineContext(OperationWriteScope? writeScope = null, bool recordsOperationId = false)
                => BuildPipelineContext(context, model, conFactory, mutationTransformers, writeScope: writeScope,
                    storedContent: insert, recordsOperationId: recordsOperationId);

            async Task<object?> WriteAsync(OperationWriteScope? writeScope)
                => InsertedValue(conFactory.Dialect, table, insert.Data, await TableMutationPipeline.InsertAsync(
                    table, insert.Data, PipelineContext(writeScope)));
        }

        private static object? InsertedValue(ISqlDialect dialect, IDbTable table, Dictionary<string, object?> data, object? generated)
        {
            // The driver's last-insert-id only means something for an IDENTITY key.
            // On a table whose single key is client-supplied (a string code, a
            // natural key) it is whatever the engine happens to hold — SQLite hands
            // back a hidden rowid, SQL Server hands back null — so the field would
            // answer with a number that identifies no row the caller can address.
            // Prefer the key that was actually written, as the sync path already does. The one
            // resolution the write scope's after-insert check uses (MutationCommandExecutor.InsertedKey).
            if (table.KeyColumns.Count() == 1
                && MutationCommandExecutor.InsertedKey(dialect, table, data, generated) is { } key)
                return key.Values.Single();
            return generated;
        }
    }
}
