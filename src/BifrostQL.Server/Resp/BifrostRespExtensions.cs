using BifrostQL.Core.Observers;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// Registration for the Redis RESP-protocol front door. Wires the per-connection
    /// <see cref="RespConnectionHandler"/> onto a Kestrel listener (plain TCP by default;
    /// TLS-terminated when <see cref="RespWireOptions.ServerCertificate"/> is set) and registers
    /// the <see cref="RespWireAdapter"/> lifecycle via the standard adapter/hosted-service pattern
    /// (mirrors <c>AddBifrostPgwire</c>).
    /// </summary>
    public static class BifrostRespExtensions
    {
        /// <summary>
        /// Adds the RESP front door. The host must separately register an
        /// <see cref="IRespCredentialStore"/> (the identity source AUTH authenticates against) —
        /// a hard requirement, resolved fail-fast at startup, so an auth-required port can never
        /// come up without an identity source. It also registers the built-in command handlers: GET,
        /// MGET, EXISTS, TYPE, HGETALL, HGET, HMGET, SCAN, and the SET, HSET, HMSET, DEL and MSET write
        /// commands.
        /// Any other <see cref="IRespCommandHandler"/> registered in DI joins the connection
        /// handler's dispatch table.
        /// </summary>
        public static IServiceCollection AddBifrostResp(this IServiceCollection services, Action<RespWireOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            var options = new RespWireOptions();
            configure(options);
            services.AddSingleton(options);

            // The per-connection handler is resolved by the Kestrel listener from DI. A single
            // instance is shared across all connections (Kestrel resolves it once), so the
            // admission counter it consults must be the SAME instance for every connection. It is
            // captured here rather than resolved later because the admission middleware below runs
            // outside the DI-resolved handler, and both must consult the one counter.
            var connectionLimiter = new RespConnectionLimiter(options.MaxConnections);
            services.TryAddSingleton(connectionLimiter);
            services.TryAddSingleton<RespConnectionHandler>();
            // A separate, small cap on peers being told they were refused.
            var pendingRefusals = new RespConnectionLimiter(MaxPendingRefusals);

            // Slice-2 read commands attach at the IRespCommandHandler seam — the connection handler
            // indexes every registered handler by name for dispatch, with no edit to the loop. All
            // reads route through IQueryIntentExecutor under the session identity, so the security
            // transformer pipeline is unskippable.
            services.AddSingleton<IRespCommandHandler, RespGetCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespMGetCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespExistsCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespTypeCommandHandler>();

            // Slice-3 hash commands reuse the same single-row read path; the row is projected as a
            // field/value hash (HGETALL) or a single visible column (HGET).
            services.AddSingleton<IRespCommandHandler, RespHGetAllCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespHGetCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespHMGetCommandHandler>();

            // How long a SCAN cursor stays usable. The positions themselves are per connection.
            services.TryAddSingleton(new RespScanCursorPolicy(options.ScanCursorTtl));

            // Slice-4 SCAN maps <table>:* to keyset pagination over the table's primary key, enumerated
            // through IQueryIntentExecutor under the session identity so only visible PKs are emitted.
            services.AddSingleton<IRespCommandHandler, RespScanCommandHandler>();

            // Slice-5 WRITE commands (SET/MSET/HSET/HMSET/DEL) route through IMutationIntentExecutor under the
            // session identity, so the full mutation transformer chain (tenant scoping, audit actor,
            // soft-delete, field-encryption-on-write, CDC/history hooks) is unskippable. They are gated
            // OFF BY DEFAULT: each handler refuses with a clean -ERR and executes nothing unless the
            // deployment set RespWireOptions.EnableWrites — registering them here is inert until then.
            services.AddSingleton<IRespCommandHandler, RespSetCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespHSetCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespHMSetCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespDelCommandHandler>();
            services.AddSingleton<IRespCommandHandler, RespMSetCommandHandler>();

            // Adapter lifecycle via the shared adapter/hosted-service pattern.
            services.TryAddSingleton<RespWireAdapter>();
            // The endpoint is checked as the host resolves its hosted services, the first point the
            // registered endpoints are known: a misspelled or missing name aborts host startup before
            // any listener binds, instead of failing every query.
            services.AddSingleton<IHostedService>(sp =>
            {
                MountAuthRequirement.RequireOneServedEndpoint(sp, options.Endpoint,
                    nameof(AddBifrostResp), $"{nameof(RespWireOptions)}.{nameof(RespWireOptions.Endpoint)}");
                return new ProtocolAdapterHostedService(sp.GetRequiredService<RespWireAdapter>());
            });

            // The code-declared listener below makes Kestrel drop the hosting URLs (UseUrls,
            // ASPNETCORE_URLS, --urls); carry them over so adding the adapter never unbinds the
            // host's own HTTP port.
            ProtocolHostUrlCarryOver.AddTo(services);

            // Bind the listener; the handler speaks RESP on the (optionally TLS-terminated) socket.
            //
            // Bound to RespWireOptions.BindAddress, which DEFAULTS TO LOOPBACK. This was
            // ListenAnyIP (0.0.0.0) with no override, so registering the adapter published a Redis
            // front door on every network the host sits on — a posture decision nobody made.
            // Widening it is now explicit in the host's own startup code.
            //
            // When RespWireOptions.ServerCertificate is set, Kestrel performs the TLS handshake
            // BEFORE the connection handler sees any byte, so AUTH credentials never cross the
            // wire in the clear. Registered before UseConnectionHandler: the HTTPS connection
            // middleware must wrap the handler (Kestrel runs connection middleware in
            // registration order).
            services.PostConfigure<KestrelServerOptions>(kestrel =>
            {
                connectionLimiter.ReportTo(kestrel.ApplicationServices.GetService<EngineMetrics>());
                kestrel.Listen(options.BindAddress, options.Port, listen =>
                {
                    // ADMISSION FIRST — ahead of UseHttps. Kestrel composes connection middleware
                    // so the first-registered runs outermost, which is the only place the slot can
                    // be reserved at ACCEPT. Held inside the connection handler it was taken after
                    // the TLS handshake, so a peer that never sent a ClientHello cost a connection
                    // and a TLS state machine the cap could not see: that bounds admitted sessions,
                    // not the work an unauthenticated peer can force. Mirrors the gRPC listener.
                    listen.Use(next => async connection =>
                    {
                        if (!connectionLimiter.TryAcquire())
                        {
                            await RefuseAsync(connection, options, pendingRefusals);
                            return;
                        }
                        // Tells the handler the slot is already held, so it does not take a second
                        // one for the same connection and halve the effective cap.
                        connection.Items[RespConnectionHandler.AdmittedItemKey] = true;
                        try
                        {
                            await next(connection);
                        }
                        finally
                        {
                            connectionLimiter.Release();
                        }
                    });
                    if (options.ServerCertificate is not null)
                        listen.UseHttps(options.ServerCertificate);
                    listen.UseConnectionHandler<RespConnectionHandler>();
                });
            });

            return services;
        }

        /// <summary>
        /// Turns away an over-cap connection. A cleartext peer is sent the RESP refusal and then
        /// read from until it closes: closing a socket with the peer's first command still unread
        /// resets the connection, and the reset takes the reply with it. That wait is bounded three
        /// ways — <see cref="RefusalTimeout"/> for the write and the read together,
        /// <see cref="MaxRefusalDrainBytes"/> read and discarded, and
        /// <see cref="MaxPendingRefusals"/> peers waiting at once; past the last a peer is closed
        /// unanswered. On a TLS listener the refusal happens before the handshake, where no RESP
        /// byte can be spoken and no handshake is spent on a refused peer, so the connection is
        /// simply aborted. Either way no command is interpreted and no admission slot is held.
        /// </summary>
        private static async Task RefuseAsync(
            ConnectionContext connection, RespWireOptions options, RespConnectionLimiter pending)
        {
            if (options.ServerCertificate is not null || !pending.TryAcquire())
            {
                connection.Abort();
                return;
            }
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                    ProtocolConnectionClose.Requested(connection));
                deadline.CancelAfter(options.WriteTimeout < RefusalTimeout ? options.WriteTimeout : RefusalTimeout);

                await connection.Transport.Output.WriteAsync(
                    Encoding.ASCII.GetBytes($"-{RespProtocol.TooManyConnectionsError}\r\n"), deadline.Token);

                var input = connection.Transport.Input;
                long drained = 0;
                while (drained <= MaxRefusalDrainBytes)
                {
                    var read = await input.ReadAsync(deadline.Token);
                    drained += read.Buffer.Length;
                    input.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted || read.IsCanceled)
                        break;
                }
            }
            // The deadline, or a peer that reset first: there is nobody left to tell.
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }
            finally
            {
                pending.Release();
            }
        }

        /// <summary>How long a refused peer may take to receive the refusal and close.</summary>
        private static readonly TimeSpan RefusalTimeout = TimeSpan.FromSeconds(1);

        /// <summary>Refused peers that may be waited on at once.</summary>
        private const int MaxPendingRefusals = 16;

        /// <summary>Bytes read and discarded from a refused peer before it is closed regardless.</summary>
        private const int MaxRefusalDrainBytes = 4096;
    }
}
