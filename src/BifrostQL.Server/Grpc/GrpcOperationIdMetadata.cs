using BifrostQL.Core.Modules.OperationId;
using Grpc.Core;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// Reads a write RPC's operation id from its <c>idempotency-key</c> request metadata: gRPC
    /// metadata are HTTP/2 headers, so this is the HTTP <see cref="OperationIdConfig.Header"/>
    /// under gRPC's lowercase key rule, read by the HTTP mounts' own <see cref="OperationIdHeader"/>.
    /// The id goes on the mutation intent (<c>MutationIntent.OperationId</c>), where the GraphQL
    /// write path's own <c>OperationIdExecution</c> records and replays it.
    /// </summary>
    internal static class GrpcOperationIdMetadata
    {
        /// <summary>The metadata key (gRPC keys are lowercase ASCII).</summary>
        public const string Key = "idempotency-key";

        /// <summary>The INVALID_ARGUMENT text for a call that repeats the key.</summary>
        public const string MultipleValuesMessage = "The idempotency-key metadata must carry exactly one value.";

        /// <summary>
        /// The call's operation id, or null when it carries none. A call that repeats the key is
        /// refused: which value the client meant is unknown, as for a repeated HTTP header. Read
        /// from the HTTP/2 request rather than <see cref="ServerCallContext.RequestHeaders"/>,
        /// which joins a repeated header into one entry and would pass it as one comma-joined id.
        /// </summary>
        public static string? Read(ServerCallContext context)
        {
            if (!OperationIdHeader.TryRead(context.GetHttpContext().Request, out var operationId))
                throw new GrpcRequestException(StatusCode.InvalidArgument, MultipleValuesMessage);
            return operationId;
        }
    }
}
