using System.Globalization;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// Keeps the gRPC front door and the host's HTTP pipeline on their own listeners. Kestrel runs
    /// ONE request pipeline for every listener it binds, so without this the gRPC routes answered on
    /// any listener that negotiated HTTP/2 (a public HTTPS port bypassed the loopback bind, the TLS
    /// requirement and <see cref="GrpcConnectionLimiter"/>), and the dedicated gRPC port served the
    /// whole host pipeline (<c>/graphql</c>, OData, S3, …) past the posture its options declare.
    ///
    /// <para>The listener is identified by the connection's local port — the fact Kestrel records
    /// for the socket that accepted the request — never by the <c>Host</c> header, which the client
    /// writes (so <c>RequireHost</c> is not a boundary). Two halves:</para>
    /// <list type="bullet">
    /// <item><see cref="StartupFilter"/> runs first in the host pipeline: on the gRPC port, a path
    /// outside the gRPC services is a 404 before any host middleware runs.</item>
    /// <item><see cref="GuardGrpcEndpoints"/> wraps every mapped gRPC endpoint: on any other port
    /// it is a 404, so the method set is unreachable there. On the gRPC port it settles who calls and
    /// whether the method is available to them before the request message is read.</item>
    /// </list>
    /// </summary>
    internal static class GrpcListenerIsolation
    {
        private const string ReflectionServicePrefix = "/grpc.reflection.v1alpha.ServerReflection/";

        private static readonly string[] GrpcContentTypes =
            { "application/grpc", "application/grpc-web", "application/grpc-web-text" };

        public static bool ArrivedOnGrpcListener(HttpContext http, GrpcWireOptions options)
            => http.Connection.LocalPort == options.Port;

        /// <summary>
        /// Wraps <paramref name="builder"/>'s endpoints (methods and the host's unimplemented
        /// catch-alls alike) so they answer only on the gRPC listener.
        /// <para>Grpc.AspNetCore reads the request message before it runs a method's handler and
        /// answers a message it cannot read itself. So the caller is authenticated, and a table method
        /// (<see cref="GrpcTableRpc"/>) checked for that caller, here: a method that is not available
        /// to the caller answers whatever message comes with it exactly as a catch-all (the endpoint
        /// Grpc.AspNetCore maps for a method or service that is not registered, recognisable by its
        /// missing <see cref="GrpcMethodMetadata"/>) does. Reflection checks its caller itself.</para>
        /// </summary>
        public static void GuardGrpcEndpoints(IEndpointConventionBuilder builder, GrpcWireOptions options)
        {
            builder.Add(endpoint =>
            {
                var inner = endpoint.RequestDelegate
                    ?? throw new InvalidOperationException("gRPC endpoint has no request delegate to guard.");
                var method = endpoint.Metadata.OfType<GrpcMethodMetadata>().LastOrDefault()?.Method.FullName;
                var rpc = endpoint.Metadata.OfType<GrpcTableRpc>().LastOrDefault();
                endpoint.RequestDelegate = http =>
                {
                    if (!ArrivedOnGrpcListener(http, options))
                    {
                        http.Response.StatusCode = StatusCodes.Status404NotFound;
                        return Task.CompletedTask;
                    }
                    return rpc is null && method is not null
                        ? inner(http)
                        : AdmitAsync(http, inner, method ?? "(not registered)", rpc);
                };
            });
        }

        private static async Task AdmitAsync(HttpContext http, RequestDelegate inner, string method, GrpcTableRpc? rpc)
        {
            var services = http.RequestServices;
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GrpcIdentityGate));
            try
            {
                var userContext = await GrpcIdentityGate.ResolveIdentityAsync(
                    http, services.GetRequiredService<IBifrostAuthContextFactory>(), logger);
                if (rpc is not null)
                    http.Features.Set(
                        await services.GetRequiredService<GrpcContractProvider>().ResolveCallAsync(rpc, userContext)
                        ?? throw new RpcException(new Status(StatusCode.Unimplemented, GrpcStatusMapper.UnimplementedMethodMessage)));
            }
            catch (Exception ex)
            {
                var status = GrpcStatusMapper.Map(ex, method, http.RequestAborted, logger);
                // Routing takes only a gRPC call to a catch-all, so anything else sent to a method
                // that is not registered is a plain 404.
                if (!IsGrpcCall(http.Request))
                {
                    http.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await WriteTrailersOnlyStatusAsync(http, status);
                return;
            }
            await inner(http);
        }

        /// <summary>
        /// Whether routing would take the request to a catch-all: a POST with a gRPC or gRPC-Web
        /// content type. The rule is Grpc.AspNetCore's own.
        /// </summary>
        private static bool IsGrpcCall(HttpRequest request)
            => HttpMethods.IsPost(request.Method)
               && GrpcContentTypes.Any(type => IsContentType(request.ContentType, type));

        private static bool IsContentType(string? sent, string type)
            => sent is not null && sent.StartsWith(type, StringComparison.OrdinalIgnoreCase)
               && (sent.Length == type.Length || sent[type.Length] is ';' or '+');

        /// <summary>
        /// Whether the dedicated gRPC listener accepted this request. Every path outside the gRPC
        /// services was already answered 404 there by <see cref="StartupFilter"/>. A host middleware
        /// that refuses a request uses this to answer in gRPC; it never admits one.
        /// </summary>
        internal static bool IsGrpcCall(HttpContext http)
            => http.RequestServices.GetService<GrpcWireOptions>() is { } options && ArrivedOnGrpcListener(http, options);

        /// <summary>
        /// Refuses a gRPC call the way <see cref="GrpcIdentityGate"/> does: UNAUTHENTICATED with the
        /// one fixed message, whatever was wrong with the credential.
        /// </summary>
        internal static Task RefuseUnauthenticatedAsync(HttpContext http)
            => WriteTrailersOnlyStatusAsync(http, Unauthenticated());

        private static Status Unauthenticated()
        {
            var refusal = GrpcRequestException.Unauthenticated();
            return new Status(refusal.StatusCode, refusal.Message);
        }

        /// <summary>
        /// A gRPC trailers-only response: HTTP 200 whose header block carries the status, the shape
        /// Grpc.AspNetCore sends when a handler throws before writing a message, or for a method
        /// that is not registered. The text keeps its spaces, as gRPC's percent-encoding does, so
        /// the header is the same byte for byte.
        /// </summary>
        private static Task WriteTrailersOnlyStatusAsync(HttpContext http, Status status)
        {
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "application/grpc";
            http.Response.Headers["grpc-status"] = ((int)status.StatusCode).ToString(CultureInfo.InvariantCulture);
            http.Response.Headers["grpc-message"] = Uri.EscapeDataString(status.Detail).Replace("%20", " ", StringComparison.Ordinal);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Outermost host middleware: confines the gRPC port to the gRPC service paths. Registered
        /// as an <see cref="IStartupFilter"/> so it runs before anything the host's own
        /// <c>Configure</c> adds, whatever order the host wires its middleware in (invariant 16).
        /// </summary>
        internal sealed class StartupFilter : IStartupFilter
        {
            private readonly GrpcWireOptions _options;
            private readonly GrpcContractProvider _contracts;

            public StartupFilter(GrpcWireOptions options, GrpcContractProvider contracts)
            {
                _options = options;
                _contracts = contracts;
            }

            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                var servicePrefix = $"/{_contracts.ServiceFullName}/";
                app.Use(async (http, nextMiddleware) =>
                {
                    if (ArrivedOnGrpcListener(http, _options))
                    {
                        if (!IsGrpcServicePath(http.Request.Path, servicePrefix))
                        {
                            http.Response.StatusCode = StatusCodes.Status404NotFound;
                            return;
                        }
                        // Marked here, before authentication, and not only in GrpcIdentityGate: the
                        // API-token scheme calls the user-context function while authenticating, and
                        // it must see the same NULL cookie: and header: arguments the projection does.
                        UserContextArgumentReader.SuppressRequestSelectors(http);
                    }
                    await nextMiddleware(http);
                });
                next(app);
            };

            private static bool IsGrpcServicePath(PathString path, string servicePrefix)
                => path.Value is { } value
                   && (value.StartsWith(servicePrefix, StringComparison.Ordinal)
                       || value.StartsWith(ReflectionServicePrefix, StringComparison.Ordinal));
        }
    }
}
