using BifrostQL.Core.Auth;
using GraphQL;
using GraphQL.DI;
using GraphQLParser;
using GraphQLParser.AST;

namespace BifrostQL.Core.Schema
{
    /// <summary>
    /// Refuses a GraphQL mutation operation of a read-only caller (<see cref="ReadOnlyCaller"/>)
    /// before it executes: the whole operation is answered with one error, <c>extensions.code</c>
    /// <c>TOKEN_READ_ONLY</c>, and no field of it runs. That covers every root mutation field
    /// (table writes, <c>_batch</c>, file uploads, workflow and state-machine operations) on every
    /// GraphQL front door that executes through the registered executer. Queries and
    /// subscriptions run as usual. The mutation transformer
    /// (<see cref="ReadOnlyCallerMutationTransformer"/>) is the backstop for writes that do not
    /// arrive as a GraphQL document.
    /// </summary>
    internal sealed class ReadOnlyCallerRefusal : IConfigureExecution
    {
        /// <summary>Ahead of the logging middleware (1000) and the read-only column refusal (100).</summary>
        public float SortOrder => 50f;

        public Task<ExecutionResult> ExecuteAsync(ExecutionOptions options, ExecutionDelegate next)
        {
            if (!ReadOnlyCaller.IsReadOnly(options.UserContext as IDictionary<string, object?>)
                || !SelectsMutation(options))
                return next(options);

            // A fixed, curated sentence: no exception text reaches the wire.
            const string refusal = ReadOnlyCaller.Message;
            var error = new ExecutionError(refusal) { Code = ReadOnlyCaller.Code };
            return Task.FromResult(new ExecutionResult { Errors = new ExecutionErrors { error }, Executed = false });
        }

        // Whether the operation the request runs is a mutation. A document that does not parse,
        // or names no operation it holds, is left to the executor's own error.
        private static bool SelectsMutation(ExecutionOptions options)
        {
            GraphQLDocument? document = options.Document;
            if (document is null)
            {
                if (string.IsNullOrWhiteSpace(options.Query))
                    return false;
                try
                {
                    document = Parser.Parse(options.Query, new ParserOptions { Ignore = IgnoreOptions.Comments });
                }
                catch (GraphQLParser.Exceptions.GraphQLSyntaxErrorException)
                {
                    return false;
                }
            }

            var operations = document.Definitions.OfType<GraphQLOperationDefinition>().ToList();
            GraphQLOperationDefinition? selected = string.IsNullOrEmpty(options.OperationName)
                ? (operations.Count == 1 ? operations[0] : null)
                : operations.FirstOrDefault(o => string.Equals(o.Name?.StringValue, options.OperationName, StringComparison.Ordinal));
            // An anonymous request with several operations is the executor's error; refuse it
            // anyway when any of them writes, so no ambiguity reaches a write.
            if (selected is null)
                return operations.Any(o => o.Operation == OperationType.Mutation);
            return selected.Operation == OperationType.Mutation;
        }
    }
}
