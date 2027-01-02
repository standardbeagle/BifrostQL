using BifrostQL.Core.Auth;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using static BifrostQL.Core.Resolvers.DbParameterBinder;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>
/// Writes the durable undo contract immediately after a deferrable mutation. Every delta is
/// bound to one typed active held change set and records the full stored before-image for a
/// restore inverse. Insert/update deltas record the full stored post-image, including database
/// generated concurrency tokens, so a later delete/restore predicate can reject a newer write;
/// delete deltas retain the pre-delete token in their before-image. The delta and its held change
/// set use the mutation's connection, so either both commit with the write or a hook failure
/// rolls all three back.
/// <para>A delete that erases its row (<see cref="HistoryErasure.IsErasurePurge"/>) records no delta and no
/// change set: it clears what the store holds of the row (<see cref="DeferredErasedRows"/>). So does an
/// update that clears the row's <c>clear-columns</c> (<see cref="Retention.FieldClear"/>): an image without
/// those values no longer restores the row, and one with them would bring them back.</para>
/// </summary>
public sealed class DeferredDeltaMutationHook : IInTransactionMutationHook
{
    internal const string ActiveChangeSetKey = "bifrost.deferred.active-change-set";
    private const string HeldLifecycle = "held";
    private const string HookSource = "deferred-delta";

    // The change set lives in the per-TRANSACTION state bag, shared by every action of a batch
    // or TreeSync transaction (a single-row write's transaction holds one action). The value is deliberately
    // typed and bound to that exact transaction seam; an id alone could be replayed into a
    // later mutation and attach its delta to the wrong held change set.
    private sealed record ActiveChangeSet(
        object Id,
        string Lifecycle,
        string Source,
        DbConnection Connection,
        DbTransaction? Transaction,
        object TransactionMarker,
        IDbModel Model,
        IDbTable ChangeSetTable,
        IDbTable DeltaTable,
        // Replaced, never changed in place: undoing a run puts the state bag's earlier entry back.
        IReadOnlyList<string> TouchedTables);

    /// <summary>Returns the change set created for the current mutation transaction.</summary>
    public static bool TryGetActiveChangeSetId(IDictionary<string, object?> transactionState, out object? id)
    {
        if (transactionState.TryGetValue(ActiveChangeSetKey, out var stored) && stored is ActiveChangeSet active)
        {
            id = active.Id;
            return true;
        }
        id = null;
        return false;
    }

    /// <summary>
    /// The writer acts only on a table marked <c>deferrable</c> — the same predicate the body
    /// below uses to no-op — so a set-based fast path may skip it elsewhere.
    /// </summary>
    public bool AppliesTo(IDbTable table) => DeferredConfig.FromTable(table).IsDeferrable;

    /// <summary>
    /// Whether a run of writes of <paramref name="table"/> can be recorded together
    /// (<see cref="RecordRunAsync"/>) from the images its change history read, which must hold every column.
    /// </summary>
    internal static bool TakesRuns(IDbTable table)
    {
        var history = HistoryConfig.FromTable(table);
        return history.RecordsHistory && history.TracksAllColumns;
    }

    /// <summary>
    /// Records a run of writes as the per-row calls would have: one delta per row, in row order, on the
    /// transaction's change set. <paramref name="images"/> holds each row of
    /// <see cref="MutationSetContext.Rows"/> as stored before and after the run.
    /// </summary>
    internal static async ValueTask RecordRunAsync(
        MutationSetContext context, IReadOnlyList<HistoryMutationHook.RowImages> images, int parameterLimit)
    {
        if (context.Rows.Count == 0)
            return;
        var changeSet = await GetOrCreateChangeSetAsync(context, DeferredConfig.FromTable(context.Table));
        var deltas = context.Rows
            .Select((row, i) => DeltaOf(
                changeSet, context.Table, row.MutationType,
                ResolveKeyData(context.Table, row.Data, row.Key, images[i].Before, row.MutationType),
                images[i].Before, images[i].After))
            .ToList();
        await MutationCommandExecutor.InsertOwnRows(
            context.Connection, context.Transaction, context.Dialect!, changeSet.DeltaTable, deltas, parameterLimit, context.CancellationToken);
    }

