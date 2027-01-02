using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Modules.Cdc;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>Replays one held change set through the normal mutation pipeline.</summary>
public sealed class DeferredUndoEngine
{
    private const string Held = "held";
    private const string Undone = "undone";
    private const string Partial = "partial";
    private const string Undoing = "undoing";
    private const string Released = "released";

    /// <summary>
    /// The one wire text of an undo refused because the caller may not write a table the change
    /// set touches. It names no table, so it says nothing about what the set holds.
    /// </summary>
    internal const string WriteDeniedMessage = "The caller may not undo this deferred change set.";
    /// <summary>
    /// How long an undo claim stays live without renewal. While a set is <c>undoing</c>,
    /// <c>reversed_at</c> holds the running claim's stamp; a resume may take the set over only
    /// once that stamp is older than this (the runner died). A live runner re-stamps before
    /// every inverse, so only a single inverse write longer than the lease can be overtaken.
    /// </summary>
    internal static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);
    private readonly IDbModel _model;
    private readonly IDbConnFactory _connections;
    private readonly IMutationIntentExecutor _mutations;
    private readonly Func<DateTimeOffset> _clock;
    private readonly string? _endpoint;

    /// <param name="endpoint">The endpoint whose model this is. Inverse writes run through the
    /// intent executor, which refuses an endpoint-less intent on a multi-endpoint host.</param>
    public DeferredUndoEngine(IDbModel model, IDbConnFactory connections, IMutationIntentExecutor mutations,
        Func<DateTimeOffset>? clock = null, string? endpoint = null)
    {
        _endpoint = endpoint;
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _mutations = mutations ?? throw new ArgumentNullException(nameof(mutations));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<DeferredUndoResult> UndoAsync(long changeSetId, IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default)
        => await UndoAsync(changeSetId, userContext, allowExpiredHeld: false, cancellationToken);

    internal async Task<DeferredUndoResult> RejectApprovalHoldAsync(long changeSetId,
        IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        => await UndoAsync(changeSetId, userContext, allowExpiredHeld: true, cancellationToken);

    private async Task<DeferredUndoResult> UndoAsync(long changeSetId, IDictionary<string, object?> userContext,
        bool allowExpiredHeld, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userContext);
        // Tenant scope first: a change set in another tenant answers exactly as a missing one,
        // before its state, expiry, or deltas can say anything about it.
        var tenant = CallerTenant(userContext);
        var changeSet = await LoadChangeSetAsync(changeSetId, tenant, cancellationToken);
        // Whole-set authorization, before the set's state answers anything and before any
        // statement that changes it: a caller who may not write every table in the set is
        // refused outright. Before, the claim, the per-row ACCESS_DENIED conflicts, the held-event
        // settlement and the terminal `partial` all ran, so any same-tenant caller without a grant
        // could make a colleague's change permanently un-undoable.
        var deltas = await LoadDeltasAsync(changeSetId, cancellationToken);
        await EnsureMayWriteEveryTableAsync(changeSetId, deltas, userContext, cancellationToken);
        if (string.Equals(changeSet.State, Undone, StringComparison.OrdinalIgnoreCase))
            return new DeferredUndoResult(changeSetId, 0, 0, true);
        var resuming = string.Equals(changeSet.State, Undoing, StringComparison.OrdinalIgnoreCase);
        var released = string.Equals(changeSet.State, Released, StringComparison.OrdinalIgnoreCase);
        if (!resuming && !released && !string.Equals(changeSet.State, Held, StringComparison.OrdinalIgnoreCase))
            throw new BifrostExecutionError("The deferred change set is not available for undo.");
        // Lifecycle is authoritative. A durable undo claim remains resumable after the
        // original window, and a released event must be compensatable after dispatch.
        // Only an ordinary, never-claimed held change is closed by expiry;
        // an authorized approval rejection remains compensatable while held.
        if (!allowExpiredHeld && !resuming && !released && changeSet.ExpiresAt <= _clock())
            throw new BifrostExecutionError("The deferred change set undo window has expired.");
        // Every runner holds a claim. A fresh one moves held/released to undoing; a resume
        // takes over an undoing set only when the previous claim's stamp went stale, so two
        // concurrent resumes cannot both replay the inverses: the loser gets CONFLICT.
        var claim = ClaimStamp();
        if (resuming)
        {
            if (!await TryTakeOverUndoAsync(changeSetId, tenant, claim, cancellationToken))
                throw UndoInProgress();
        }
        else if (!await TryClaimUndoAsync(changeSetId, tenant, changeSet.State, allowExpiredHeld, claim, cancellationToken))
            throw new BifrostExecutionError("The deferred change set is not available for undo.");
        // The runner whose claim lapsed may have finished a step since the deltas were read.
        if (resuming)
            deltas = await LoadDeltasAsync(changeSetId, cancellationToken);

        var undone = 0;
        var conflicts = new List<DeferredUndoConflict>();
        // Of two writes of one row in the set, the newer's id to the older's.
        var olderWrites = deltas.GroupBy(delta => delta.Row)
            .SelectMany(writes => writes.Zip(writes.Skip(1)))
            .ToDictionary(pair => pair.First.Id, pair => pair.Second.Id);
        var overwritten = olderWrites.Values.ToHashSet();
        var refusedRows = new HashSet<(string Table, string Pk)>();
        foreach (var loaded in deltas)
        {
            var delta = loaded;
            void Refuse(string reason)
            {
                conflicts.Add(new DeferredUndoConflict(delta.Table, delta.Pk, reason));
                refusedRows.Add(delta.Row);
            }

            // Renew the claim before each inverse; a runner that lost it stops here rather
            // than racing the new owner.
            claim = await RenewClaimAsync(changeSetId, claim, cancellationToken);
            if (delta.IsApplied)
            {
                undone++;
                continue;
            }
            // The step that undid the row's newer write gave the row a new token, and recorded it in this delta (DeferredReplay).
            if (overwritten.Contains(delta.Id) && !refusedRows.Contains(delta.Row))
                delta = (await LoadDeltasAsync(changeSetId, cancellationToken, delta.Id)).Single();
            if (delta.IsErased)
            {
                Refuse(BifrostExecutionError.ErasedCode);
                continue;
            }
            // A newer write of the row stands, so the row is not what this one left. Its token may still match: a
            // key taken by somebody else since starts its versions anew.
            if (refusedRows.Contains(delta.Row))
            {
                Refuse(BifrostExecutionError.ConflictCode);
                continue;
            }
            try
            {
                if (resuming && !overwritten.Contains(delta.Id) && !olderWrites.ContainsKey(delta.Id)
                    && await InverseAlreadyAppliedAsync(delta, cancellationToken))
                {
                    undone++;
                    continue;
                }
                if (string.Equals(delta.InverseOp, "delete", StringComparison.Ordinal)
                    && await IsStillReferencedAsync(delta, cancellationToken))
                {
                    Refuse(BifrostExecutionError.ForeignKeyViolationCode);
                    continue;
                }
                long? older = olderWrites.TryGetValue(delta.Id, out var id) ? id : null;
                var result = await _mutations.ExecuteAsync(ToInverseIntent(delta, DeferredReplay.Replaying(userContext, delta.Id, older), toWrite: true), cancellationToken);
                // Every inverse must report exactly one affected row. A null count
                // has no success semantics; zero includes policy/tenant narrowing,
                // and any other count means the addressed inverse was not singular.
                if (result.AffectedRows == 1)
                    undone++;
                else
                    Refuse(BifrostExecutionError.ConflictCode);
            }
            catch (BifrostExecutionError error) when (RowRefusalCode(error) is not null)
            {
                // The step's own transaction rolled back; the row keeps its current state.
                Refuse(RowRefusalCode(error)!);
            }
        }

        claim = await RenewClaimAsync(changeSetId, claim, cancellationToken);
        await SettleHeldEventsAsync(changeSetId, cancellationToken);
        await SetStateAsync(changeSetId, conflicts.Count == 0 ? Undone : Partial, claim, cancellationToken);
        return new DeferredUndoResult(changeSetId, undone, conflicts.Count, false) { Conflicts = conflicts };
    }

    /// <summary>
    /// The code of an error that refuses one row's inverse (<see cref="IsRowRefusal"/>), or null.
    /// An error the model declares in <c>db-refusal</c> is one too, under its declared code: it
    /// arrives here as the database raised it, before <see cref="DatabaseErrorMapping"/> answers.
    /// So is a value the column cannot store now, such as the null a MySQL zero date reads as, or a
    /// null in a column made NOT NULL since.
    /// </summary>
    private string? RowRefusalCode(BifrostExecutionError error)
        => DeclaredRefusals.FromPrefix(error, _model)?.ErrorCode
           ?? (IsRowRefusal(error) ? error.ErrorCode
               : BifrostExecutionError.IsUnstorableValue(error) ? BifrostExecutionError.InvalidValueCode
               : null);

    /// <summary>
    /// The error codes that refuse one row's inverse: the database or a rule said no to THIS
    /// row, and asking again gets the same answer until someone changes the data. Such a step is
    /// recorded as a conflict and the undo goes on to the next delta, ending <c>partial</c>.
    /// Every other failure (database unreachable, statement timeout, an unclassified database
    /// error, a malformed delta, cancellation) is not about the row: it propagates, the set stays
    /// <c>undoing</c>, and a later call resumes it. Before, only <c>CONFLICT</c> counted, so a
    /// foreign key that now has children, a check or a trigger refusal stopped the undo midway
    /// after earlier steps had committed, and every resume stopped on the same row again.
    /// A code the model declares (<see cref="BifrostExecutionError.IsDeclaredRefusal"/>) is a
    /// refusal of the row by definition.
    /// </summary>
    internal static bool IsRowRefusal(BifrostExecutionError error) => error.IsDeclaredRefusal || error.ErrorCode is
        BifrostExecutionError.ConflictCode
        or BifrostExecutionError.ForeignKeyViolationCode
        or BifrostExecutionError.CheckViolationCode
        or BifrostExecutionError.ExclusionViolationCode
        or BifrostExecutionError.ValidationFailedCode
        or BifrostExecutionError.AccessDeniedCode
        or BifrostExecutionError.ErasedCode
        or BifrostExecutionError.InvalidValueCode;

    /// <summary>
    /// Refuses the whole undo, with <see cref="WriteDeniedMessage"/> and <c>ACCESS_DENIED</c>, when
    /// any delta's inverse is a write the caller may not make on its table. It asks the
    /// table-level refusals the write path's own security transformers give before they read a
    /// row, for the inverse exactly as the engine will send it: <see cref="PolicyMutationTransformer"/>
    /// (<c>policy-actions</c> grants, column write-deny, <c>writable-values</c>, the self-deny
    /// user-id requirement), <see cref="TenantMutationTransformer"/> (the tenant claim, and a
    /// restored row's captured tenant) and the <c>policy-write-scope</c> claims
    /// (<see cref="WriteScope.ContextValues"/>, unless <see cref="WriteScope.Binds"/> lifts the
    /// scope). Both transformers are always registered (<c>WithBuiltInMutationTransformers</c>) and
    /// every profile keeps them, so the answer is the one the chain would give. It runs no
    /// statement.
    /// <para>Row-level scopes (<c>policy-row-scope</c>, the write scope over the stored row,
    /// auto-filter) are not judged here. A row outside them reads to the write path exactly like a
    /// row that is gone (a zero-row CONFLICT), so a pre-check could not refuse it without either
    /// telling the caller which rows exist or refusing an honest undo of a row someone has since
    /// deleted. Such a row stays the per-row conflict it was.</para>
    /// </summary>
    private async Task EnsureMayWriteEveryTableAsync(long changeSetId, IReadOnlyList<Delta> deltas,
        IDictionary<string, object?> userContext, CancellationToken cancellationToken)
    {
        var policy = new PolicyMutationTransformer();
        var tenantGuard = new TenantMutationTransformer();
        foreach (var delta in deltas)
        {
            var table = FindTable(delta.Table);
            // An erased row's values are gone, so its write is judged by its kind and the columns it would set.
            var intent = delta.IsErased ? null : ToInverseIntent(delta, userContext);
            var (mutationType, data) = intent is null ? ErasedInput(table, delta) : ChainInput(table, intent);
            var context = new MutationTransformContext
            {
                Model = _model,
                UserContext = userContext,
                RestoreSoftDeleted = intent?.Restore is { IsSoftDeleted: true },
                RestoreHardDeleted = intent?.Restore is { IsSoftDeleted: false },
                CancellationToken = cancellationToken,
            };
            string? refusal;
            try
            {
                refusal = await DeferredUndoWriteCheck.RefusalAsync(policy, table, mutationType, data, context)
                    ?? await DeferredUndoWriteCheck.RefusalAsync(tenantGuard, table, mutationType, data, context);
                if (refusal is null && WriteScope.Binds(table, userContext))
                    WriteScope.ContextValues(_model, table, WriteScope.Resolve(_model, table), userContext);
            }
            catch (BifrostExecutionError error) when (error.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            {
                refusal = error.Message;
            }
            if (refusal is not null)
                throw BifrostErrorSink.Sanitized(WriteDeniedMessage,
                    $"Deferred undo of change set {changeSetId} refused before any write: the caller may not {mutationType} " +
                    $"'{table.TableSchema}.{table.DbName}' ({refusal}).",
                    nameof(DeferredUndoEngine), BifrostExecutionError.AccessDeniedCode);
        }
    }

    /// <summary>
    /// The mutation type and data the chain sees for an inverse intent, shaped as
    /// <see cref="MutationIntentExecutor"/> shapes them: a soft-delete restore is an update over
    /// the split key and SET columns, a hard-delete restore an insert of its data, an inverse
    /// delete a delete of its data with the key merged in.
    /// </summary>
    private static (MutationType, Dictionary<string, object?>) ChainInput(IDbTable table, MutationIntent intent)
    {
        if (intent.Restore is { IsSoftDeleted: true })
            return (MutationType.Update, MutationArgumentBinder.SplitProperties(table, intent.Data, intent.PrimaryKey).data);
        if (intent.Action == MutationIntentAction.Restore)
            return (MutationType.Insert, new Dictionary<string, object?>(intent.Data, StringComparer.OrdinalIgnoreCase));
        var data = new Dictionary<string, object?>(intent.Data, StringComparer.OrdinalIgnoreCase);
        if (MutationArgumentBinder.ResolvePrimaryKey(table, intent.PrimaryKey) is { } key)
            foreach (var (name, value) in key)
                data[name] = value;
        return (MutationType.Delete, data);
    }

    /// <summary>
    /// The mutation type and columns of the inverse an erased row's delta had: an image holds every column. The values
    /// are gone, so a column with <c>writable-values</c> stands in with one of them and is judged by its grants alone.
    /// </summary>
    private static (MutationType, Dictionary<string, object?>) ErasedInput(IDbTable table, Delta delta)
    {
        var token = table.GetMetadataValue(MetadataKeys.Concurrency.Token);
        if (delta.Op == "insert")
        {
            var key = new Dictionary<string, object?>(DeserializeObject(delta.Pk, "primary key"), StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(token))
                key[token] = null;
            return (MutationType.Delete, key);
        }
        var isUpdate = delta.Op == "update";
        var writable = PolicyConfigCollector.FromTable(table).WritableValues;
        var data = table.Columns
            .Where(column => (!column.IsComputed || (isUpdate && string.Equals(column.ColumnName, token, StringComparison.OrdinalIgnoreCase)))
                && !(isUpdate && (column.IsIdentity || table.KeyColumns.Contains(column))))
            .ToDictionary(
                column => column.ColumnName,
                column => (object?)(writable.TryGetValue(column.DbName, out var values) ? values.FirstOrDefault() : null),
                StringComparer.OrdinalIgnoreCase);
        return (isUpdate ? MutationType.Update : MutationType.Insert, data);
    }

    /// <param name="toWrite">The intent is for the executor; without it the data is plain values, as a single transformer reads them.</param>
    private MutationIntent ToInverseIntent(Delta delta, IDictionary<string, object?> userContext, bool toWrite = false)
    {
        var table = FindTable(delta.Table);
        var key = DeserializeObject(delta.Pk, "primary key");
        var restoringSoftDeletedRow = string.Equals(delta.Op, "update", StringComparison.Ordinal);
        var data = delta.InverseOp switch
        {
            // The inverse of an insert matches its row by the primary key and the recorded
            // concurrency token (added below), never by the rest of the stored image: every
            // image column became an equality test, and `col = NULL` matches nothing, so any
            // NULL column turned the undo into a false conflict. The token is the drift
            // contract `deferrable` requires; every write through BifrostQL advances it.
            "delete" => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
            "restore" => DeserializeObject(delta.BeforeImage, "before image"),
            _ => throw new BifrostExecutionError("The deferred delta has an invalid inverse operation."),
        };
        if (delta.InverseOp != "restore" || restoringSoftDeletedRow)
        {
            foreach (var (name, _) in key)
                data.Remove(name);
        }

        var token = table.GetMetadataValue(MetadataKeys.Concurrency.Token);
        if (!string.IsNullOrWhiteSpace(token))
        {
            // An inserted or updated row still exists at undo time, so its inverse
            // must guard against the stored post-write version. A deleted row has no
            // target to guard; its restore carries the captured pre-delete version.
            var tokenImage = delta.Op switch
            {
                "insert" or "update" => DeserializeObject(delta.AfterImage, "post-write image"),
                "delete" => data,
                _ => throw new BifrostExecutionError("The deferred delta has an invalid operation."),
            };
            if (!tokenImage.TryGetValue(token, out var version))
                throw new BifrostExecutionError("The deferred delta is missing its captured concurrency token.");
            data[token] = version;
        }
        if (delta.InverseOp == "restore")
        {
            RemoveColumnsTheDatabaseFills(table, delta, data, restoringSoftDeletedRow, token);
            RemoveZeroDates(table, delta, data, restoringSoftDeletedRow);
        }

        // The captured image holds the file references the row itself held.
        if (toWrite)
            Storage.FilePointerGuard.TrustStored(table, data);

        return new MutationIntent
        {
            // Schema-qualified: a bare DbName is ambiguous when another schema holds the same name.
            Table = $"{table.TableSchema}.{table.DbName}",
            Endpoint = _endpoint,
            Action = delta.InverseOp switch
            {
                "delete" => MutationIntentAction.Delete,
                "restore" => MutationIntentAction.Restore,
                _ => throw new BifrostExecutionError("The deferred delta has an invalid inverse operation."),
            },
            // The undo engine is the only holder of the restore capability; an
            // inverse delete carries none.
            Restore = delta.InverseOp == "restore"
                ? MutationRestoreCapability.For(restoringSoftDeletedRow)
                : null,
            Data = data,
            PrimaryKey = delta.InverseOp == "restore" && !restoringSoftDeletedRow
                ? null
                : table.KeyColumns.Select(column =>
                    key.TryGetValue(column.ColumnName, out var value)
                        ? value
                        : throw new BifrostExecutionError("The deferred delta is missing a primary-key value.")).ToArray(),
            UserContext = userContext,
            // Replays a captured row image, which carries hidden columns the original write stamped.
            HiddenColumnWrite = HiddenColumnWrite.Granted,
        };
    }

    /// <summary>
    /// Takes out of a restore the captured columns the database fills itself, which it refuses to
    /// be given: a computed column or row version, and in an update a generated number the write
    /// left alone (SQL Server and PostgreSQL's <c>GENERATED ALWAYS</c> let no update set one; where
    /// a client could change it, the old number is restored). A re-inserted row keeps its numbers.
    /// An update keeps its token: that is its guard, and <see cref="ConcurrencyMutationTransformer"/>
    /// takes a row version out of the SET.
    /// </summary>
    private static void RemoveColumnsTheDatabaseFills(
        IDbTable table, Delta delta, Dictionary<string, object?> data, bool isUpdate, string? token)
    {
        var after = isUpdate && delta.AfterImage is not null ? DeserializeObject(delta.AfterImage, "post-write image") : null;
        foreach (var column in table.Columns)
        {
            var name = column.ColumnName;
            var isFilled = column.IsComputed
                ? !(isUpdate && string.Equals(name, token, StringComparison.OrdinalIgnoreCase))
                : column.IsIdentity && after is not null
                    && data.TryGetValue(name, out var before) && after.TryGetValue(name, out var written) && Equals(before, written);
            if (isFilled)
                data.Remove(name);
        }
    }

    /// <summary>
    /// Takes a zero date out of a restore. The image holds null for it, which its NOT NULL column
    /// refuses. An update leaves out a column that read null before and after the write, so it
    /// keeps what it holds. A re-inserted row gets the NOT NULL column's declared default, the zero
    /// date, unless the server's sql_mode refuses it; a nullable column gets NULL, which reads the
    /// same. An update that replaced a zero date keeps its null. A refused row is reported as a conflict.
    /// </summary>
    private static void RemoveZeroDates(IDbTable table, Delta delta, Dictionary<string, object?> data, bool isUpdate)
    {
        var after = isUpdate ? DeserializeObject(delta.AfterImage, "post-write image") : null;
        foreach (var name in data.Where(pair => pair.Value is null).Select(pair => pair.Key).ToList())
        {
            if (after is null
                    ? table.ColumnLookup.TryGetValue(name, out var column) && column is { MayHoldZeroDate: true, IsNullable: false }
                    : after.TryGetValue(name, out var written) && written is null)
                data.Remove(name);
        }
    }

    private IDbTable FindTable(string name) => ModelTableReference.Find(_model, name)
        ?? throw new BifrostExecutionError("The deferred delta target table is unavailable.");

    /// <summary>
    /// The caller's tenant, read under the model's tenant-context key, the same key the tenant
    /// transformers scope writes by and the change-set hook stamps <c>tenant</c> from.
    /// </summary>
    private string? CallerTenant(IDictionary<string, object?> userContext)
        => TenantFilterTransformer.ReadTenantValue(_model, userContext);

    /// <summary>
    /// The change set's tenant must equal the caller's (both null on a host without tenants).
    /// Without this, an outsider's undo still settled the owner's held events (suppressed or
    /// compensated) and moved the set to <c>partial</c>, even though every inverse write was
    /// tenant-narrowed to zero rows.
    /// </summary>
    private string TenantPredicate(DbCommand command, string? tenant)
    {
        var column = _connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Tenant);
        if (tenant is null)
            return $"{column} IS NULL";
        Add(command, "@tenant", tenant);
        return $"{column}=@tenant";
    }

    private async Task<ChangeSet> LoadChangeSetAsync(long id, string? tenant, CancellationToken cancellationToken)
    {
        var table = FindTable(MetadataKeys.Deferred.ChangeSet.Table);
        await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.State)}, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.UndoWindowExpiresAt)} FROM {_connections.Dialect.TableReference(table.TableSchema, table.DbName)} WHERE {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Id)} = @id AND {TenantPredicate(command, tenant)}";
        Add(command, "@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new BifrostExecutionError("The deferred change set was not found.");
        return new ChangeSet(reader.GetString(0), DeferredTimestamp.ReadUtc(reader.GetValue(1)));
    }

    // Newest first: inverses replay in reverse write order, so a child row written after
    // its parent (TreeSync, a batch) is removed before the parent it references. Oldest
    // first deletes the parent while the child still points at it, and that FK error is
    // not a CONFLICT, so the set would stay `undoing` and fail the same way on every resume.
    private async Task<IReadOnlyList<Delta>> LoadDeltasAsync(long changeSetId, CancellationToken cancellationToken, long? onlyDelta = null)
    {
        var table = FindTable(MetadataKeys.Deferred.ChangeSetDelta.Table);
        var rows = new List<Delta>();
        await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.Id)}, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.Table)}, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.Pk)}, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.Op)}, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.InverseOp)}, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.BeforeImage)}, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.AfterImage)} FROM {_connections.Dialect.TableReference(table.TableSchema, table.DbName)} WHERE {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.ChangeSetId)} = @id{(onlyDelta is null ? "" : $" AND {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSetDelta.Column.Id)} = @delta")} ORDER BY {_connections.Dialect.EscapeIdentifier("id")} DESC";
        Add(command, "@id", changeSetId);
        if (onlyDelta is not null)
            Add(command, "@delta", onlyDelta);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (op, inverse) = (reader.GetString(3), reader.GetString(4));
            var isApplied = inverse == DeferredReplay.Applied;
            rows.Add(new Delta(Convert.ToInt64(reader.GetValue(0)), reader.GetString(1), reader.GetString(2), op,
                isApplied ? DeferredDeltaMutationHook.InverseOperation(op) : inverse,
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), isApplied));
        }
        return rows;
    }

    private async Task SetStateAsync(long id, string state, DateTimeOffset claim, CancellationToken cancellationToken)
    {
        var table = FindTable(MetadataKeys.Deferred.ChangeSet.Table);
        await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {_connections.Dialect.TableReference(table.TableSchema, table.DbName)} SET {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.State)} = @state, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.ReversedAt)} = @at WHERE {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Id)} = @id AND {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.State)}=@undoing AND {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.ReversedAt)}=@claim";
        Add(command, "@state", state); Add(command, "@at", _clock()); Add(command, "@id", id); Add(command, "@undoing", Undoing); Add(command, "@claim", claim);
        // Zero rows: another resume took the claim over and owns finalization.
        if (await command.ExecuteCountedWriteAsync(_connections.Dialect, cancellationToken) != 1) throw UndoInProgress();
    }

    private async Task<bool> TryClaimUndoAsync(long id, string? tenant, string expectedState, bool allowExpiredHeld,
        DateTimeOffset claim, CancellationToken cancellationToken)
    {
        var table = FindTable(MetadataKeys.Deferred.ChangeSet.Table);
        await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
        await using var command = connection.CreateCommand();
        var expiryGuard = !allowExpiredHeld && string.Equals(expectedState, Held, StringComparison.OrdinalIgnoreCase)
            ? $" AND {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.UndoWindowExpiresAt)}>@now"
            : string.Empty;
        command.CommandText = $"UPDATE {_connections.Dialect.TableReference(table.TableSchema, table.DbName)} SET {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.State)}=@undoing, {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.ReversedAt)}=@claim WHERE {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Id)}=@id AND {TenantPredicate(command, tenant)} AND {_connections.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.State)}=@expected{expiryGuard}";
        Add(command, "@undoing", Undoing); Add(command, "@claim", claim); Add(command, "@id", id); Add(command, "@expected", expectedState);
        if (!allowExpiredHeld && string.Equals(expectedState, Held, StringComparison.OrdinalIgnoreCase)) Add(command, "@now", _clock());
        return await command.ExecuteCountedWriteAsync(_connections.Dialect, cancellationToken) == 1;
    }

    /// <summary>
    /// Takes over an <c>undoing</c> set whose claim is stale (or predates claim stamps). One
    /// conditional UPDATE: of two concurrent resumes the database lets exactly one match, since
    /// the winner's fresh stamp no longer satisfies the staleness predicate.
    /// </summary>
    private async Task<bool> TryTakeOverUndoAsync(long id, string? tenant, DateTimeOffset claim,
        CancellationToken cancellationToken)
    {
        var table = FindTable(MetadataKeys.Deferred.ChangeSet.Table);
        var d = _connections.Dialect;
        var reversedAt = d.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.ReversedAt);
        await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {d.TableReference(table.TableSchema, table.DbName)} SET {reversedAt}=@claim WHERE {d.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Id)}=@id AND {TenantPredicate(command, tenant)} AND {d.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.State)}=@undoing AND ({reversedAt} IS NULL OR {reversedAt}<@staleBefore)";
        Add(command, "@claim", claim); Add(command, "@id", id); Add(command, "@undoing", Undoing); Add(command, "@staleBefore", claim - ClaimLease);
        return await command.ExecuteCountedWriteAsync(_connections.Dialect, cancellationToken) == 1;
    }

    /// <summary>
    /// Re-stamps this runner's claim, conditional on still holding it, and returns the stamp it
    /// now holds. Throws CONFLICT when another resume took the set over.
    /// </summary>
    private async Task<DateTimeOffset> RenewClaimAsync(long id, DateTimeOffset claim, CancellationToken cancellationToken)
    {
        var renewed = ClaimStamp();
        if (renewed < claim)
            renewed = claim;
        var table = FindTable(MetadataKeys.Deferred.ChangeSet.Table);
        var d = _connections.Dialect;
        var reversedAt = d.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.ReversedAt);
        await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {d.TableReference(table.TableSchema, table.DbName)} SET {reversedAt}=@renewed WHERE {d.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Id)}=@id AND {d.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.State)}=@undoing AND {reversedAt}=@claim";
        Add(command, "@renewed", renewed); Add(command, "@id", id); Add(command, "@undoing", Undoing); Add(command, "@claim", claim);
        if (await command.ExecuteCountedWriteAsync(_connections.Dialect, cancellationToken) != 1)
            throw UndoInProgress();
        return renewed;
    }

    /// <summary>
    /// A claim stamp: the clock in UTC, truncated to whole seconds so it is exactly
    /// representable in every store column type and the equality checks guarding renewal and
    /// finalization compare the value as written.
    /// </summary>
    private DateTimeOffset ClaimStamp()
    {
        var now = _clock().ToUniversalTime();
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    private static BifrostExecutionError UndoInProgress() =>
        new("The deferred change set undo is already in progress.") { ErrorCode = BifrostExecutionError.ConflictCode };

    /// <summary>
    /// Whether the row already is what this delta's inverse makes it, for a step that carries no record of having run:
    /// one an earlier version ran, or a row somebody put back by hand. It can tell only for the set's one write of a row. Of
    /// several, an older image may equal the row while newer steps are still to run.
    /// </summary>
    private async Task<bool> InverseAlreadyAppliedAsync(Delta delta, CancellationToken cancellationToken)
    {
        var table = FindTable(delta.Table);
        var key = DeserializeObject(delta.Pk, "primary key");
        var d = _connections.Dialect;
        await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
        await using var command = connection.CreateCommand();
        var predicates = new List<string>();
        foreach (var column in table.KeyColumns)
        {
            predicates.Add($"{d.EscapeIdentifier(column.ColumnName)}={DbParameterBinder.ComparisonPlaceholder(d, "@" + column.ColumnName, column.ParameterDataType, key[column.ColumnName])}");
            Add(command, "@" + column.ColumnName, key[column.ColumnName]);
        }
        command.CommandText = $"SELECT * FROM {d.TableReference(table.TableSchema, table.DbName)} WHERE {string.Join(" AND ", predicates)}";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return string.Equals(delta.InverseOp, "delete", StringComparison.Ordinal);
        if (!string.Equals(delta.InverseOp, "restore", StringComparison.Ordinal))
            return false;
        // The before image is the JSON of the values the history capture read off this same
        // provider, so the stored value serialized the same way must reproduce it exactly.
        // Comparing Convert.ToString of the value with the JSON value instead differed for
        // datetime ("12/31/9999 ..." vs ISO), decimal (scale), uuid, binary (base64) and
        // culture-formatted numbers, so a resume replayed a reversed row and reported a
        // false CONFLICT.
        if (string.IsNullOrWhiteSpace(delta.BeforeImage))
            throw new BifrostExecutionError("The deferred delta is missing its before image.");
        var desired = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(delta.BeforeImage)
            ?? throw new BifrostExecutionError("The deferred delta has an invalid before image.");
        var token = table.GetMetadataValue(MetadataKeys.Concurrency.Token);
        foreach (var pair in desired)
        {
            // The restore does not write these: the token advances, and the database fills the others anew.
            if (string.Equals(pair.Key, token, StringComparison.OrdinalIgnoreCase)
                || (table.ColumnLookup.TryGetValue(pair.Key, out var column) && column.IsComputed)) continue;
            var ordinal = reader.GetOrdinal(pair.Key);
            var actual = DbCell.ReadOrNull(reader, ordinal);
            if (!string.Equals(JsonSerializer.Serialize(actual), pair.Value.GetRawText(), StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>
    /// True when a row of any table holding a foreign key to the inserted row still references it.
    /// Undoing an insert deletes the row, and the database would then cascade that delete (or set
    /// the reference to NULL) through rows written since: undoing a project import would delete
    /// the time entries tracked against it. The concurrency token cannot see that, because the
    /// project itself never changed. So the undo of an insert is refused, as a
    /// <c>FOREIGN_KEY_VIOLATION</c> conflict, while anything references the row. Rows the same
    /// change set inserted are no obstacle: inverses replay newest first, so they are already
    /// gone, unless their own undo was refused, in which case this one must be refused too.
    /// <para>Only foreign keys the model knows count (database constraints and declared
    /// app-schema keys, not name-based guesses), and only to tables in the model. The probe runs
    /// on its own connection just before the inverse delete, so a referencing row written in
    /// between is not seen.</para>
    /// </summary>
    private async Task<bool> IsStillReferencedAsync(Delta delta, CancellationToken cancellationToken)
    {
        var table = FindTable(delta.Table);
        var row = DeserializeObject(delta.AfterImage, "post-write image");
        var d = _connections.Dialect;
        foreach (var link in table.MultiLinks.Values)
        {
            if (link.RelationshipKind != TableLinkRelationshipKind.ForeignKey
                || !string.Equals(link.ParentTable.TableSchema, table.TableSchema, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(link.ParentTable.DbName, table.DbName, StringComparison.OrdinalIgnoreCase))
                continue;
            await using var connection = await WriteConnection.OpenAsync(_connections, cancellationToken);
            await using var command = connection.CreateCommand();
            var predicates = new List<string>();
            var nullReference = false;
            for (var i = 0; i < link.ChildIds.Count; i++)
            {
                // A NULL parent value is never referenced.
                if (!row.TryGetValue(link.ParentIds[i].ColumnName, out var value) || value is null)
                {
                    nullReference = true;
                    break;
                }
                var name = $"@ref{i}";
                predicates.Add($"{d.EscapeIdentifier(link.ChildIds[i].ColumnName)}={DbParameterBinder.ComparisonPlaceholder(d, name, link.ChildIds[i].ParameterDataType, value)}");
                Add(command, name, value);
            }
            if (nullReference)
                continue;
            command.CommandText = $"SELECT CASE WHEN EXISTS (SELECT 1 FROM {d.TableReference(link.ChildTable.TableSchema, link.ChildTable.DbName)} WHERE {string.Join(" AND ", predicates)}) THEN 1 ELSE 0 END";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1)
                return true;
        }
        return false;
    }

    private async Task SettleHeldEventsAsync(long changeSetId, CancellationToken cancellationToken)
    {
        var outboxName = _model.GetMetadataValue(MetadataKeys.Cdc.OutboxTable);
        var outbox = string.IsNullOrWhiteSpace(outboxName) ? null : ModelTableReference.Find(_model, outboxName);
        if (outbox is null || !outbox.Columns.Any(c => string.Equals(c.ColumnName, DeferredOutboxColumns.State, StringComparison.OrdinalIgnoreCase)))
            return;
        var d = _connections.Dialect;
        var table = d.TableReference(outbox.TableSchema, outbox.DbName);
        var (connection, transaction) = await WriteConnection.BeginAsync(_connections, cancellationToken);
        await using var closing = connection;
        await using var ending = transaction;
        var columns = new[] { MetadataKeys.Cdc.ColAggregate, MetadataKeys.Cdc.ColOp, MetadataKeys.Cdc.ColPayload, MetadataKeys.Cdc.ColTenant, MetadataKeys.Cdc.ColCreatedAt, MetadataKeys.Cdc.ColAttempts, MetadataKeys.Cdc.ColDead, DeferredOutboxColumns.State, DeferredOutboxColumns.ChangeSetId };
        await using (var compensate = connection.CreateCommand())
        {
            compensate.Transaction = transaction;
            compensate.CommandText = $"INSERT INTO {table} ({string.Join(",", columns.Select(d.EscapeIdentifier))}) SELECT {d.EscapeIdentifier(MetadataKeys.Cdc.ColAggregate)},@op,{d.EscapeIdentifier(MetadataKeys.Cdc.ColPayload)},{d.EscapeIdentifier(MetadataKeys.Cdc.ColTenant)},@now,0,@dead,@pending,{d.EscapeIdentifier(DeferredOutboxColumns.ChangeSetId)} FROM {table} WHERE {d.EscapeIdentifier(DeferredOutboxColumns.ChangeSetId)}=@id AND {d.EscapeIdentifier(MetadataKeys.Cdc.ColDispatchedAt)} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM {table} WHERE {d.EscapeIdentifier(DeferredOutboxColumns.ChangeSetId)}=@id AND {d.EscapeIdentifier(MetadataKeys.Cdc.ColOp)}=@op)";
            Add(compensate, "@op", "compensate"); Add(compensate, "@now", _clock()); Add(compensate, "@dead", false); Add(compensate, "@pending", DeferredOutboxColumns.Pending); Add(compensate, "@id", changeSetId);
            await compensate.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var suppress = connection.CreateCommand())
        {
            suppress.Transaction = transaction;
            suppress.CommandText = $"UPDATE {table} SET {d.EscapeIdentifier(DeferredOutboxColumns.State)}=@suppressed WHERE {d.EscapeIdentifier(DeferredOutboxColumns.ChangeSetId)}=@id AND {d.EscapeIdentifier(MetadataKeys.Cdc.ColDispatchedAt)} IS NULL AND {d.EscapeIdentifier(MetadataKeys.Cdc.ColOp)}<>@compensate";
            Add(suppress, "@suppressed", DeferredOutboxColumns.Suppressed); Add(suppress, "@id", changeSetId); Add(suppress, "@compensate", "compensate");
            await suppress.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static Dictionary<string, object?> DeserializeObject(string? json, string name)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new BifrostExecutionError($"The deferred delta is missing its {name}.");
        var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)
            ?? throw new BifrostExecutionError($"The deferred delta has an invalid {name}.");
        return document.ToDictionary(pair => pair.Key, pair => ToValue(pair.Value), StringComparer.OrdinalIgnoreCase);
    }

    private static object? ToValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null, JsonValueKind.String => value.GetString(), JsonValueKind.True => true, JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer, JsonValueKind.Number => value.GetDecimal(),
        _ => throw new BifrostExecutionError("The deferred delta contains an unsupported value."),
    };
    private static void Add(DbCommand command, string name, object? value) { var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value ?? DBNull.Value; command.Parameters.Add(parameter); }
    private sealed record ChangeSet(string State, DateTimeOffset ExpiresAt);
    private sealed record Delta(long Id, string Table, string Pk, string Op, string InverseOp, string? BeforeImage, string? AfterImage, bool IsApplied)
    {
        public (string Table, string Pk) Row => (Table, Pk);
        public bool IsErased => string.Equals(InverseOp, DeferredErasedRows.Erased, StringComparison.Ordinal);
    }
}

public sealed record DeferredUndoResult(long ChangeSetId, int UndoneRows, int ConflictRows, bool AlreadyUndone)
{
    /// <summary>
    /// One entry per write the undo left in place, newest first. Its count is
    /// <see cref="ConflictRows"/>.
    /// </summary>
    public IReadOnlyList<DeferredUndoConflict> Conflicts { get; init; } = Array.Empty<DeferredUndoConflict>();

    /// <summary>Value equality, <see cref="Conflicts"/> compared entry by entry.</summary>
    public bool Equals(DeferredUndoResult? other)
        => other is not null
           && ChangeSetId == other.ChangeSetId
           && UndoneRows == other.UndoneRows
           && ConflictRows == other.ConflictRows
           && AlreadyUndone == other.AlreadyUndone
           && Conflicts.SequenceEqual(other.Conflicts);

    public override int GetHashCode() => HashCode.Combine(ChangeSetId, UndoneRows, ConflictRows, AlreadyUndone, Conflicts.Count);
}

/// <summary>
/// A row an undo left in place, and why.
/// </summary>
/// <param name="Table">The row's table, schema-qualified, as the change set recorded it.</param>
/// <param name="Key">The row's primary key as the change set recorded it: a JSON object of key column to value.</param>
/// <param name="Reason">The <see cref="BifrostExecutionError.ErrorCode"/> that refused the row's
/// inverse: <c>CONFLICT</c> (the row changed since the write, is gone, is out of the caller's scope,
/// or a unique key now collides), <c>FOREIGN_KEY_VIOLATION</c> (other rows still reference it, or
/// it references a row that is gone), <c>CHECK_VIOLATION</c>, <c>EXCLUSION_VIOLATION</c>,
/// <c>VALIDATION_FAILED</c> (a trigger's listed refusal or a write rule), <c>ACCESS_DENIED</c> (the
/// row is outside the caller's write scope, or is their own and carries a self-deny field; a caller
/// who may not write the table at all is refused the whole undo before any row runs), <c>INVALID_VALUE</c> or
/// <c>ERASED</c> (the row was erased or had its <c>clear-columns</c> cleared, and the undo store holds none of its values).</param>
public sealed record DeferredUndoConflict(string Table, string Key, string Reason);
