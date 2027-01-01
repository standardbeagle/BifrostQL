using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Reflection.V1Alpha;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// Server reflection filtered PER CALLER by the same read policy the query path enforces. gRPC
    /// reflection is an introspection surface (protocol-adapter-security invariant 4): a table, RPC,
    /// or column the caller may not read must be ABSENT from what reflection returns, or the reflected
    /// descriptor becomes an information-disclosure oracle. So this does NOT serve a single global
    /// descriptor set: it answers each request from the part of the contract the caller's data RPCs
    /// serve at that moment (<see cref="GrpcContractProvider.DescribeAsync"/>), so an open stream
    /// follows a schema reload.
    ///
    /// <para>Identity comes from <see cref="GrpcIdentityGate"/> — the SAME fail-closed gate the data
    /// RPCs use, so a credential-less caller gets UNAUTHENTICATED here exactly as it does there and
    /// reflects nothing at all. Among callers who ARE authenticated, a symbol that is denied is
    /// reported as NOT_FOUND — identical to a genuinely unknown symbol, so absence never leaks
    /// existence.</para>
    /// </summary>
    internal sealed class GrpcReflectionService : ServerReflection.ServerReflectionBase
    {
        private const string ReflectionServiceName = "grpc.reflection.v1alpha.ServerReflection";

        private readonly GrpcContractProvider _contracts;
        private readonly IBifrostAuthContextFactory _authFactory;
        private readonly ILogger<GrpcReflectionService> _logger;

        public GrpcReflectionService(
            GrpcContractProvider contracts,
            IBifrostAuthContextFactory authFactory,
            ILogger<GrpcReflectionService> logger)
        {
            _contracts = contracts ?? throw new ArgumentNullException(nameof(contracts));
            _authFactory = authFactory ?? throw new ArgumentNullException(nameof(authFactory));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public override Task ServerReflectionInfo(
            IAsyncStreamReader<ServerReflectionRequest> requestStream,
            IServerStreamWriter<ServerReflectionResponse> responseStream,
            ServerCallContext context)
            => GrpcStatusMapper.GuardAsync(context, _logger, async () =>
            {
                // The SAME gate every data op class uses — NOT a bare CreateUserContext. The
                // factory returns an EMPTY dictionary for an unauthenticated caller, and
                // PolicyEvaluator allows any policy-less table for an empty identity, so
                // projecting directly here served the complete table/column/proto-type/PK/write
                // allow-list inventory to `grpcurl -plaintext host:port list` with NO credential —
                // on a port whose data path answers UNAUTHENTICATED. Reflection is an
                // introspection surface and must fail closed under the data path's own
                // authorization (invariant 4), returning the identical status for the identical
                // condition (invariants 9, 10).
                var userContext = await GrpcIdentityGate.ResolveIdentityAsync(context, _authFactory, _logger);

                // The stream reads until the client completes it, and Kestrel waits for open HTTP/2
                // streams when the host stops: an idle reflection client held every stop until the
                // shutdown timeout. A stopping host now ends the call (OK) between requests; the
                // response being written finishes first, as on the raw-wire front doors.
                var stopping = context.GetHttpContext().RequestServices
                    .GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
                using var reads = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, stopping);
                try
                {
                    await foreach (var request in requestStream.ReadAllAsync(reads.Token))
                    {
                        var contract = await _contracts.DescribeAsync(userContext);
                        var visibleSet = FileDescriptorSet.Parser.ParseFrom(GrpcDescriptorSetWriter.Write(contract));
                        var response = Answer(request, visibleSet);
                        await responseStream.WriteAsync(response);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested
                    && !context.CancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug("Host stopping; ending the reflection stream");
                }
            });

        private ServerReflectionResponse Answer(ServerReflectionRequest request, FileDescriptorSet visibleSet)
        {
            var response = new ServerReflectionResponse { OriginalRequest = request };

            switch (request.MessageRequestCase)
            {
                case ServerReflectionRequest.MessageRequestOneofCase.ListServices:
                    response.ListServicesResponse = ListServices(visibleSet);
                    break;

                case ServerReflectionRequest.MessageRequestOneofCase.FileContainingSymbol:
                    response = FilesForSymbol(request, visibleSet, response);
                    break;

                case ServerReflectionRequest.MessageRequestOneofCase.FileByFilename:
                    response = FilesForFilename(request, visibleSet, response);
                    break;

                default:
                    response.ErrorResponse = new ErrorResponse
                    {
                        ErrorCode = (int)StatusCode.Unimplemented,
                        ErrorMessage = "This reflection request is not supported.",
                    };
                    break;
            }

            return response;
        }

        private static ListServiceResponse ListServices(FileDescriptorSet visibleSet)
        {
            var list = new ListServiceResponse();
            foreach (var file in visibleSet.File)
                foreach (var service in file.Service)
                    list.Service.Add(new ServiceResponse
                    {
                        Name = string.IsNullOrEmpty(file.Package) ? service.Name : $"{file.Package}.{service.Name}",
                    });
            list.Service.Add(new ServiceResponse { Name = ReflectionServiceName });
            return list;
        }

        private static ServerReflectionResponse FilesForSymbol(
            ServerReflectionRequest request, FileDescriptorSet visibleSet, ServerReflectionResponse response)
        {
            var symbol = request.FileContainingSymbol;
            var owner = visibleSet.File.FirstOrDefault(f => DeclaredSymbols(f).Contains(symbol));
            if (owner is null)
                return NotFound(response, $"Symbol not found: {symbol}");

            response.FileDescriptorResponse = AllFiles(visibleSet);
            return response;
        }

        private static ServerReflectionResponse FilesForFilename(
            ServerReflectionRequest request, FileDescriptorSet visibleSet, ServerReflectionResponse response)
        {
            var name = request.FileByFilename;
            if (visibleSet.File.All(f => f.Name != name))
                return NotFound(response, $"File not found: {name}");

            response.FileDescriptorResponse = AllFiles(visibleSet);
            return response;
        }

        /// <summary>Returns the whole visible descriptor set (dependencies included) so a client resolves the closure.</summary>
        private static FileDescriptorResponse AllFiles(FileDescriptorSet visibleSet)
        {
            var files = new FileDescriptorResponse();
            foreach (var file in visibleSet.File)
                files.FileDescriptorProto.Add(file.ToByteString());
            return files;
        }

        /// <summary>Every fully-qualified symbol a file declares: its services, methods, messages, and nested messages.</summary>
        private static IEnumerable<string> DeclaredSymbols(FileDescriptorProto file)
        {
            var prefix = string.IsNullOrEmpty(file.Package) ? string.Empty : file.Package + ".";

            foreach (var service in file.Service)
            {
                yield return prefix + service.Name;
                foreach (var method in service.Method)
                    yield return $"{prefix}{service.Name}.{method.Name}";
            }

            foreach (var message in file.MessageType)
                foreach (var symbol in MessageSymbols(prefix, message))
                    yield return symbol;
        }

        private static IEnumerable<string> MessageSymbols(string prefix, DescriptorProto message)
        {
            var name = prefix + message.Name;
            yield return name;
            foreach (var nested in message.NestedType)
                foreach (var symbol in MessageSymbols(name + ".", nested))
                    yield return symbol;
        }

        private static ServerReflectionResponse NotFound(ServerReflectionResponse response, string message)
        {
            response.ErrorResponse = new ErrorResponse
            {
                ErrorCode = (int)StatusCode.NotFound,
                ErrorMessage = message,
            };
            return response;
        }
    }
}
