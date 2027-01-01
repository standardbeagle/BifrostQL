using BifrostQL.Core.Observers;
using Grpc.AspNetCore.Server.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Grpc
{
    /// <summary>
    /// Registration for the opt-in gRPC HTTP/2 front door. <see cref="AddBifrostGrpc"/> wires the
    /// dynamic dispatch service, the identity-filtered reflection service, and the
    /// <see cref="GrpcWireAdapter"/> lifecycle, and binds a dedicated HTTP/2 Kestrel listener on the
    /// configured port (a bind failure there aborts startup — fail-fast). <see cref="MapBifrostGrpcAsync"/>
    /// exposes the gRPC routes; the host calls both (mirrors the RESP/pgwire adapter pattern, adapted
    /// for endpoint-routed HTTP/2).
    /// </summary>
    public static class BifrostGrpcExtensions
    {
        /// <summary>
        /// Registers the opt-in gRPC front door and binds its dedicated HTTP/2 listener on the port
        /// <see cref="GrpcWireOptions"/> configures (a bind failure aborts startup). The host also calls
        /// <see cref="MapBifrostGrpcAsync"/> to expose the routes.
        /// </summary>
        public static IServiceCollection AddBifrostGrpc(this IServiceCollection services, Action<GrpcWireOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            var options = new GrpcWireOptions();
            configure(options);
            services.AddSingleton(options);

            // gRPC HTTP/2 hosting + the dynamic service seam. The method set is generated from the
            // model at endpoint-build time (no compiled stubs), and reflection is our own
            // identity-filtered implementation — NOT the built-in AddGrpcReflection, which serves one
            // global descriptor set and cannot filter per caller (invariant 4).
            services.AddGrpc();

            services.TryAddSingleton<GrpcContractProvider>();
            services.TryAddSingleton<IBifrostAuthContextFactory>(BifrostAuthContextFactory.Instance);

            // Per-listener admission cap. The slot is reserved at ACCEPT by connection
            // middleware on THIS listener — before any HTTP/2 frame and before the TLS
            // handshake — mirroring the pgwire/RESP ProtocolConnectionLimiter pattern. It
            // deliberately does NOT use KestrelServerOptions.Limits.MaxConcurrentConnections:
            // that limit is process-global, so "configuring" the gRPC cap there would silently
            // throttle the host's own HTTP listeners and be clobbered by any other PostConfigure.
            var connectionLimiter = new GrpcConnectionLimiter(options.MaxConcurrentConnections);
            services.TryAddSingleton(connectionLimiter);

            // The List page-token HMAC key is resolved ONCE (a per-call random key would make every
            // issued token fail its own validation). Configured secret → portable; absent → per-instance
            // random key with a logged trade-off, mirroring the OData continuation-token key.
            services.TryAddSingleton(sp => GrpcPageTokenKey.Resolve(
                options, sp.GetRequiredService<ILoggerFactory>().CreateLogger<GrpcPageTokenKey>()));

            services.TryAddEnumerable(ServiceDescriptor.Singleton<
                IServiceMethodProvider<BifrostDynamicGrpcService>, BifrostGrpcServiceMethodProvider>());
            services.AddScoped<BifrostDynamicGrpcService>();
            services.AddScoped<GrpcReflectionService>();

            // The gRPC port serves only the gRPC services: the host pipeline (GraphQL, OData, S3, …)
            // must not answer on a listener whose posture was declared for gRPC alone.
            services.AddTransient<IStartupFilter, GrpcListenerIsolation.StartupFilter>();
            // The code-declared gRPC listener below makes Kestrel drop the hosting URLs; carry them
            // over so adding the adapter never unbinds the host's own HTTP port.
            ProtocolHostUrlCarryOver.AddTo(services);

            // Adapter lifecycle via the shared adapter/hosted-service pattern.
            services.TryAddSingleton<GrpcWireAdapter>();
            services.AddSingleton<IHostedService>(sp =>
                new ProtocolAdapterHostedService(sp.GetRequiredService<GrpcWireAdapter>()));

            // A dedicated HTTP/2 listener for the gRPC wire. HTTP/2 is required for gRPC framing +
            // trailers; a bind failure on this port aborts host startup.
            //
            // Bound to GrpcWireOptions.BindAddress, which DEFAULTS TO LOOPBACK. This was
            // ListenAnyIP (0.0.0.0) with no override, so registering the adapter exposed the port
            // to every network the host sits on — a posture decision nobody made. Widening it is
            // now explicit in the host's own startup code.
            services.PostConfigure<KestrelServerOptions>(kestrel =>
            {
                connectionLimiter.ReportTo(kestrel.ApplicationServices.GetService<EngineMetrics>());
                kestrel.Listen(options.BindAddress, options.Port, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    // Admission middleware FIRST: Kestrel composes connection middleware so the
                    // first-registered runs outermost — the slot is reserved before the TLS
                    // handshake (configured below) and before any byte is read.
                    listen.Use(next => async connection =>
                    {
                        if (!connectionLimiter.TryAcquire())
                        {
                            connection.Abort();
                            return;
                        }
                        try
                        {
                            await next(connection);
                        }
                        finally
                        {
                            connectionLimiter.Release();
                        }
                    });
                    if (options.RequireTls)
                        ConfigureTls(listen, options);
                });
            });

            return services;
        }

        /// <summary>
        /// Serves the configured certificate on the gRPC listener. <see cref="GrpcWireOptions.RequireTls"/>
        /// used to be validated and then IGNORED — the listener was left as cleartext h2c while startup
        /// logged "TLS: True", so every bearer credential crossed the wire in the clear and the operator
        /// was told the opposite. A guard that reads as protection and does nothing at runtime is worse
        /// than none.
        ///
        /// <para>Any load failure is a startup ABORT with an actionable message — never a silent fall
        /// back to cleartext, which would restore exactly the condition this exists to prevent.</para>
        /// </summary>
        private static void ConfigureTls(ListenOptions listen, GrpcWireOptions options)
        {
            // GrpcWireAdapter validates this too, but its hosted service can run AFTER Kestrel binds;
            // this is the check that actually stands between the config and an open port.
            if (string.IsNullOrWhiteSpace(options.TlsCertificatePath))
                throw new GrpcConfigurationException(
                    "gRPC RequireTls is set but no TlsCertificatePath was configured; refusing to bind "
                    + $"port {options.Port} as cleartext.");

            try
            {
                listen.UseHttps(options.TlsCertificatePath, options.TlsCertificatePassword);
            }
            catch (Exception ex)
            {
                throw new GrpcConfigurationException(
                    $"gRPC RequireTls is set but the TLS certificate at '{options.TlsCertificatePath}' "
                    + "could not be loaded. It must be a PKCS#12 (.pfx) file containing the private key, "
                    + "and TlsCertificatePassword must match. Refusing to bind port "
                    + $"{options.Port} as cleartext.",
                    ex);
            }
        }

        /// <summary>
        /// Loads the endpoint model, then maps the dynamic Get/List/Stream service and the
        /// identity-filtered reflection service into the endpoint pipeline. Requires
        /// <c>UseRouting</c>/endpoint routing (the default in minimal hosting).
        ///
        /// <para>Async because gRPC asks for the method set the moment a service is mapped, and the
        /// method set is generated from the model. Awaiting the model load here keeps startup free
        /// of a blocking wait on async I/O. A schema fault (e.g. a table with no primary key)
        /// surfaces from this await as a <see cref="GrpcSchemaException"/>.</para>
        /// </summary>
        public static async Task MapBifrostGrpcAsync(this IEndpointRouteBuilder endpoints, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            await endpoints.ServiceProvider.GetRequiredService<GrpcContractProvider>().EnsureBuiltAsync(cancellationToken);
            // Both services answer ONLY on the dedicated gRPC listener: Kestrel shares one pipeline
            // across listeners, so an unguarded route answered on any host listener that spoke
            // HTTP/2, bypassing this port's bind address, TLS requirement and admission cap.
            var options = endpoints.ServiceProvider.GetRequiredService<GrpcWireOptions>();
            GrpcListenerIsolation.GuardGrpcEndpoints(endpoints.MapGrpcService<BifrostDynamicGrpcService>(), options);
            GrpcListenerIsolation.GuardGrpcEndpoints(endpoints.MapGrpcService<GrpcReflectionService>(), options);
            // What is left under the service's path is no gRPC call and names no method: 404 here, as
            // for a method that is not available to the caller, and not the host's fallback page.
            var service = endpoints.ServiceProvider.GetRequiredService<GrpcContractProvider>().ServiceFullName;
            endpoints.Map($"/{service}/{{**rest}}", http =>
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            });
        }
    }
}
