using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.History
{
    /// <summary>
    /// The temporal change-history writer. It runs in BOTH in-transaction hook phases of a
    /// mutation, because a before/after trail needs one fact from each:
    ///
    /// <list type="bullet">
    ///   <item><b>Before the write</b> (<see cref="IBeforeCommitMutationHook"/>) it reads the
    ///     current row — the only moment the pre-image still exists — and parks it in the
    ///     mutation's <see cref="MutationObserverContext.MutationState"/>.</item>
    ///   <item><b>After the write, still inside the transaction</b>
    ///     (<see cref="IInTransactionMutationHook"/>) it knows the write's result: whether a
    ///     row actually changed, and the database-generated key of an INSERT. Only here can
    ///     it decide to record — and the history row it writes commits or rolls back with
    ///     the change it describes, so the trail can never disagree with the data.</item>
    /// </list>
    ///
    /// The after-image is READ BACK rather than assembled from the write inputs, so DB
    /// defaults, triggers, and computed columns appear in the trail as they were actually
    /// stored — a history that shows what the author intended rather than what the database
    /// holds is worse than none.
    ///
    /// The hook is registered unconditionally and no-ops for every table that does not opt
    /// in via <c>history</c>, costing one metadata read per mutation elsewhere.
    ///
    /// Where a recorded change is stored is a plugin: the hook hands each
    /// <see cref="HistoryRecord"/> to the <see cref="IHistoryWriter"/> the table's
    /// <c>history-writer</c> names — the built-in <see cref="HistoryTableWriter"/> unless a
    /// host registers and selects its own.
    /// </summary>
    public sealed class HistoryMutationHook : IBeforeCommitMutationHook, IInTransactionMutationHook
    {
        private readonly IReadOnlyDictionary<string, IHistoryWriter> _writers;

        /// <summary>A hook with only the built-in <see cref="HistoryTableWriter"/>.</summary>
        public HistoryMutationHook() : this(Array.Empty<IHistoryWriter>())
        {
        }

        /// <summary>
        /// A hook with the built-in <see cref="HistoryTableWriter"/> plus the host's writers
        /// (every <see cref="IHistoryWriter"/> registered in DI). The built-in name is
        /// reserved and names must be unique, so a metadata value always selects exactly one
        /// writer.
        /// </summary>
        public HistoryMutationHook(IEnumerable<IHistoryWriter> writers)
        {
            var byName = new Dictionary<string, IHistoryWriter>(StringComparer.OrdinalIgnoreCase);
            foreach (var writer in writers.Prepend(new HistoryTableWriter()))
            {
                if (string.IsNullOrWhiteSpace(writer.Name))
                    throw new InvalidOperationException(
                        $"History writer {writer.GetType().FullName} has no Name; '{MetadataKeys.History.Writer}' could not select it.");
                if (!byName.TryAdd(writer.Name.Trim(), writer))
                    throw new InvalidOperationException(
                        $"Two history writers are named '{writer.Name}' ({byName[writer.Name.Trim()].GetType().FullName} and " +
                        $"{writer.GetType().FullName}); '{MetadataKeys.History.Writer}' must select exactly one. " +
                        $"'{MetadataKeys.History.DefaultWriter}' is the built-in writer's name.");
            }
            _writers = byName;
        }

        /// <summary>The writer the table's <c>history-writer</c> selects. Unknown names fail the write.</summary>
        private IHistoryWriter ResolveWriter(IDbModel model, IDbTable table)
        {
            var name = HistoryConfig.ResolveWriterName(model, table);
            // The wire gets a constant message; the table, configured name and registered plugin
            // names are server detail (invariant 3), logged by the sink for the operator at Error:
            // every write to the table fails until the host registers the writer.
            return _writers.TryGetValue(name, out var writer)
                ? writer
                : throw BifrostErrorSink.ServerFault(
                    "The table's history writer is not registered, so the change was refused.",
                    $"Table '{Qualify(table)}' records change history with '{MetadataKeys.History.Writer}: {name}', " +
                    $"but no history writer of that name is registered (registered: {string.Join(", ", _writers.Keys)}). " +
                    "Refusing to commit a change that cannot be recorded.",
                    nameof(HistoryMutationHook));
        }
        // Key under which the pre-write row is parked for this mutation's after-write phase.
        internal const string BeforeImageKey = "bifrost.history.before-image";

        // The pre-write row, or null when no row matched the key. Wrapped in a type (rather
        // than storing the row dictionary directly) so "captured, and there was no row" is
        // distinguishable from "never captured" — the latter must fail closed.
        internal sealed record BeforeImage(IReadOnlyDictionary<string, object?>? Row);

        /// <summary>
        /// The writer acts only on a table that opts into <c>history</c> — the same predicate
        /// both phases below use to no-op — so a set-based fast path may skip it elsewhere.
        /// </summary>
        public bool AppliesTo(IDbTable table) => HistoryConfig.FromTable(table).RecordsHistory;

        /// <summary>
        /// Pre-write phase: capture the before-image of the row an UPDATE or DELETE is about
        /// to change. An INSERT has no before-image, so it captures nothing.
        /// </summary>
        public async ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
        {
            var config = HistoryConfig.FromTable(context.Table);
            if (!config.RecordsHistory || !MayRecord(config, context.MutationType))
                return Array.Empty<string>();

            // A clear records no image, so the values it removes are not read either.
            if (Retention.FieldClear.Of(context.MutationState) is not null)
                return Array.Empty<string>();

            if (context.MutationType == MutationType.Insert)
                return Array.Empty<string>(); // Nothing exists to read yet.

            if (context.Connection is null || context.Dialect is null)
                throw new BifrostExecutionError(
                    "The change-history writer was invoked without an open transaction; the " +
                    "before-image could not be captured.");

            // History is recorded per row, so the mutation must name the row: a predicate-only
            // update/delete (e.g. delete where status='archived') can match an unbounded set,
            // and the writer cannot record a trail for rows it cannot enumerate. Abort the
            // mutation with a clear message rather than commit a change with no history.
            var keyData = TryBuildKeyData(context.Table, context.Data);
            if (keyData is null)
            {
                // The upsert path always carries the full primary key, so a keyless write
                // is a plain predicate-scoped update/delete. When that operation itself is
                // not recorded (the table is only here for a possible upsert insert-flip),
                // there is nothing to capture — and nothing to veto.
                if (!config.Records(context.MutationType))
                    return Array.Empty<string>();

                return new[]
                {
                    $"Table '{Qualify(context.Table)}' records change history, so a " +
                    $"{context.MutationType.ToString().ToLowerInvariant()} must be scoped by its full primary key " +
                    $"({string.Join(", ", context.Table.KeyColumns.Select(k => k.ColumnName))}); the row's " +
                    "before-image cannot otherwise be captured.",
                };
            }

            // forUpdate: the capture read takes the dialect's update lock so a concurrent
            // transaction cannot commit a change to this row between the pre-image read and
            // the write it precedes — without it (under READ COMMITTED) the trail could
            // attribute the other writer's changes to this actor, with a 'before' that
            // disagrees with the actual pre-write state.
            var row = await MutationCommandExecutor.LoadRowByKey(
                context.Connection, context.Transaction, context.Dialect, context.Table,
                ReadColumns(context.Table, config), keyData, forUpdate: true, cancellationToken: context.CancellationToken);

            context.MutationState[BeforeImageKey] = new BeforeImage(row);
            return Array.Empty<string>();
        }

        /// <summary>
        /// Post-write phase: pair the before-image with the stored after-image and write one
        /// history row. A throw here rolls the mutation back — if the change cannot be
        /// recorded, the change itself must not commit.
        /// </summary>
        public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
        {
            var config = HistoryConfig.FromTable(context.Table);
            if (!config.RecordsHistory)
                return;

            // An UPDATE/DELETE that affected zero rows changed nothing — an out-of-scope
            // tenant/policy no-op, or a predicate that matched no row. Recording it would
            // fabricate a change that never happened, so the before-image read above is
            // simply discarded (and an erasure that removed nothing must not tombstone a
            // trail it never touched). An INSERT's result is the generated identity, not a
            // count.
            if (context.AffectedRows == 0)
                return;

            if (context.Connection is null || context.Model is null || context.Dialect is null)
                throw new BifrostExecutionError(
                    "The change-history writer was invoked without an open transaction; the change " +
                    "could not be recorded.");

            // Right-to-erasure purge that PHYSICALLY removed the row: tombstone the trail
            // instead of appending a before-image of the very PII the purge erased. Runs for
            // ANY history-recording table — even one that opts into inserts/updates but not
            // deletes — because prior insert/update trail rows still hold that PII and must be
            // cleared. Gated on MutationType.Delete so a ttl expiry that the pipeline turned
            // into a SOFT delete (surfaced here as an Update, the row still present) records
            // normally; only an actual physical removal erases. See IHistoryWriter.EraseAsync.
            if (HistoryErasure.Erases(context))
            {
                var erasedKey = ResolveKeyData(context.Table, context.Data, context.Result, MutationType.Delete);
                var erasureScopeColumn = HistoryConfig.ResolveTenantScopeColumn(context.Table);
                await ResolveWriter(context.Model, context.Table).EraseAsync(
                    ErasureOf(context, context.Table, erasedKey, erasureScopeColumn,
                        erasureScopeColumn is null ? null : ResolveErasureScopeValue(context)),
                    context);
                return;
            }

            // A clear of the row's clear-columns: they leave the trail instead of being recorded. Like an
            // erasure it runs for any history-recording table, also one that does not record updates.
            if (Retention.FieldClear.Of(context.MutationState) is { } clear)
            {
                var clearedKey = ResolveKeyData(context.Table, context.Data, context.Result, MutationType.Update);
                await ResolveWriter(context.Model, context.Table).ClearAsync(
                    await ClearOfAsync(context, clearedKey, clear.Columns), context);
                return;
            }

            if (!MayRecord(config, context.MutationType))
                return;

            var writer = ResolveWriter(context.Model, context.Table);

            // The operation as RECORDED, which is not always the operation as declared: an
            // upsert is driven through the pipeline as an update, and when it inserts a new
            // row there was no before-image to capture. Nothing existed before and a row
            // exists now — that is an insert, and recording it as an update with an empty
            // before-image would misstate what happened.
            var operation = context.MutationType;
            IReadOnlyDictionary<string, object?>? before = null;
            if (operation != MutationType.Insert)
            {
                // A keyless plain update on a table that records only inserts skipped
                // capture in the pre-write phase — a keyless write can never be an upsert,
                // so its actual operation is an update this table does not record.
                if (operation == MutationType.Update
                    && !config.Records(MutationType.Update)
                    && !context.MutationState.ContainsKey(BeforeImageKey))
                    return;

                var captured = RequireCapturedBeforeImage(context);
                if (captured.Row is null)
                {
                    if (operation == MutationType.Delete)
                        throw new BifrostExecutionError(
                            $"The change-history writer found no row to capture before a delete of " +
                            $"'{Qualify(context.Table)}' that then affected a row. Refusing to record a change " +
                            "with an empty before-image.");

                    operation = MutationType.Insert;
                }
                else
                {
                    before = captured.Row;
                }
            }

            // The insert-flip above decided what ACTUALLY happened; record only what the
            // table opted into. An upsert-that-inserted on an update-only table (or the
            // reverse) reached this point solely to make that determination.
            if (!config.Records(operation))
                return;

            var keyData = ResolveKeyData(context.Table, context.Data, context.Result, operation);

            // Read the stored post-image so DB defaults / triggers are recorded as stored.
            // A DELETE has none. The row must exist: the write we just ran affected it.
            IReadOnlyDictionary<string, object?>? after = null;
            if (operation != MutationType.Delete)
            {
                // No forUpdate here: this read-back runs after the write, inside the same
                // transaction — the write already holds an exclusive lock on the row, so an
                // update-lock hint would be redundant.
                after = await MutationCommandExecutor.LoadRowByKey(
                    context.Connection, context.Transaction, context.Dialect, context.Table,
                    ReadColumns(context.Table, config), keyData, cancellationToken: context.CancellationToken);

                if (after is null)
                    throw new BifrostExecutionError(
                        $"The change-history writer could not read back the row it just wrote in " +
                        $"'{Qualify(context.Table)}'; refusing to record a change whose result cannot be read.");
            }

            if (RecordOf(context.Model, context.Table, context.UserContext, config, operation, keyData, before, after) is { } record)
                await writer.WriteAsync(record, context);
        }

        /// <summary>
        /// Whether a run of inserts into <paramref name="table"/> can be recorded together
        /// (<see cref="TryRecordInsertRunAsync"/>): the table's trail does not record inserts, or it
        /// is stored by the built-in writer. A host's own writer is called per row, right after the
        /// row's statement.
        /// </summary>
        internal static bool TakesInsertRuns(IDbModel model, IDbTable table)
            => !HistoryConfig.FromTable(table).Records(MutationType.Insert) || HistoryConfig.UsesTableWriter(model, table);

        /// <summary>
        /// The columns an insert run's statement must return for <see cref="TryRecordInsertRunAsync"/>;
        /// none when the table neither records inserts nor keeps undo records of them.
        /// </summary>
        internal static IReadOnlyCollection<string> InsertRunColumns(IDbTable table, bool keepsUndoRecords)
        {
            var config = HistoryConfig.FromTable(table);
            return keepsUndoRecords || config.Records(MutationType.Insert)
                ? table.KeyColumns.Select(k => k.ColumnName).Append(MutationCommandExecutor.StoredRowVersion).ToList()
                : Array.Empty<string>();
        }

        /// <summary>
        /// Records a run of inserts, written together, as the per-row calls would have: the same
        /// images, one history row per insert, in row order. The rows are read back once, after the
        /// whole run. A row whose stored version is no longer the one its INSERT returned
        /// (<paramref name="inserted"/>, by row) was written again by a trigger, its own or a later
        /// row's, perhaps back to the same values, and only the per-row order says which of those its image must show: null then, with
        /// nothing recorded, and the caller undoes the run and writes it row by row. Otherwise the rows' images, by row.
        /// </summary>
        internal static async ValueTask<IReadOnlyList<RowImages>?> TryRecordInsertRunAsync(
            MutationSetContext context, IReadOnlyList<IReadOnlyDictionary<string, object?>> inserted, int parameterLimit)
        {
            var table = context.Table;
            var config = HistoryConfig.FromTable(table);
            if (context.Rows.Count == 0)
                return Array.Empty<RowImages>();

            var keyColumns = table.KeyColumns.Select(k => k.ColumnName).ToList();
            var stored = new Dictionary<object?[], IReadOnlyDictionary<string, object?>>(RowValues.Comparer);
            foreach (var row in await MutationCommandExecutor.LoadRowsByKeys(
                context.Connection, context.Transaction, context.Dialect!, table, table.KeyColumns.ToList(),
                ReadColumns(table, config).Append(MutationCommandExecutor.StoredRowVersion).ToList(),
                inserted, parameterLimit, context.CancellationToken))
                stored[keyColumns.Select(k => row[k]).ToArray()] = row;

            var images = new List<RowImages>(context.Rows.Count);
            var records = new List<HistoryRecord>(context.Rows.Count);
            for (var i = 0; i < context.Rows.Count; i++)
            {
                var asInserted = inserted[i];
                if (!stored.TryGetValue(keyColumns.Select(k => asInserted[k]).ToArray(), out var after)
                    || !Equals(asInserted[MutationCommandExecutor.StoredRowVersion], after[MutationCommandExecutor.StoredRowVersion]))
                    return null;

                var keyData = ResolveKeyData(table, context.Rows[i].Data, context.Rows[i].Key, MutationType.Insert);
                var record = RecordOf(
                    context.Model!, table, context.UserContext, config, MutationType.Insert, keyData, before: null, after)!;
                // A trigger can store a row under another key than the caller gave: the per-row
                // read-back, by the caller's key, answers for that.
                var storedKey = RecordedKey(context.Model!.TypeMapper, table, keyColumns.ToDictionary(k => k, k => asInserted[k], StringComparer.OrdinalIgnoreCase));
                var callersKey = RecordedKey(context.Model.TypeMapper, table, keyData);
                if (!keyColumns.All(k => RowValues.Same(callersKey[k], storedKey[k])))
                    return null;
                images.Add(new RowImages(null, WithoutVersion(after)));
                if (config.Records(MutationType.Insert))
                    records.Add(record);
            }

            if (records.Count > 0)
                await HistoryTableWriter.WriteRunAsync(records, context, parameterLimit);
            return images;
        }

        /// <summary>
        /// Whether a run of updates or deletes of <paramref name="table"/>, applied by one statement,
        /// can be recorded together (<see cref="TryRecordWriteRunAsync"/>). A host's own writer is
        /// called per row, and an erasure purge replaces each row's trail instead of adding to it.
        /// </summary>
        internal static bool TakesWriteRuns(IDbModel model, IDbTable table, ISqlDialect dialect, IDictionary<string, object?> userContext)
            => dialect.StoredRowVersionExpression is not null
               && dialect.OrderedInsertReturningParameterLimit is not null
               && HistoryConfig.UsesTableWriter(model, table)
               && !HistoryErasure.IsErasurePurge(userContext);

        /// <summary>
        /// The rows a run of updates or deletes is about to change, read and locked by their
        /// <paramref name="keys"/>, each with its stored version. The per-row capture
        /// (<see cref="BeforeCommitAsync"/>), once for the run.
        /// </summary>
        internal static async ValueTask<IReadOnlyList<IReadOnlyDictionary<string, object?>>> CaptureWriteRunAsync(
            MutationSetContext context, IReadOnlyList<IReadOnlyDictionary<string, object?>> keys)
            => await LoadVersionedAsync(context, HistoryConfig.FromTable(context.Table), keys, forUpdate: true);

        /// <summary>
        /// Records a run of updates or deletes that one statement applied, as the per-row calls would
        /// have: the same images, one history row per changed row, in row order.
        /// <paramref name="versions"/> holds, by row of <see cref="MutationSetContext.Rows"/>, the version
        /// the statement left (an update) or found (a delete). A row that is stored under another
        /// version was written again by a trigger, and only the per-row order says what its image must
        /// show: null then, with nothing recorded, and the caller undoes the run and writes it row by row.
        /// That holds for an operation the table does not record too, whose rows must still end the same.
        /// Otherwise the rows' images, by row.
        /// </summary>
        internal static async ValueTask<IReadOnlyList<RowImages>?> TryRecordWriteRunAsync(
            MutationSetContext context, MutationType operation, IReadOnlyList<IReadOnlyDictionary<string, object?>> captured,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> keys, IReadOnlyList<string> versions)
        {
            var table = context.Table;
            var config = HistoryConfig.FromTable(table);
            // Rows are paired by version, and an update's two images by the key as stored: the keys
            // the caller wrote may spell a value otherwise.
            var keyColumns = table.KeyColumns.Select(k => k.ColumnName).ToList();
            object?[] KeyOf(IReadOnlyDictionary<string, object?> image) => keyColumns.Select(k => image[k]).ToArray();
            static Dictionary<string, IReadOnlyDictionary<string, object?>> ByVersion(IEnumerable<IReadOnlyDictionary<string, object?>> images)
                => images.ToDictionary(i => (string)i[MutationCommandExecutor.StoredRowVersion]!, StringComparer.Ordinal);

            var isDelete = operation == MutationType.Delete;
            var written = ByVersion(isDelete ? captured : await LoadVersionedAsync(context, config, keys, forUpdate: false));
            var beforeByKey = new Dictionary<object?[], IReadOnlyDictionary<string, object?>>(RowValues.Comparer);
            foreach (var image in captured)
                beforeByKey[KeyOf(image)] = image;

            var images = new List<RowImages>(context.Rows.Count);
            var records = new List<HistoryRecord>(context.Rows.Count);
            for (var i = 0; i < context.Rows.Count; i++)
            {
                if (!written.Remove(versions[i], out var image) || !beforeByKey.TryGetValue(KeyOf(image), out var before))
                    return null;
                images.Add(new RowImages(WithoutVersion(before), isDelete ? null : WithoutVersion(image)));
                if (!config.Records(operation))
                    continue;
                var keyData = ResolveKeyData(table, context.Rows[i].Data, result: null, operation);
                if (RecordOf(context.Model!, table, context.UserContext, config, operation, keyData, before, isDelete ? null : image) is { } record)
                    records.Add(record);
            }

            if (records.Count > 0)
                await HistoryTableWriter.WriteRunAsync(records, context, context.Dialect!.OrderedInsertReturningParameterLimit!.Value);
            return images;
        }

        /// <summary>One row of a run as it was stored before and after its write; null where there was no row.</summary>
        internal sealed record RowImages(IReadOnlyDictionary<string, object?>? Before, IReadOnlyDictionary<string, object?>? After);

        private static IReadOnlyDictionary<string, object?> WithoutVersion(IReadOnlyDictionary<string, object?> image)
            => image.Where(c => c.Key != MutationCommandExecutor.StoredRowVersion)
                .ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase);

        private static Task<List<IReadOnlyDictionary<string, object?>>> LoadVersionedAsync(
            MutationSetContext context, HistoryConfig config, IReadOnlyList<IReadOnlyDictionary<string, object?>> keys, bool forUpdate)
            => MutationCommandExecutor.LoadRowsByKeys(
                context.Connection, context.Transaction, context.Dialect!, context.Table, context.Table.KeyColumns.ToList(),
                ReadColumns(context.Table, config).Append(MutationCommandExecutor.StoredRowVersion).ToList(),
                keys, context.Dialect!.OrderedInsertReturningParameterLimit!.Value, context.CancellationToken,
                forUpdate ? (context.Dialect.UpdateLockTableHint, context.Dialect.UpdateLockClause) : default);

        /// <summary>
        /// The record of one change that <paramref name="config"/> records, or null for an update
        /// that moved no tracked column.
        /// </summary>
        private static HistoryRecord? RecordOf(
            IDbModel model, IDbTable table, IDictionary<string, object?> userContext, HistoryConfig config,
            MutationType operation, Dictionary<string, object?> keyData,
            IReadOnlyDictionary<string, object?>? before, IReadOnlyDictionary<string, object?>? after)
        {
            var trackedColumns = RecordedColumns(table, config);
            var changedColumns = ChangedColumns(operation, trackedColumns, before, after);

            // An update that moved no TRACKED column is not a change this table records — the
            // point of history-columns is to keep that noise out of the trail.
            if (operation == MutationType.Update && changedColumns.Count == 0)
                return null;

            // A tenant-filtered table carries its tenant scope value on the record: the
            // row's stored scope, the after-image on insert/update, the before-image on
            // delete — copied even when history-columns narrows the tenant column out of
            // the recorded images.
            var scopeColumn = HistoryConfig.ResolveTenantScopeColumn(table);
            var scopeRow = (operation == MutationType.Delete ? before : after)!;
            var scopeValue = scopeColumn is null ? null : Lookup(scopeRow, scopeColumn);

            return new HistoryRecord(
                table,
                RecordedKey(model.TypeMapper, table, keyData, before ?? after),
                operation,
                AuditMutationTransformer.ResolveActor(model, userContext),
                DateTime.UtcNow,
                before is null ? null : Project(before, trackedColumns),
                after is null ? null : Project(after, trackedColumns),
                changedColumns,
                scopeColumn,
                scopeValue)
            {
                AutoFilterValues = HistoryAutoFilterScope.For(model, table).ValuesOf(scopeRow),
            };
        }

        /// <summary>
        /// Erases rows of <paramref name="table"/> that went with the row <paramref name="context"/> deleted, each
        /// given by its key and tenant column as stored. The built-in writer takes them together, a host's own one by one.
        /// </summary>
        internal async ValueTask EraseRowsAsync(
            MutationObserverContext context, IDbTable table, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
        {
            var scopeColumn = HistoryConfig.ResolveTenantScopeColumn(table);
            var erasures = rows.Select(row => ErasureOf(
                context, table, table.KeyColumns.ToDictionary(key => key.ColumnName, key => row[key.ColumnName], StringComparer.OrdinalIgnoreCase),
                scopeColumn, scopeColumn is null ? null : row[scopeColumn])).ToList();
            var writer = ResolveWriter(context.Model!, table);
            if (writer is HistoryTableWriter)
            {
                await HistoryTableWriter.EraseRowsAsync(erasures, context);
                return;
            }
            foreach (var erasure in erasures)
                await writer.EraseAsync(erasure, context with
                {
                    Table = table,
                    Data = erasure.Key.ToDictionary(StringComparer.OrdinalIgnoreCase),
                    Result = 1,
                    AffectedRows = 1,
                    MutationState = MutationObserverContext.NewMutationState(),
                });
        }

        private static HistoryRecord ErasureOf(
            MutationObserverContext context, IDbTable table, Dictionary<string, object?> key, string? scopeColumn, object? scopeValue)
            => new(table, RecordedKey(context.Model!.TypeMapper, table, key), MutationType.Delete,
                AuditMutationTransformer.ResolveActor(context.Model, context.UserContext),
                DateTime.UtcNow, Before: null, After: null, Array.Empty<string>(), scopeColumn, scopeValue);

        // The row is still there, so its entry is scoped by the row's own stored values.
        private static async ValueTask<HistoryRecord> ClearOfAsync(
            MutationObserverContext context, Dictionary<string, object?> key, IReadOnlyList<string> columns)
        {
            var scopeColumn = HistoryConfig.ResolveTenantScopeColumn(context.Table);
            var row = await MutationCommandExecutor.LoadRowByKey(
                          context.Connection!, context.Transaction, context.Dialect!, context.Table,
                          key.Keys.Concat(HistoryAutoFilterScope.SourceColumns(context.Table)).Concat(scopeColumn is null ? [] : new[] { scopeColumn })
                              .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                          key, cancellationToken: context.CancellationToken)
                      ?? throw new BifrostExecutionError(
                          $"The change-history writer could not read back the row it just cleared in '{Qualify(context.Table)}'.");
            return new HistoryRecord(
                context.Table, RecordedKey(context.Model!.TypeMapper, context.Table, key, row), MutationType.Update,
                Actor: null, DateTime.UtcNow, Before: null, After: null, columns,
                scopeColumn, scopeColumn is null ? null : Lookup(row, scopeColumn))
            {
                AutoFilterValues = HistoryAutoFilterScope.For(context.Model, context.Table).ValuesOf(row),
            };
        }

        // The tenant scope value for an erasure tombstone: the purge synthesizes a per-tenant
        // system context carrying the tenant claim under the model's resolved tenant-context
        // key, and the tracked row was scoped to exactly that tenant, so the claim IS the
        // trail scope value.
        private static object? ResolveErasureScopeValue(MutationObserverContext context)
        {
            var key = TenantFilterTransformer.ResolveTenantContextKey(context.Model!);
            return context.UserContext.TryGetValue(key, out var value) ? value : null;
        }

        /// <summary>
        /// Whether the declared operation MIGHT need recording. An upsert is driven
        /// through the pipeline as an Update but may turn out to be an insert (the
        /// insert-flip in the post-write phase), so an update on an insert-recording
        /// table must still reach capture; the actual operation is re-checked against
        /// the config once the flip has decided what really happened.
        /// </summary>
        private static bool MayRecord(HistoryConfig config, MutationType declared)
            => config.Records(declared)
               || (declared == MutationType.Update && config.Records(MutationType.Insert));

        /// <summary>
        /// The capture this mutation's pre-write phase left behind — which may legitimately
        /// hold no row (an upsert that inserted). Its ABSENCE, on the other hand, means the
        /// write path never ran that phase at all, so recording would invent a before-image
        /// the writer never read. Fail closed: a trail with a fabricated pre-image is worse
        /// than a rejected write.
        /// </summary>
        internal static IReadOnlyDictionary<string, object?>? GetCapturedBeforeImage(MutationObserverContext context)
            => RequireCapturedBeforeImage(context).Row;

        private static BeforeImage RequireCapturedBeforeImage(MutationObserverContext context)
        {
            if (!context.MutationState.TryGetValue(BeforeImageKey, out var captured)
                || captured is not BeforeImage image)
                throw new BifrostExecutionError(
                    $"No before-image was captured for the {context.MutationType.ToString().ToLowerInvariant()} of " +
                    $"'{Qualify(context.Table)}', which records change history. Refusing to record a change without " +
                    "the row it replaced.");

            return image;
        }

        /// <summary>
        /// The columns whose changes are recorded: the <c>history-columns</c> allow-list, or
        /// every column of the table when the key is omitted. Names are DB column names.
        /// </summary>
        private static IReadOnlyList<string> TrackedColumns(IDbTable table, HistoryConfig config)
            => config.TracksAllColumns
                ? table.Columns.Select(c => c.ColumnName).ToList()
                : config.TrackedColumns;

        // The tracked columns a record names: a blind-index column is derived from its encrypted
        // source and served to no caller, so no image or changed-column list holds it.
        private static IReadOnlyList<string> RecordedColumns(IDbTable table, HistoryConfig config)
        {
            var tracked = TrackedColumns(table, config);
            var blindIndexes = BlindIndexColumns.TargetsOf(table);
            return blindIndexes.Count == 0 ? tracked : tracked.Where(c => !blindIndexes.Contains(c)).ToList();
        }

        // Read the tracked columns plus the key — so the images carry the row's identity
        // even when history-columns narrows away the key column — plus the tenant scope
        // and auto-filter columns, so the trail row can materialize the row's scope values
        // even when history-columns narrows those columns out of the images. Blind-index
        // columns stay: a deferred undo restores the whole row from the captured image.
        private static IReadOnlyCollection<string> ReadColumns(IDbTable table, HistoryConfig config)
        {
            var columns = new List<string>(TrackedColumns(table, config));
            var seen = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
            foreach (var key in table.KeyColumns.Select(k => k.ColumnName))
            {
                if (seen.Add(key))
                    columns.Add(key);
            }

            var scopeColumn = HistoryConfig.ResolveTenantScopeColumn(table);
            if (scopeColumn is not null && seen.Add(scopeColumn))
                columns.Add(scopeColumn);
            columns.AddRange(HistoryAutoFilterScope.SourceColumns(table).Where(seen.Add));

            return columns;
        }

        /// <summary>
        /// The tracked columns that actually moved. An INSERT reports everything it stored,
        /// a DELETE everything it removed, and an UPDATE only the columns whose value
        /// differs between the two stored images.
        /// </summary>
        private static IReadOnlyList<string> ChangedColumns(
            MutationType mutationType,
            IReadOnlyList<string> trackedColumns,
            IReadOnlyDictionary<string, object?>? before,
            IReadOnlyDictionary<string, object?>? after)
        {
            if (mutationType == MutationType.Insert)
                return trackedColumns.Where(c => after!.ContainsKey(c)).ToList();

            if (mutationType == MutationType.Delete)
                return trackedColumns.Where(c => before!.ContainsKey(c)).ToList();

            return trackedColumns
                .Where(c => !ValuesEqual(Lookup(before!, c), Lookup(after!, c)))
                .ToList();
        }

        private static object? Lookup(IReadOnlyDictionary<string, object?> row, string column)
            => row.TryGetValue(column, out var value) ? value : null;

        // Both images are read from the same table through the same reader, so a column's
        // values share a CLR type and Equals compares them faithfully. Arrays and other collections
        // are the exception: reference equality would report every such column as changed.
        private static bool ValuesEqual(object? left, object? right)
        {
            if (left is null || right is null)
                return left is null && right is null;

            if (left is byte[] leftBytes && right is byte[] rightBytes)
                return leftBytes.AsSpan().SequenceEqual(rightBytes);

            if (left is System.Collections.ICollection leftItems && right is System.Collections.ICollection rightItems)
                return leftItems.Count == rightItems.Count
                       && SameShape(left, right)
                       && leftItems.Cast<object?>().Zip(rightItems.Cast<object?>()).All(pair => ValuesEqual(pair.First, pair.Second));

            return Equals(left, right);
        }

        // {{1,2}} and {{1},{2}} hold the same items.
        private static bool SameShape(object left, object right)
        {
            if (left is not Array leftArray || right is not Array rightArray)
                return true;
            return leftArray.Rank == rightArray.Rank
                   && Enumerable.Range(0, leftArray.Rank).All(d => leftArray.GetLength(d) == rightArray.GetLength(d));
        }

        private static IReadOnlyDictionary<string, object?> Project(
            IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> columns)
            => columns
                .Where(row.ContainsKey)
                .ToDictionary(c => c, c => row[c], StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The row's primary-key values, for the WHERE predicate and the recorded
        /// <c>entity_id</c>. On an INSERT with a database-generated single-column key the
        /// client supplied no value, so it is taken from the write result (the returned
        /// identity). A key that still cannot be resolved fails the mutation: a history row
        /// that cannot name its row is unusable, and a composite key with a generated
        /// component is not supported (the same limit the outbox writer carries).
        /// </summary>
        private static Dictionary<string, object?> ResolveKeyData(
            IDbTable table, IDictionary<string, object?> data, object? result, MutationType mutationType)
        {
            var keyColumns = table.KeyColumns.ToList();
            var keyData = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            foreach (var column in keyColumns)
            {
                var name = column.ColumnName;
                if (data.TryGetValue(name, out var value) && value is not null)
                {
                    keyData[name] = value;
                    continue;
                }

                if (mutationType == MutationType.Insert && keyColumns.Count == 1 && result is not null)
                {
                    keyData[name] = result;
                    continue;
                }

                throw new BifrostExecutionError(
                    $"The change-history writer could not resolve primary-key column '{name}' of " +
                    $"'{Qualify(table)}'. Refusing to record a change that cannot name its row.");
            }

            return keyData;
        }

        /// <summary>
        /// The key as the trail records it: each value in its column's canonical form
        /// (<see cref="KeyValueCanonicalizer"/>), so the serialized <c>entity_id</c> names the row
        /// the same way whichever surface wrote it. The positional <c>_primaryKey</c> argument
        /// arrives as strings, and without this one row's trail held both <c>{"id":5}</c> and
        /// <c>{"id":"5"}</c>; an erasure keyed by the typed row then missed the string-keyed rows
        /// and left their PII images behind. Only the recorded copy is converted: the row reads
        /// keep the values the write bound.
        /// <para>A text key can find its row under several spellings (<c>m1</c> for <c>M1</c>, <c>M1</c> for a
        /// padded <c>CHAR</c>), as its collation decides. The trail takes the one in <paramref name="image"/>, the
        /// row as it was read for the entry anyway, so nothing here needs to know the collation.</para>
        /// </summary>
        internal static Dictionary<string, object?> RecordedKey(
            ITypeMapper typeMapper, IDbTable table, Dictionary<string, object?> keyData, IReadOnlyDictionary<string, object?>? image = null)
        {
            var recorded = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in table.KeyColumns)
            {
                var name = column.ColumnName;
                var stored = image is null ? null : KeyValueCanonicalizer.Canonicalize(typeMapper, column, Lookup(image, name));
                // Numbers and booleans have one spelling, and a provider's own type may not serialize: the caller's value then.
                recorded[name] = stored is string or Guid or byte[]
                    ? stored
                    : KeyValueCanonicalizer.Canonicalize(typeMapper, column, keyData[name]);
            }
            return recorded;
        }

        /// <summary>
        /// The mutation's full primary key, or null when it does not carry one — the signal
        /// that the write is predicate-scoped rather than row-scoped.
        /// </summary>
        private static Dictionary<string, object?>? TryBuildKeyData(
            IDbTable table, IDictionary<string, object?> data)
        {
            var keyData = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in table.KeyColumns)
            {
                if (!data.TryGetValue(column.ColumnName, out var value) || value is null)
                    return null;
                keyData[column.ColumnName] = value;
            }

            return keyData.Count > 0 ? keyData : null;
        }

        private static string Qualify(IDbTable table) => $"{table.TableSchema}.{table.DbName}";
    }
}
