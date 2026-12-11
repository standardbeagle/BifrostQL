using System.Collections;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

/// <summary>
/// A caller that may only read. The user context says so under <see cref="ContextKey"/>
/// (<c>read_only</c>): the <c>user-context-function</c> may return the column (a person, or a
/// token scope, the deployment marks read-only), and an API token minted read-only sets it for
/// every call it authenticates. Every mutation, <c>_batch</c> and file upload of such a caller is
/// refused with <see cref="Message"/> and <c>extensions.code</c> <see cref="Code"/>; its queries
/// are answered as usual.
/// <para>The flag only ever restricts. Once set for a request nothing clears it: the API-token
/// handler sets it after the function ran, and the wire context cannot replace a key the
/// identity already holds.</para>
/// </summary>
public static class ReadOnlyCaller
{
    /// <summary>The user-context key that marks a read-only caller.</summary>
    public const string ContextKey = "read_only";

    /// <summary>A read-only caller (a read-only API token, or a user-context row with <c>read_only</c> true) sent a mutation, <c>_batch</c> or file upload; queries are answered.</summary>
    public const string Code = "TOKEN_READ_ONLY";

    /// <summary>The wire text of a refused write.</summary>
    public const string Message = "This token can only read. Make a token that can write.";

    /// <summary>
    /// True when <paramref name="userContext"/> marks the caller read-only: a boolean true, a
    /// non-zero number, or the text <c>true</c>/<c>t</c>/<c>1</c>/<c>yes</c> (case-insensitive), as
    /// engines return booleans in their own shapes. Engine bookkeeping writes (the unforgeable
    /// engine marker) are never the caller's, so they are not refused.
    /// </summary>
    public static bool IsReadOnly(IDictionary<string, object?>? userContext)
    {
        if (userContext is null || !userContext.TryGetValue(ContextKey, out var value))
            return false;
        if (PolicyIdentity.IsEngineWrite(userContext))
            return false;
        return IsTrue(value);
    }

    private static readonly HashSet<string> TrueTexts = new(StringComparer.OrdinalIgnoreCase) { "true", "t", "1", "yes" };

    internal static bool IsTrue(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => TrueTexts.Contains(s.Trim()),
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToInt64(value) != 0,
        decimal d => d != 0,
        // A claim projected from a token can arrive as a one-element array.
        IEnumerable sequence and not string => sequence.Cast<object?>().Any(IsTrue),
        _ => false,
    };

    /// <summary>Marks <paramref name="userContext"/> read-only. Never clears the mark.</summary>
    public static void Mark(IDictionary<string, object?> userContext)
    {
        ArgumentNullException.ThrowIfNull(userContext);
        userContext[ContextKey] = true;
    }

    /// <summary>The refusal every write path throws for a read-only caller.</summary>
    public static BifrostExecutionError Refusal() => new(Message) { ErrorCode = Code };
}

/// <summary>
/// The write-path backstop of <see cref="ReadOnlyCaller"/>: every insert, update and delete of a
/// read-only caller is refused before SQL, whichever front door it came through (GraphQL,
/// <c>_batch</c>, the intent executor behind gRPC, OData, S3 and MCP writes). Priority 1, in the
/// security band beside the policy transformer.
/// </summary>
public sealed class ReadOnlyCallerMutationTransformer : IMutationTransformer
{
    /// <inheritdoc />
    public int Priority => 1;

    /// <inheritdoc />
    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
        => ReadOnlyCaller.IsReadOnly(context.UserContext);

    /// <inheritdoc />
    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        => new(ReadOnlyCaller.IsReadOnly(context.UserContext)
            ? new MutationTransformResult
            {
                MutationType = mutationType,
                Data = data,
                Errors = new[] { ReadOnlyCaller.Message },
                ErrorCode = ReadOnlyCaller.Code,
            }
            : new MutationTransformResult { MutationType = mutationType, Data = data });
}