    public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
    {
        var config = DeferredConfig.FromTable(context.Table);
        if (!config.IsDeferrable)
            return;

        if (context.AffectedRows == 0)
            return;

        if (context.Connection is null || context.Model is null || context.Dialect is null)
            throw new BifrostExecutionError(
                "Deferred delta writer was invoked without an open mutation transaction.");

        if (HistoryErasure.Erases(context) || Retention.FieldClear.Of(context.MutationState) is not null)
        {
            var erased = ResolveKeyData(context.Table, context.Data, context.Result, before: null, MutationType.Delete);
            if (HistoryConfig.ResolveTenantScopeColumn(context.Table) is { } tenantColumn)
                erased[tenantColumn] = TenantFilterTransformer.ReadTenantValue(context.Model, context.UserContext);
            await DeferredErasedRows.ClearRowsAsync(context, context.Table, [erased]);
            return;
        }
        await DeferredReplay.EnsureMayRunAsync(context);

        var capturedBefore = context.MutationType == MutationType.Insert
            ? null
            : GetRequiredCapturedBeforeImage(context);
        var operation = context.MutationType == MutationType.Update && capturedBefore is null
            ? MutationType.Insert
            : context.MutationType;
        if (operation != MutationType.Insert && capturedBefore is null)
            throw new BifrostExecutionError(
                $"No before-image exists for deferrable {context.MutationType.ToString().ToLowerInvariant()} of " +
                $"'{context.Table.TableSchema}.{context.Table.DbName}'. Refusing to create an empty reverse delta.");

        var activeChangeSet = await GetOrCreateChangeSetAsync(MutationSetContext.FromRow(context), config);
        var key = ResolveKeyData(context.Table, context.Data, context.Result, capturedBefore, operation);
        IReadOnlyDictionary<string, object?>? storedAfter = null;
        if (operation != MutationType.Delete)
        {
            storedAfter = await MutationCommandExecutor.LoadRowByKey(
                context.Connection, context.Transaction, context.Dialect, context.Table,
                context.Table.Columns.Select(column => column.ColumnName).ToList(), key, cancellationToken: context.CancellationToken);
            if (storedAfter is null)
                throw new BifrostExecutionError(
                    $"Deferred delta could not read back the row it just wrote in " +
                    $"'{context.Table.TableSchema}.{context.Table.DbName}'; refusing to record an unsafe undo contract.");
        }

        var deltaTable = activeChangeSet.DeltaTable;
        var delta = DeltaOf(activeChangeSet, context.Table, operation, key, capturedBefore, storedAfter);

        var tableRef = context.Dialect.TableReference(deltaTable.TableSchema, deltaTable.DbName);
        var sql = MutationCommandExecutor.BuildInsertInto(context.Dialect, deltaTable, tableRef, delta.Keys) + ";";
        await MutationCommandExecutor.ExecuteNonQuery(context.Connection, context.Transaction, sql, delta, cancellationToken: context.CancellationToken);
        await DeferredReplay.RecordAppliedAsync(context, storedAfter);
    }

    private static Dictionary<string, object?> DeltaOf(
        ActiveChangeSet changeSet, IDbTable table, MutationType operation, Dictionary<string, object?> key,
        IReadOnlyDictionary<string, object?>? before, IReadOnlyDictionary<string, object?>? after)
    {
        var op = operation.ToString().ToLowerInvariant();
        return new(StringComparer.OrdinalIgnoreCase)
        {
            [MetadataKeys.Deferred.ChangeSetDelta.Column.ChangeSetId] = changeSet.Id,
            [MetadataKeys.Deferred.ChangeSetDelta.Column.Table] = $"{table.TableSchema}.{table.DbName}",
            [MetadataKeys.Deferred.ChangeSetDelta.Column.Pk] = JsonSerializer.Serialize(StoredKey(key, before ?? after)),
            [MetadataKeys.Deferred.ChangeSetDelta.Column.Op] = op,
            [MetadataKeys.Deferred.ChangeSetDelta.Column.InverseOp] = InverseOperation(op),
            [MetadataKeys.Deferred.ChangeSetDelta.Column.BeforeImage] = before is null ? null : JsonSerializer.Serialize(before),
            // The inverse predicate must compare against the row exactly as the database stored
            // it, not the write input: defaults, triggers, and generated concurrency tokens are
            // otherwise absent or stale. Deletes retain their pre-delete token in before_image.
            [MetadataKeys.Deferred.ChangeSetDelta.Column.AfterImage] = after is null ? null : JsonSerializer.Serialize(after),
            [MetadataKeys.Deferred.ChangeSetDelta.Column.CreatedAt] = DateTime.UtcNow,
        };
    }

