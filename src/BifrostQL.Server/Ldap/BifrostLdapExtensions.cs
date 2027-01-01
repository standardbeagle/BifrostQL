using BifrostQL.Core.Observers;
using BifrostQL.Core.Resolvers;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Ldap
{
    /// <summary>
    /// Registration for the opt-in LDAPv3 protocol front door. Wires the per-connection
    /// <see cref="LdapConnectionHandler"/> onto a plain-TCP Kestrel listener and registers the
    /// <see cref="LdapWireAdapter"/> lifecycle via the standard adapter/hosted-service pattern
    /// (mirrors <c>AddBifrostResp</c> / <c>AddBifrostPgwire</c>). The front door does not exist
    /// unless a host calls this — there is no ambient LDAP listener.
    /// </summary>
    public static class BifrostLdapExtensions
    {
        /// <summary>
        /// Adds the LDAP front door. The options are validated eagerly here so a misconfigured limit
        /// (or an illegal port) fails at registration rather than after the listener binds, and again
        /// at <see cref="LdapWireAdapter.StartAsync"/> so host startup aborts on any invalid config.
        /// </summary>
        public static IServiceCollection AddBifrostLdap(this IServiceCollection services, Action<LdapWireOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            var options = new LdapWireOptions();
            configure(options);
            LdapWireAdapter.Validate(options);
            services.AddSingleton(options);

            // Resolve the certificate ONCE, here, before any listener binds: a configured-but-unusable
            // certificate throws now rather than degrading a confidential listener to cleartext later.
            // Null means the deployment configured none — a cleartext-only front door.
            var tls = LdapTlsProvider.Create(options);
            if (tls is null && options.LdapsPort is { } unusablePort)
                throw new LdapConfigurationException(
                    $"ldap LdapsPort {unusablePort} was configured but no TLS certificate was: set ServerCertificate "
                    + "or TlsCertificatePath. Refusing to start an LDAPS listener with nothing to present.");
            if (tls is not null)
                services.TryAddSingleton(tls);

            // One process-wide connection limiter shared across every connection — BOTH listeners, so
            // MaxConnections stays this front door's TOTAL ceiling rather than doubling per open port.
            services.TryAddSingleton(new LdapConnectionLimiter(options.MaxConnections));

            // The simple-bind authenticator exists ONLY when a deployment has registered BOTH
            // required seams — an ILdapCredentialStore (resolve DN -> hash) and an ILdapPasswordHasher
            // (bcrypt/Argon2id verify). Absent either, the handler is built without an authenticator
            // and refuses binds with unwillingToPerform: there is no default ambient credential
            // store and no plaintext path, so authentication is fail-closed by construction (criterion 1).
            // A single per-adapter connection handler resolved once by the Kestrel listener from DI.
            services.TryAddSingleton<LdapConnectionHandler>(sp =>
            {
                var store = sp.GetService<ILdapCredentialStore>();
                var hasher = sp.GetService<ILdapPasswordHasher>();
                var authenticator = store is null || hasher is null
                    ? null
                    : new LdapBindAuthenticator(
                        store, hasher,
                        sp.GetService<IBifrostAuthContextFactory>() ?? BifrostAuthContextFactory.Instance,
                        options,
                        services: sp,
                        rateLimiter: null,
                        observer: sp.GetService<ILdapBindObserver>(),
                        clock: null,
                        logger: sp.GetService<ILogger<LdapBindAuthenticator>>());
                // Search exists only when a read seam is registered. Absent one there is no ambient
                // read path at all: the handler answers every search with unwillingToPerform, so a
                // listener registered without BifrostQL serves no data rather than serving it
                // unscoped.
                var reads = sp.GetService<IQueryIntentExecutor>();
                var search = reads is null
                    ? null
                    : new LdapSearchExecutor(
                        reads, options,
                        cookieSecret: null,
                        clock: null,
                        logger: sp.GetService<ILogger<LdapSearchExecutor>>());

                return new LdapConnectionHandler(
                    options,
                    sp.GetRequiredService<LdapConnectionLimiter>(),
                    authenticator,
                    sp.GetService<LdapTlsProvider>(),
                    search,
                    sp.GetService<ILogger<LdapConnectionHandler>>());
            });

            // The LDAPS listener, when a port was configured. It reuses the cleartext handler's
            // session loop after its handshake, so both surfaces enforce one set of rules.
            if (tls is not null && options.LdapsPort is not null)
                services.TryAddSingleton(sp => new LdapsConnectionHandler(
                    options,
                    sp.GetRequiredService<LdapConnectionLimiter>(),
                    tls,
                    sp.GetRequiredService<LdapConnectionHandler>(),
                    sp.GetService<ILogger<LdapsConnectionHandler>>()));

            // Adapter lifecycle via the shared adapter/hosted-service pattern.
            services.TryAddSingleton<LdapWireAdapter>();
            // The endpoint is checked as the host resolves its hosted services, the first point the
            // registered endpoints are known: a misspelled or missing name aborts host startup before
            // any listener binds, instead of failing every query.
            services.AddSingleton<IHostedService>(sp =>
            {
                MountAuthRequirement.RequireOneServedEndpoint(sp, options.Endpoint,
                    nameof(AddBifrostLdap), $"{nameof(LdapWireOptions)}.{nameof(LdapWireOptions.Endpoint)}");
                return new ProtocolAdapterHostedService(sp.GetRequiredService<LdapWireAdapter>());
            });

            // The code-declared listener below makes Kestrel drop the hosting URLs (UseUrls,
            // ASPNETCORE_URLS, --urls); carry them over so adding the adapter never unbinds the
            // host's own HTTP port.
            ProtocolHostUrlCarryOver.AddTo(services);

            // Bind a plain-TCP listener; the handler speaks LDAP/BER directly on the raw socket. The
            // bind address is the declared exposure posture — loopback unless the host widened it
            // explicitly — never an ambient wildcard (AGENTS.md "Listener exposure posture").
            services.PostConfigure<KestrelServerOptions>(kestrel =>
            {
                kestrel.ApplicationServices.GetRequiredService<LdapConnectionLimiter>()
                    .ReportTo(kestrel.ApplicationServices.GetService<EngineMetrics>());

                kestrel.Listen(options.BindAddress, options.Port, listen =>
                    listen.UseConnectionHandler<LdapConnectionHandler>());

                // LDAPS: implicit TLS on its own port, same declared bind address, so both ports of
                // this front door carry one exposure posture.
                if (options.LdapsPort is { } ldapsPort)
                    kestrel.Listen(options.BindAddress, ldapsPort, listen =>
                        listen.UseConnectionHandler<LdapsConnectionHandler>());
            });

            return services;
        }
    }
}
