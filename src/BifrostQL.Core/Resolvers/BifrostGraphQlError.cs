using GraphQL;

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
    }
}