    /// <summary>The key as the row holds it: a case-insensitive column finds its row by other spellings too.</summary>
    private static Dictionary<string, object?> StoredKey(Dictionary<string, object?> key, IReadOnlyDictionary<string, object?>? row)
        => key.ToDictionary(
            part => part.Key,
            part => row is not null && row.TryGetValue(part.Key, out var stored) && stored is not null ? stored : part.Value);

    private static async ValueTask<ActiveChangeSet> GetOrCreateChangeSetAsync(MutationSetContext context, DeferredConfig config)
    {
        var changeSetTable = RequireTable(context.Model!, MetadataKeys.Deferred.ChangeSet.Table);
        var deltaTable = RequireTable(context.Model!, MetadataKeys.Deferred.ChangeSetDelta.Table);
        if (context.TransactionState.TryGetValue(ActiveChangeSetKey, out var stored))
        {
            if (stored is not ActiveChangeSet active)
                throw new BifrostExecutionError("Deferred change-set mutation state has an invalid type.");

            ValidateActiveChangeSet(active, context, changeSetTable, deltaTable);
            var touchedTableName = $"{context.Table.TableSchema}.{context.Table.DbName}";
            if (!active.TouchedTables.Contains(touchedTableName, StringComparer.Ordinal))
            {
                active = active with { TouchedTables = active.TouchedTables.Append(touchedTableName).ToList() };
                var changeSetTableRef = context.Dialect!.TableReference(changeSetTable.TableSchema, changeSetTable.DbName);
                var update = new Dictionary<string, object?>
                {
                    [MetadataKeys.Deferred.ChangeSet.Column.Tables] = JsonSerializer.Serialize(active.TouchedTables),
                    [MetadataKeys.Deferred.ChangeSet.Column.Id] = active.Id,
                };
                var sql = $"UPDATE {changeSetTableRef} SET {context.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Tables)}=" +
                          $"@{MetadataKeys.Deferred.ChangeSet.Column.Tables} WHERE {context.Dialect.EscapeIdentifier(MetadataKeys.Deferred.ChangeSet.Column.Id)}=@{MetadataKeys.Deferred.ChangeSet.Column.Id};";
                await MutationCommandExecutor.ExecuteNonQuery(context.Connection!, context.Transaction, sql, update, cancellationToken: context.CancellationToken);
                context.TransactionState[ActiveChangeSetKey] = active;
            }
            return active;
        }

        var tenant = TenantFilterTransformer.ReadTenantValue(context.Model!, context.UserContext);
        var tableName = $"{context.Table.TableSchema}.{context.Table.DbName}";
        var changeSet = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            [MetadataKeys.Deferred.ChangeSet.Column.State] = HeldLifecycle,
            [MetadataKeys.Deferred.ChangeSet.Column.UndoWindowExpiresAt] = DateTime.UtcNow.Add(config.UndoWindow!.Value),
            // The policy subject, the same projection DeferredReviewQueue reads the reviewer
            // through, so the self-approve check compares one identity source.
            [MetadataKeys.Deferred.ChangeSet.Column.Requester] = PolicyIdentity.FromUserContext(context.UserContext).Id,
            [MetadataKeys.Deferred.ChangeSet.Column.Tenant] = tenant,
            [MetadataKeys.Deferred.ChangeSet.Column.Tables] = JsonSerializer.Serialize(new[] { tableName }),
            [MetadataKeys.Deferred.ChangeSet.Column.CreatedAt] = DateTime.UtcNow,
        };

