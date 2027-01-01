using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>
/// Asks one security transformer whether it would refuse an undo's inverse write, without running
/// the write. <see cref="DeferredUndoEngine"/> uses it to refuse a whole undo before anything runs.
/// <para>Kept apart from the engine on purpose: the engine also writes the deferred module's own
/// bookkeeping tables (change-set state and claims), and <c>KeyedWriteSourceScanTests</c> holds
/// every transformer-chain caller to "no hand-built keyed SQL". This file builds no SQL; the
/// engine's inverse writes still go through <see cref="IMutationIntentExecutor"/>.</para>
/// </summary>
internal static class DeferredUndoWriteCheck
{
    /// <summary>The transformer's refusal text, or null when it does not apply or lets the write through.</summary>
    public static async ValueTask<string?> RefusalAsync(IMutationTransformer transformer, IDbTable table,
        MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
    {
        if (!transformer.AppliesTo(table, mutationType, context))
            return null;
        var result = await transformer.TransformAsync(table, mutationType,
            new Dictionary<string, object?>(data, StringComparer.OrdinalIgnoreCase), context);
        return result.Errors.Length == 0 ? null : Resolvers.RefusalText.Join(result.Errors);
    }
}
