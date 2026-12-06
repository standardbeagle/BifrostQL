using BifrostQL.Core.Modules.OperationId;

namespace BifrostQL.Server
{
    /// <summary>
    /// Reads a GraphQL HTTP request's <see cref="OperationIdConfig.Header"/> (<c>Idempotency-Key</c>)
    /// header, for every HTTP mount that runs GraphQL (<see cref="BifrostHttpMiddleware"/>,
    /// <see cref="BifrostFrontendMiddleware"/>). The value then goes through
    /// <see cref="OperationIdConfig.Carry"/>, the slot the binary WebSocket fills from its envelope.
    /// </summary>
    internal static class OperationIdHeader
    {
        /// <summary>The 400 answer to a request that repeats the header.</summary>
        public const string MultipleValuesMessage = "The Idempotency-Key header must carry exactly one value.";

        /// <summary>
        /// The header's value in <paramref name="operationId"/>, null when the request has none.
        /// False when it carries more than one value: which one the client meant is unknown, so
        /// the mount refuses the request rather than record a write under a guess.
        /// </summary>
        public static bool TryRead(HttpRequest request, out string? operationId)
        {
            operationId = null;
            if (!request.Headers.TryGetValue(OperationIdConfig.Header, out var values))
                return true;
            if (values.Count != 1)
                return false;
            operationId = values[0];
            return true;
        }
    }
}
