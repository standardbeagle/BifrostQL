using System.Reflection;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

/// <summary>
/// The one reading of an error code the model's metadata declares for a refusal
/// (<c>policy-write-when-code</c>, <c>fk-requires-code</c>, <c>db-refusal</c>,
/// <c>db-refusal-constraint</c>). It reaches the client as <c>extensions.code</c>.
/// </summary>
internal static class DeclaredRefusalCode
{
    private const int MaxLength = 64;

    /// <summary>
    /// The types whose <c>…Code</c> constants are the error codes BifrostQL answers with. Every
    /// front door maps such a code to a wire status or an outcome by condition (an
    /// <c>ACCESS_DENIED</c> reads as "no such row", a <c>PENDING_APPROVAL</c> as "queued"), so a
    /// declared refusal may not take one. <c>DeclaredRefusalCodeTests</c> fails when a type that
    /// declares one is missing here.
    /// </summary>
    internal static readonly IReadOnlyList<Type> CodeOwners = new[]
    {
        typeof(BifrostExecutionError),
        typeof(ReadOnlyCaller),
        typeof(MutationArgumentBinder),
        typeof(MutationActionSelector),
        typeof(QueryIntentExecutor),
        typeof(Operations.BifrostOperationContext),
        typeof(QueryModel.FilterOperators),
        typeof(Modules.OperationId.OperationIdExecution),
        typeof(Modules.Approval.ApprovalInterceptMutationHook),
        typeof(Storage.FileStorageErrors),
    };

    // The three codes that exist only as literals.
    private static readonly HashSet<string> BuiltIn = CodeOwners.SelectMany(CodesOf)
        .Concat(new[] { "DATABASE_ERROR", "QUERY_ERROR", "SCHEMA_ERROR" })
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The upper-case <c>…Code</c> string constants <paramref name="type"/> declares.</summary>
    internal static IEnumerable<string> CodesOf(Type type) => type
        .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("Code", StringComparison.Ordinal))
        .Select(f => (string)f.GetRawConstantValue()!)
        .Where(code => code.Length > 0 && code.All(c => char.IsAsciiLetterUpper(c) || c == '_'));

    /// <summary>
    /// The code in <paramref name="raw"/>, trimmed. Throws <see cref="InvalidOperationException"/>
    /// when it is absent, is not letters, digits and underscores starting with a letter (at most
    /// 64), or is one of BifrostQL's own.
    /// </summary>
    public static string Parse(string key, string? raw)
    {
        var code = raw?.Trim() ?? string.Empty;
        if (code.Length is 0 or > MaxLength || !char.IsAsciiLetter(code[0])
            || !code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidOperationException(
                $"{key} must be an error code of letters, digits and '_' that starts with a letter, at most {MaxLength} characters.");
        if (BuiltIn.Contains(code))
            throw new InvalidOperationException($"{key} '{code}' is one of BifrostQL's own error codes; choose another.");
        return code;
    }
}
