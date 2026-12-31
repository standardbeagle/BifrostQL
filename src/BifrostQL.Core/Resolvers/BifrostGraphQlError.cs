using GraphQL;
using GraphQL.Execution;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The one conversion from a <see cref="BifrostExecutionError"/> to the GraphQL error the
    /// client receives. The message is kept, and the error's <see cref="BifrostExecutionError.ErrorCode"/>
    /// (<c>ACCESS_DENIED</c>, <c>PENDING_APPROVAL</c>, <c>CONFLICT</c>, …) becomes
    /// <c>extensions.code</c>. Without it GraphQL.NET derives the code from the exception type,
    /// so every condition reached the wire as <c>BIFROST_EXECUTION_ERROR</c> and a client could
    /// not tell a denial from a conflict without matching message text. An error with no code
    /// keeps that derived code. A constraint violation's
    /// <see cref="BifrostExecutionError.ConstraintName"/> becomes <c>extensions.constraint</c>,
    /// a batch action's <see cref="BifrostExecutionError.ActionIndex"/> becomes
    /// <c>extensions.actionIndex</c>, and <see cref="BifrostExecutionError.Columns"/> becomes
    /// <c>extensions.columns</c>.
    /// </summary>
    internal static class BifrostGraphQlError
    {
        /// <param name="error">The error the client receives.</param>
        /// <param name="actionIndex">The batch action the error belongs to, when the error the
        /// pipeline raised (which may differ from <paramref name="error"/>, a mapper's
        /// replacement) carried one; defaults to <paramref name="error"/>'s own.</param>
        public static ExecutionError From(BifrostExecutionError error, int? actionIndex = null)
        {
            var graphQlError = new ExecutionError(error.Message, error);
            if (!string.IsNullOrWhiteSpace(error.ErrorCode))
                graphQlError.Code = error.ErrorCode;
            if (error.ConstraintName is { Length: > 0 } constraint)
                graphQlError.AddExtension("constraint", constraint);
            if (error.Columns is { Count: > 0 } columns)
                graphQlError.AddExtension("columns", columns.ToArray());
            if ((actionIndex ?? error.ActionIndex) is { } index)
                graphQlError.AddExtension("actionIndex", index);
            return graphQlError;
        }

        /// <summary>The code every error raised by Bifrost carries when it names no condition of its own.</summary>
        private static readonly string DefaultCode = ErrorInfoProvider.GetErrorCode<BifrostExecutionError>();

        /// <summary>
        /// The code <paramref name="error"/> has on the wire. An error built around an exception
        /// and given no code (a resolver's unhandled exception is one) carries a code GraphQL.NET
        /// derived from the exception's type; it becomes <c>BIFROST_EXECUTION_ERROR</c>, because
        /// the type is the server's business and is logged.
        /// </summary>
        public static string? WireCode(ExecutionError error)
            => error.InnerException is { } cause && error.Code == ErrorInfoProvider.GetErrorCode(cause)
                ? DefaultCode
                : error.Code;

        /// <summary>
        /// The wire's <c>codes</c>: <see cref="WireCode"/>, and <c>BIFROST_EXECUTION_ERROR</c> when
        /// Bifrost raised the error. No other exception behind the error is named.
        /// </summary>
        public static IEnumerable<string> WireCodes(ExecutionError error)
        {
            var codes = new List<string>();
            if (WireCode(error) is { Length: > 0 } code)
                codes.Add(code);
            for (var cause = error.InnerException; cause is not null; cause = cause.InnerException)
            {
                if (cause is BifrostExecutionError && !codes.Contains(DefaultCode))
                    codes.Add(DefaultCode);
            }
            return codes;
        }
    }
}
