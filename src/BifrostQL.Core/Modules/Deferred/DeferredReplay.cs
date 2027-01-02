using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using static BifrostQL.Core.Model.MetadataKeys.Deferred;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>
/// One step of an undo, kept on the transaction of its inverse write: whether the step may still run, that it
/// ran, and the concurrency token it left the row with. So a resumed undo knows its finished steps without guessing from
/// the row, and the next older step of the same row finds the token it must match.
/// </summary>
internal static class DeferredReplay
{
    /// <summary>The <c>inverse_op</c> of a delta whose inverse has committed.</summary>
    internal const string Applied = "applied";

    private const string ReplayedDeltaKey = "bifrost.deferred.replayed-delta";

    // Private, so no identity claim or outside caller can produce one.
    private sealed record ReplayedDelta(long Id, long? OlderId);

    /// <summary>
    /// The user context for the inverse write of delta <paramref name="deltaId"/>. <paramref name="olderId"/> is the
    /// change set's next older delta of the same row, if it has one.
    /// </summary>
    internal static IDictionary<string, object?> Replaying(IDictionary<string, object?> userContext, long deltaId, long? olderId)
    {
        var context = UserContexts.Copy(userContext);
        context[ReplayedDeltaKey] = new ReplayedDelta(deltaId, olderId);
        return context;
    }

    /// <summary>
    /// Refuses an inverse write whose delta was cleared, or replayed by another runner, after the undo read it. Asked
    /// after the write, on its transaction: the write holds the row's key by then, so an erasure is either finished, and
    /// seen here, or has yet to come, and removes the row again.
    /// </summary>
    internal static async ValueTask EnsureMayRunAsync(MutationObserverContext context)
    {
        if (ReplayedBy(context) is not { } replayed)
            return;
        switch (await LoadAsync(context, replayed.Id, ChangeSetDelta.Column.InverseOp))
        {
            case DeferredErasedRows.Erased:
                throw new BifrostExecutionError("The row's earlier values were erased, so the change cannot be undone.")
                {
                    ErrorCode = BifrostExecutionError.ErasedCode,
                };
            case Applied:
                throw new BifrostExecutionError("The row's change was already undone.")
                {
                    ErrorCode = BifrostExecutionError.ConflictCode,
                };
        }
    }

    /// <summary>
    /// Records that the inverse write ran. <paramref name="stored"/> is the row as the write left it, null when it
    /// deleted the row. Its token replaces the one in the older delta's after image: that image then still names the one
    /// version the older step may overwrite, and a write by anybody else in between is a conflict as before.
    /// </summary>
    internal static async ValueTask RecordAppliedAsync(MutationObserverContext context, IReadOnlyDictionary<string, object?>? stored)
    {
        if (ReplayedBy(context) is not { } replayed)
            return;
        await SetAsync(context, replayed.Id, ChangeSetDelta.Column.InverseOp, Applied);

        var token = context.Table.GetMetadataValue(MetadataKeys.Concurrency.Token);
        if (replayed.OlderId is not { } olderId || stored is null || string.IsNullOrWhiteSpace(token))
            return;
        // A delete's delta has no after image, and an erased one has none left.
        if (await LoadAsync(context, olderId, ChangeSetDelta.Column.AfterImage) is not { } afterImage)
            return;
        var image = JsonNode.Parse(afterImage)!.AsObject();
        var column = context.Table.ColumnLookup[token].ColumnName;
        image[column] = JsonSerializer.SerializeToNode(stored[column]);
        await SetAsync(context, olderId, ChangeSetDelta.Column.AfterImage, image.ToJsonString());
    }

    private static ReplayedDelta? ReplayedBy(MutationObserverContext context)
        => context.UserContext.TryGetValue(ReplayedDeltaKey, out var value) ? value as ReplayedDelta : null;

    /// <summary>One column of a delta, whose row stays locked until the transaction ends.</summary>
    private static async Task<string?> LoadAsync(MutationObserverContext context, long id, string column)
        => (await MutationCommandExecutor.LoadRowByKey(
            context.Connection!, context.Transaction, context.Dialect!, DeferredErasedRows.RequireDeltaTable(context.Model!),
            new[] { column }, new() { [ChangeSetDelta.Column.Id] = id }, forUpdate: true, context.CancellationToken))?[column] as string;

    private static async Task SetAsync(MutationObserverContext context, long id, string column, string value)
    {
        var table = DeferredErasedRows.RequireDeltaTable(context.Model!);
        var dialect = context.Dialect!;
        var sql = $"UPDATE {dialect.TableReference(table.TableSchema, table.DbName)} SET {dialect.EscapeIdentifier(column)}=@{column} " +
                  $"WHERE {dialect.EscapeIdentifier(ChangeSetDelta.Column.Id)}=@{ChangeSetDelta.Column.Id}";
        var changed = await MutationCommandExecutor.ExecuteCountedWrite(
            context.Connection!, context.Transaction, dialect, sql,
            new() { [column] = value, [ChangeSetDelta.Column.Id] = id }, cancellationToken: context.CancellationToken);
        if (changed != 1)
            throw new BifrostExecutionError("The undo store did not record a step of the undo.");
    }
}
