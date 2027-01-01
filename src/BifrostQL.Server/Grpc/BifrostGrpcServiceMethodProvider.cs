using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// Registers the gRPC read surface DYNAMICALLY at endpoint-build time — one Get/List/Stream RPC
    /// per table in the full contract — with no compiled <c>.proto</c> stubs. Each method uses a raw
    /// <c>byte[]</c> marshaller (the wire bytes pass through untouched) and a closure that binds the
    /// table + row message; the contract-driven <see cref="GrpcMessageCodec"/> does the protobuf
    /// encode/decode inside <see cref="BifrostDynamicGrpcService"/>.
    ///
    /// <para>The method SET is the full model (routing is not authorization); each method's endpoint
    /// carries the <see cref="GrpcTableRpc"/> that <see cref="GrpcListenerIsolation"/> checks for the caller, every call is scoped by
    /// the caller's identity through the pipeline, and reflection advertises only the permitted subset.
    /// This is Grpc.AspNetCore's supported dynamic-service seam
    /// (<see cref="IServiceMethodProvider{TService}"/>).</para>
    /// </summary>
    internal sealed class BifrostGrpcServiceMethodProvider : IServiceMethodProvider<BifrostDynamicGrpcService>
    {
        private static readonly Marshaller<byte[]> BytesMarshaller =
            Marshallers.Create(value => value, bytes => bytes);

        private readonly GrpcContractProvider _contracts;

        public BifrostGrpcServiceMethodProvider(GrpcContractProvider contracts)
            => _contracts = contracts ?? throw new ArgumentNullException(nameof(contracts));

        public void OnServiceMethodDiscovery(ServiceMethodProviderContext<BifrostDynamicGrpcService> context)
        {
            // MapBifrostGrpcAsync awaited the build (the fail-fast descriptor gate) before mapping.
            var contract = _contracts.FullContract;
            var model = _contracts.Model;
            var serviceName = _contracts.ServiceFullName;
            var messages = contract.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
            var tables = model.Tables.ToDictionary(t => t.GraphQlName, StringComparer.Ordinal);

            foreach (var rpc in contract.Service.Methods)
            {
                var table = tables[TableNameOf(rpc)];
                // What GrpcListenerIsolation checks before the request message is read.
                var metadata = new object[] { new GrpcTableRpc(table, ActionOf(rpc)) };
                if (rpc.ServerStreaming)
                {
                    // Streaming output type is the row message itself; the input type carries the
                    // shared filter/sort/page request shape the compiler consumes.
                    var requestMessage = messages[rpc.InputType];
                    var rowMessage = messages[rpc.OutputType];
                    var method = new Method<byte[], byte[]>(
                        MethodType.ServerStreaming, serviceName, rpc.Name, BytesMarshaller, BytesMarshaller);
                    context.AddServerStreamingMethod(
                        method, metadata,
                        (service, request, responseStream, callContext) =>
                            service.StreamAsync(requestMessage, rowMessage, request, responseStream, callContext));
                }
                else if (rpc.Name.StartsWith("Get", StringComparison.Ordinal))
                {
                    var requestMessage = messages[rpc.InputType];
                    var rowMessage = messages[RowMessageOf(rpc.OutputType)];
                    var method = new Method<byte[], byte[]>(
                        MethodType.Unary, serviceName, rpc.Name, BytesMarshaller, BytesMarshaller);
                    context.AddUnaryMethod(
                        method, metadata,
                        (service, request, callContext) =>
                            service.GetAsync(requestMessage, rowMessage, request, callContext));
                }
                else if (rpc.Name.StartsWith("List", StringComparison.Ordinal))
                {
                    var requestMessage = messages[rpc.InputType];
                    var rowMessage = messages[$"{table.GraphQlName}Row"];
                    var method = new Method<byte[], byte[]>(
                        MethodType.Unary, serviceName, rpc.Name, BytesMarshaller, BytesMarshaller);
                    context.AddUnaryMethod(
                        method, metadata,
                        (service, request, callContext) =>
                            service.ListAsync(requestMessage, rowMessage, request, callContext));
                }
                else // Insert / Update / Delete — the write surface, present only for allow-listed
                {    // tables when writes are globally enabled (contract-driven; unregistered otherwise).
                    var requestMessage = messages[rpc.InputType];
                    var responseMessage = messages[rpc.OutputType];
                    var method = new Method<byte[], byte[]>(
                        MethodType.Unary, serviceName, rpc.Name, BytesMarshaller, BytesMarshaller);
                    if (rpc.Name.StartsWith("Insert", StringComparison.Ordinal))
                        context.AddUnaryMethod(method, metadata,
                            (service, request, callContext) =>
                                service.InsertAsync(requestMessage, responseMessage, request, callContext));
                    else if (rpc.Name.StartsWith("Update", StringComparison.Ordinal))
                        context.AddUnaryMethod(method, metadata,
                            (service, request, callContext) =>
                                service.UpdateAsync(requestMessage, responseMessage, request, callContext));
                    else // Delete
                        context.AddUnaryMethod(method, metadata,
                            (service, request, callContext) =>
                                service.DeleteAsync(requestMessage, responseMessage, request, callContext));
                }
            }
        }

        /// <summary>The table's GraphQL name is the method name minus its Get/List/Stream/Insert/Update/Delete verb.</summary>
        private static string TableNameOf(GrpcMethod rpc)
        {
            foreach (var verb in new[] { "Get", "List", "Stream", "Insert", "Update", "Delete" })
                if (rpc.Name.StartsWith(verb, StringComparison.Ordinal))
                    return rpc.Name[verb.Length..];
            return rpc.Name;
        }

        private static PolicyAction ActionOf(GrpcMethod rpc)
            => rpc.Name.StartsWith("Insert", StringComparison.Ordinal) ? PolicyAction.Create
                : rpc.Name.StartsWith("Update", StringComparison.Ordinal) ? PolicyAction.Update
                : rpc.Name.StartsWith("Delete", StringComparison.Ordinal) ? PolicyAction.Delete
                : PolicyAction.Read;

        /// <summary>Maps a <c>Get&lt;Table&gt;Response</c> output type to the <c>&lt;Table&gt;Row</c> message name.</summary>
        private static string RowMessageOf(string getResponseType)
        {
            // "GetUsersResponse" -> "Users" -> "UsersRow"
            var inner = getResponseType["Get".Length..^"Response".Length];
            return $"{inner}Row";
        }
    }
}
