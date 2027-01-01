namespace BifrostQL.Core.Auth;

/// <summary>
/// What the engine says in the user context about a write of its own: that the write is the engine's,
/// the values a re-encryption read, a retention purge. It holds for that write and its transaction.
/// What follows the commit (an observer, a workflow) acts for the caller and gets none of it.
/// </summary>
internal static class EngineWriteMarks
{
    /// <summary>A new entry of this kind belongs here.</summary>
    private static readonly string[] Keys =
    {
        PolicyIdentity.EngineContextKey,
        Modules.Crypto.EncryptOnWriteMutationTransformer.ReEncryptionGuardKey,
        Modules.History.HistoryErasure.ContextKey,
    };

    /// <summary>
    /// <paramref name="userContext"/> itself when it holds no mark, else a copy without them: the write
    /// that carries the marks may still be using its context.
    /// </summary>
    public static IDictionary<string, object?> Without(IDictionary<string, object?> userContext)
    {
        if (!Keys.Any(userContext.ContainsKey))
            return userContext;

        var copy = UserContexts.Copy(userContext);
        foreach (var key in Keys)
            copy.Remove(key);
        return copy;
    }
}