        var tableRef = context.Dialect!.TableReference(changeSetTable.TableSchema, changeSetTable.DbName);
        var insert = MutationCommandExecutor.BuildInsertInto(context.Dialect, changeSetTable, tableRef, changeSet.Keys);
        var returning = context.Dialect.ReturningIdentityClauseFor(changeSetTable.KeyColumns.Select(c => c.ColumnName).ToList());
        var (id, _) = await MutationCommandExecutor.ExecuteInsert(
            context.Connection!, context.Transaction, context.Dialect, insert, returning, changeSet, context.CancellationToken);
        if (id is null || id is DBNull)
            throw new BifrostExecutionError("Deferred change-set store did not return its generated identity.");

        var created = new ActiveChangeSet(
            id, HeldLifecycle, HookSource, context.Connection!, context.Transaction,
            (object?)context.Transaction ?? context.Connection!, context.Model!, changeSetTable, deltaTable,
            new[] { tableName });
        context.TransactionState[ActiveChangeSetKey] = created;
        return created;
    }

    private static void ValidateActiveChangeSet(
        ActiveChangeSet active, MutationSetContext context, IDbTable changeSetTable, IDbTable deltaTable)
    {
        if (active.Id is null
            || active.Lifecycle != HeldLifecycle
            || active.Source != HookSource
            || !ReferenceEquals(active.Connection, context.Connection)
            || !ReferenceEquals(active.Transaction, context.Transaction)
            || !ReferenceEquals(active.TransactionMarker, (object?)context.Transaction ?? context.Connection)
            || !ReferenceEquals(active.Model, context.Model)
            || !SameTable(active.ChangeSetTable, changeSetTable)
            || !SameTable(active.DeltaTable, deltaTable))
            throw new BifrostExecutionError(
                "Deferred change-set mutation state does not belong to this model transaction.");
    }

    private static bool SameTable(IDbTable left, IDbTable right)
        => string.Equals(left.TableSchema, right.TableSchema, StringComparison.OrdinalIgnoreCase)
           && string.Equals(left.DbName, right.DbName, StringComparison.OrdinalIgnoreCase);

    private static IDbTable RequireTable(IDbModel model, string name)
        => ModelTableReference.Find(model, name)
           ?? throw new BifrostExecutionError($"Deferred store table '{name}' was not found in the model.");

    private static IReadOnlyDictionary<string, object?>? GetRequiredCapturedBeforeImage(MutationObserverContext context)
    {
        if (!context.MutationState.TryGetValue(HistoryMutationHook.BeforeImageKey, out var captured)
            || captured is not HistoryMutationHook.BeforeImage image)
            throw new BifrostExecutionError(
                $"No before-image was captured for deferrable {context.MutationType.ToString().ToLowerInvariant()} of " +
                $"'{context.Table.TableSchema}.{context.Table.DbName}'. Refusing to create a reverse delta.");
        return image.Row;
    }

    private static Dictionary<string, object?> ResolveKeyData(
        IDbTable table, IDictionary<string, object?> data, object? result,
        IReadOnlyDictionary<string, object?>? before, MutationType operation)
    {
        var resultKey = result as IReadOnlyDictionary<string, object?>;
        var key = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.KeyColumns)
        {
            if (operation == MutationType.Delete
                && resultKey?.TryGetValue(column.ColumnName, out var resultValue) == true
                && resultValue is not null)
                key[column.ColumnName] = resultValue;
            else if (data.TryGetValue(column.ColumnName, out var value) && value is not null)
                key[column.ColumnName] = value;
            else if (before is not null && before.TryGetValue(column.ColumnName, out value) && value is not null)
                key[column.ColumnName] = value;
            else if (table.KeyColumns.Count() == 1 && operation == MutationType.Insert && result is not null)
                key[column.ColumnName] = result;
            else
                throw new BifrostExecutionError(
                    $"Deferred delta cannot resolve primary-key column '{column.ColumnName}' of " +
                    $"'{table.TableSchema}.{table.DbName}'.");
        }
        return key;
    }

    /// <summary>The <c>inverse_op</c> that undoes a delta's <c>op</c>.</summary>
    internal static string InverseOperation(string op) => op == "insert" ? "delete" : "restore";
}
