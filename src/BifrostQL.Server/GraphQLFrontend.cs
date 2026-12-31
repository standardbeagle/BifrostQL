using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using GraphQL;
using GraphQL.Transport;
using GraphQL.Types;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// GraphQL protocol frontend. Parses JSON-encoded GraphQL requests and serializes
    /// GraphQL JSON responses. This wraps the existing BifrostQL GraphQL behavior
    /// behind the IProtocolFrontend contract.
    /// </summary>
    public sealed class GraphQLFrontend : IProtocolFrontend
    {
        private readonly IGraphQLSerializer _serializer;

        public GraphQLFrontend(IGraphQLSerializer serializer)
        {
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
        }

        public string ProtocolName => "graphql";
        public string ContentType => "application/json";
        public string ResponseContentType => "application/json";

        public async ValueTask<BifrostRequest?> ParseAsync(Stream body, CancellationToken cancellationToken)
        {
            var gqlRequest = await _serializer.ReadAsync<GraphQLRequest>(body, cancellationToken);
            if (gqlRequest == null)
                return null;

            var variables = new Dictionary<string, object?>();
            if (gqlRequest.Variables != null)
            {
                foreach (var kv in gqlRequest.Variables)
                    variables[kv.Key] = kv.Value;
            }

            var extensions = new Dictionary<string, object?>();
            if (gqlRequest.Extensions != null)
            {
                foreach (var kv in gqlRequest.Extensions)
                    extensions[kv.Key] = kv.Value;
            }

            return new BifrostRequest
            {
                Query = gqlRequest.Query ?? "",
                OperationName = gqlRequest.OperationName,
                Variables = variables.Count > 0 ? variables : null,
                Extensions = extensions.Count > 0 ? extensions : null,
                CancellationToken = cancellationToken,
            };
        }

        public async ValueTask SerializeAsync(Stream output, BifrostResult result, CancellationToken cancellationToken)
        {
            // Convert BifrostResult back to GraphQL's ExecutionResult for serialization.
            // This maintains wire-format compatibility with existing GraphQL clients.
            var executionResult = new ExecutionResult
            {
                Data = result.Data,
                // Executed must be true or the serializer omits the "data" field.
                Executed = true,
            };

            if (result.Errors.Count > 0)
                executionResult.Errors = BifrostResultErrors.ToExecutionErrors(result.Errors);

            await _serializer.WriteAsync(output, executionResult, cancellationToken);
        }
    }

    /// <summary>
    /// Turns the engine's <see cref="BifrostResultError"/>s back into GraphQL errors for a wire that
    /// writes the GraphQL JSON shape (<see cref="GraphQLFrontend"/>, the binary WebSocket's
    /// payload), keeping what the GraphQL HTTP mount's body carries: the message, the path, and the
    /// code as <c>extensions.code</c>, so a client tells a refusal it must act on
    /// (<c>OPERATION_ID_REUSED</c>, <c>ACCESS_DENIED</c>) from a fault on whichever wire it uses.
    /// </summary>
    internal static class BifrostResultErrors
    {
        public static ExecutionErrors ToExecutionErrors(IReadOnlyList<BifrostResultError> errors)
        {
            var mapped = new ExecutionErrors();
            foreach (var error in errors)
            {
                var executionError = new ExecutionError(error.Message);
                if (CodeOf(error) is { Length: > 0 } code)
                    executionError.Code = code;
                if (error.Path is { Count: > 0 } path)
                    executionError.Path = path;
                mapped.Add(executionError);
            }
            return mapped;
        }

        /// <summary>The error's GraphQL code (<see cref="BifrostEngine.CodeExtension"/>), or null.</summary>
        public static string? CodeOf(BifrostResultError error)
            => error.Extensions is not null
                && error.Extensions.TryGetValue(BifrostEngine.CodeExtension, out var code)
                    ? code as string
                    : null;
    }

    /// <summary>
    /// Protocol-independent execution engine that delegates to GraphQL.NET's document executor.
    /// Handles schema resolution, transformer wiring, and result mapping.
    /// </summary>
    public sealed class BifrostEngine : IBifrostEngine
    {
        private readonly IDocumentExecuter _documentExecuter;
        private readonly PathCache<Inputs> _pathCache;

        /// <summary>
        /// Transformers and observers come from the request's services, filtered by the active
        /// profile (<see cref="BifrostExecutionPipeline"/>), so the engine holds neither.
        /// </summary>
        public BifrostEngine(IDocumentExecuter documentExecuter, PathCache<Inputs> pathCache)
        {
            _documentExecuter = documentExecuter ?? throw new ArgumentNullException(nameof(documentExecuter));
            _pathCache = pathCache ?? throw new ArgumentNullException(nameof(pathCache));
        }

        public async Task<BifrostResult> ExecuteAsync(BifrostRequest request, string endpointPath)
        {
            // The binary transport is mounted at its own path (e.g. /bifrost-ws) which is NOT
            // a registered GraphQL endpoint in the PathCache — only the GraphQL paths (e.g.
            // /graphql) are. Keying the schema lookup by the WebSocket mount path would throw
            // ArgumentOutOfRangeException, surfacing to the client as an opaque "Query
            // execution failed". When the path is not a registered endpoint, resolve the
            // schema from the (single) registered GraphQL endpoint instead.
            // Loaders are registered under a lowercase key (app.Map is case-insensitive but
            // PathCache is ordinal), so normalize before lookup.
            var schemaKey = endpointPath?.ToLowerInvariant() ?? string.Empty;
            Func<Task<Inputs>> loadEndpoint;
            if (_pathCache.HasPath(schemaKey))
            {
                loadEndpoint = () => _pathCache.GetValueAsync(schemaKey);
            }
            else
            {
                // No explicit path match. Falling back to the first registered endpoint is
                // only safe with a single endpoint (single-DB deployment) — the same rule the
                // HTTP path enforces (see BifrostHttpMiddleware, UnknownBifrostEndpointException).
                // With multiple endpoints, "first" is nondeterministic, so refuse instead
                // (returned as a result error, consistent with the profile-gate path below).
                // The shipped mounts cannot get here: UseBifrostBinary refuses an unset or unknown
                // graphqlPath (MountAuthRequirement.RequireOneServedEndpoint) and UseBifrostFrontend /
                // UseBifrostGraphQL refuse a non-endpoint path (RequireServedOrSoleEndpoint) on a
                // multi-endpoint host at mount time. What remains is a host calling
                // IBifrostEngine.ExecuteAsync directly with such a path.
                if (_pathCache.Count > 1)
                    return new BifrostResult
                    {
                        Data = null,
                        Errors = new[] { new BifrostResultError
                        {
                            Message = "The endpoint path is not a registered GraphQL endpoint and more than one endpoint is " +
                                "registered, so it has no target database. Pass the path of the endpoint to serve.",
                        }},
                    };

                loadEndpoint = async () => await _pathCache.GetFirstValueAsync()
                    ?? throw new InvalidOperationException(
                        "No BifrostQL GraphQL endpoint is registered to resolve the schema for the binary transport.");
            }

            var services = request.RequestServices
                ?? throw new InvalidOperationException("BifrostRequest.RequestServices is required.");
            // The binary WebSocket and frontend transports reach execution through this engine.
            // They run the SAME pipeline glue as the HTTP middleware (BifrostExecutionPipeline):
            // profile role gating, per-profile module filtering, and the constant-text error
            // mapping for connection and profile-build faults. HttpContext comes from the same
            // IHttpContextAccessor the HTTP path uses.
            var httpContext = services.GetService<IHttpContextAccessor>()?.HttpContext;
            var userContext = request.UserContext;
            // The operation id comes from the request wire only, through the same slot the HTTP
            // mount fills from Idempotency-Key, so replay and the OPERATION_ID_* refusals are the
            // same on every transport this engine serves.
            BifrostQL.Core.Modules.OperationId.OperationIdConfig.Carry(userContext, request.OperationId);
            // Every message on a binary socket carries the upgrade request's TraceIdentifier, so
            // each execution gets its own correlation id rather than the socket's.
            var (setup, error) = await BifrostExecutionPipeline.PrepareAsync(
                services, httpContext, loadEndpoint, userContext, Guid.NewGuid().ToString("N"),
                // Wire entries merge with the model in hand: the identity-owned key set (which
                // wire entries may never supply) includes the model's tenant-context-key.
                model => BifrostQL.Core.Auth.WireContextMerger.Merge(userContext, request.WireContext, model));
            if (setup is null)
                return new BifrostResult
                {
                    Data = null,
                    Errors = new[] { new BifrostResultError { Message = error! } },
                };

            var options = new ExecutionOptions
            {
                Query = request.Query,
                OperationName = request.OperationName,
                Variables = request.Variables != null ? new Inputs(new Dictionary<string, object?>(request.Variables)) : null,
                Schema = setup.Schema,
                RequestServices = services,
                CancellationToken = request.CancellationToken,
                UserContext = userContext,
                Extensions = setup.Extensions,
            };

            var gqlResult = await _documentExecuter.ExecuteAsync(options);
            return MapResult(gqlResult);
        }

        private static BifrostResult MapResult(ExecutionResult gqlResult)
        {
            var errors = Array.Empty<BifrostResultError>();

            if (gqlResult.Errors is { Count: > 0 })
            {
                errors = gqlResult.Errors.Select(e => new BifrostResultError
                {
                    Message = e.Message,
                    Path = e.Path?.ToList(),
                    Extensions = WithCode(e),
                }).ToArray();
            }

            return new BifrostResult
            {
                Data = gqlResult.Data,
                Errors = errors,
            };
        }

        /// <summary>
        /// The error's extensions plus its code under <see cref="CodeExtension"/>, as the GraphQL
        /// wire serializes them. GraphQL.NET keeps the code (a
        /// <see cref="BifrostExecutionError.ErrorCode"/> such as <c>OPERATION_ID_REQUIRED</c>)
        /// apart from <see cref="ExecutionError.Extensions"/>, so without this a frontend that
        /// reads the result could not tell one condition from another.
        /// </summary>
        private static IReadOnlyDictionary<string, object?>? WithCode(ExecutionError error)
        {
            var code = BifrostGraphQlError.WireCode(error);
            if (string.IsNullOrEmpty(code))
                return error.Extensions;
            var extensions = error.Extensions is null
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?>(error.Extensions);
            extensions[CodeExtension] = code;
            return extensions;
        }

        /// <summary>The <see cref="BifrostResultError.Extensions"/> key holding the error code.</summary>
        internal const string CodeExtension = "code";
    }
}
