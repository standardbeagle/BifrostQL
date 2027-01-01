using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BifrostQL.Core.Model;

namespace BifrostQL.Server
{
    public static partial class BifrostServiceCollectionExtensions
    {
        /// <summary>
        /// Registers local DB-backed user login for self-hosted deployments. The app-user
        /// table lives in the same database BifrostQL serves, reached through a server-side
        /// <see cref="IDbConnFactory"/> built from <paramref name="connectionString"/> — the
        /// database credentials never reach the client. Adds cookie authentication and the
        /// <see cref="BifrostQL.Server.Auth.LocalUserStore"/>; pair with
        /// <c>UseBifrostLocalAuth()</c> to map the login/logout endpoints. The app-user table is not
        /// served by any endpoint until a metadata rule names it
        /// (<see cref="BifrostQL.Server.Auth.LocalAuthOptions.UserTable"/>).
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="connectionString">
        /// Connection string for the database holding the app-user rows. Typically the same
        /// <c>bifrost</c> connection string the GraphQL endpoint uses.
        /// </param>
        /// <param name="configure">Optional table/column and endpoint-path configuration.</param>
        public static IServiceCollection AddBifrostLocalAuth(
            this IServiceCollection services,
            string connectionString,
            Action<BifrostQL.Server.Auth.LocalAuthOptions>? configure = null)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("A connection string is required for local auth.", nameof(connectionString));

            var options = new BifrostQL.Server.Auth.LocalAuthOptions();
            configure?.Invoke(options);

            // Constructed now so an invalid attempt budget fails at startup, not on first login.
            var loginLimiter = BifrostQL.Server.Auth.LocalLoginRateLimiter.From(options);
            options.Validate();
            var connFactory = DbConnFactoryResolver.Create(connectionString);

            services.AddSingleton(options);
            services.AddSingleton(loginLimiter);
            services.AddSingleton(connFactory);
            services.AddSingleton(sp => new BifrostQL.Server.Auth.LocalUserStore(
                sp.GetRequiredService<IDbConnFactory>(),
                sp.GetRequiredService<BifrostQL.Server.Auth.LocalAuthOptions>()));
            // Sessions, lockouts, password history and the audit trail live in Bifrost-owned tables
            // beside the app-user rows. A host may register its own ILocalAuthStateStore first.
            services.TryAddSingleton<BifrostQL.Server.Auth.ILocalAuthStateStore>(sp =>
                new BifrostQL.Server.Auth.DbLocalAuthStateStore(sp.GetRequiredService<IDbConnFactory>()));
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                new BifrostQL.Server.Auth.LocalAuthStateProvisioner(
                    sp.GetRequiredService<BifrostQL.Server.Auth.ILocalAuthStateStore>(),
                    sp.GetRequiredService<BifrostQL.Server.Auth.LocalMfaService>()));
            services.AddHostedService<BifrostQL.Server.Auth.SignInTableNotice>();
            // TOTP secrets are sealed by the field-encryption seam: the host's IRootKeyProvider and
            // IDataEncryptionKeyStore, under LocalAuthOptions.MfaKeyRef. Missing ones fail the start.
            BifrostServiceRegistrar.AddEnvelopeKeyManager(services);
            services.AddSingleton(BifrostQL.Server.Auth.LocalMfaRateLimiter.From(options));
            services.AddSingleton(sp => new BifrostQL.Server.Auth.LocalMfaService(
                sp.GetRequiredService<BifrostQL.Server.Auth.ILocalAuthStateStore>(),
                sp.GetRequiredService<BifrostQL.Server.Auth.LocalAuthOptions>(),
                () => sp.GetService<BifrostQL.Core.Crypto.EnvelopeKeyManager>()));
            services.AddSingleton(sp => new BifrostQL.Server.Auth.LocalAuthAudit(
                sp.GetRequiredService<BifrostQL.Server.Auth.ILocalAuthStateStore>(),
                sp.GetServices<BifrostQL.Server.Auth.IAuthAuditSink>(),
                sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()));
            services.AddSingleton(sp => new BifrostQL.Server.Auth.LocalSessionManager(
                sp.GetRequiredService<BifrostQL.Server.Auth.ILocalAuthStateStore>(),
                sp.GetRequiredService<BifrostQL.Server.Auth.LocalAuthAudit>(),
                sp.GetRequiredService<BifrostQL.Server.Auth.LocalAuthOptions>()));
            services.AddSingleton(sp => new BifrostQL.Server.Auth.LocalAuthAdministration(
                sp.GetRequiredService<BifrostQL.Server.Auth.LocalSessionManager>(),
                sp.GetRequiredService<BifrostQL.Server.Auth.ILocalAuthStateStore>(),
                sp.GetRequiredService<BifrostQL.Server.Auth.LocalAuthAudit>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System));

            // One cookie scheme, shared with AddBifrostQL's OIDC login (either call order).
            BifrostServiceRegistrar.AddCookieScheme(services);
            services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme);
            services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, cookieOptions =>
                {
                    cookieOptions.LoginPath = options.LoginPath;
                    cookieOptions.LogoutPath = options.LogoutPath;
                    // Absolute lifetime: activity never extends a session past SessionLifetime,
                    // so a stolen cookie has a fixed end. Revalidation keeps its claims current.
                    cookieOptions.ExpireTimeSpan = options.SessionLifetime;
                    cookieOptions.SlidingExpiration = false;
                    cookieOptions.Events.OnValidatePrincipal = BifrostQL.Server.Auth.LocalAuthEndpoint.ValidateSessionAsync;
                });
            // The session clock and the revalidation clock are one clock: a host-registered
            // TimeProvider drives both cookie expiry and LocalAuthEndpoint's revalidation stamp.
            services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
                .PostConfigure<IServiceProvider>((cookieOptions, sp) =>
                    cookieOptions.TimeProvider = sp.GetService<TimeProvider>() ?? cookieOptions.TimeProvider);

            return services;
        }

        /// <summary>
        /// The tables <see cref="AddBifrostLocalAuth"/> signs users in from, read from the collection
        /// when an endpoint loads its model: by then registration is over, so the order of the calls
        /// does not matter.
        /// </summary>
        internal static IReadOnlyList<SignInTable> SignInTablesOf(IServiceCollection services)
            => services.Where(d => !d.IsKeyedService)
                .Select(d => d.ImplementationInstance)
                .OfType<BifrostQL.Server.Auth.LocalAuthOptions>()
                .Select(o => new SignInTable(o.UserTable, o.PasswordHashColumn, o.RolesColumn))
                .ToList();

        /// <summary>
        /// Registers OIDC claim mappers so authenticated Microsoft 365 and Google principals
        /// normalize to the same <see cref="Core.Auth.AppIdentity"/> contract local auth
        /// produces. Each mapper is keyed by the issuer URL of the OIDC provider it maps;
        /// <c>UseUiAuth()</c> selects a mapper by the principal's <c>iss</c> claim and
        /// re-issues the cookie in the shared local-auth claim shape. Pair with the
        /// <c>AddOpenIdConnect("oauth2", ...)</c> wiring already configured by AddBifrostQL.
        /// The pairs compose with the one <c>JwtSettings:Mapper</c> registers for
        /// <c>JwtSettings:Authority</c>, and with earlier calls; an issuer registered twice
        /// throws <see cref="ArgumentException"/> at registration.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="configure">
        /// Registers issuer-to-mapper pairs (e.g. the Entra tenant authority to a
        /// <see cref="BifrostQL.Server.Auth.Microsoft365ClaimMapper"/>, Google's issuer to a
        /// <see cref="BifrostQL.Server.Auth.GoogleClaimMapper"/>).
        /// </param>
        public static IServiceCollection AddBifrostOidcClaimMappers(
            this IServiceCollection services,
            Action<BifrostQL.Server.Auth.OidcClaimMapperBuilder> configure)
        {
            if (configure == null)
                throw new ArgumentException("A mapper configuration callback is required.", nameof(configure));

            var builder = new BifrostQL.Server.Auth.OidcClaimMapperBuilder();
            configure(builder);

            AddOidcIssuerMappers(services, builder.Build());
            return services;
        }

        /// <summary>
        /// Adds issuer-to-mapper pairs and, once, the <see cref="BifrostQL.Server.Auth.OidcClaimMapperRegistry"/>
        /// built from every pair in the collection. A blank issuer, a null mapper or an issuer
        /// already registered throws here, at startup, with the registry's own checks.
        /// </summary>
        internal static void AddOidcIssuerMappers(
            IServiceCollection services,
            IEnumerable<KeyValuePair<string, BifrostQL.Server.Auth.IOidcClaimMapper>> pairs)
        {
            var existing = services
                .Select(d => d.ImplementationInstance)
                .OfType<BifrostQL.Server.Auth.OidcIssuerMapperEntry>()
                .Select(e => new KeyValuePair<string, BifrostQL.Server.Auth.IOidcClaimMapper>(e.Issuer, e.Mapper));
            var added = pairs.ToList();
            // The registry constructor is the one validator: blank issuer, null mapper, duplicate.
            _ = new BifrostQL.Server.Auth.OidcClaimMapperRegistry(existing.Concat(added));

            foreach (var pair in added)
                services.AddSingleton(new BifrostQL.Server.Auth.OidcIssuerMapperEntry(pair.Key, pair.Value));
            services.TryAddSingleton(sp => new BifrostQL.Server.Auth.OidcClaimMapperRegistry(
                sp.GetServices<BifrostQL.Server.Auth.OidcIssuerMapperEntry>()
                    .Select(e => new KeyValuePair<string, BifrostQL.Server.Auth.IOidcClaimMapper>(e.Issuer, e.Mapper))));
        }

        /// <summary>
        /// Registers a per-request grant resolver (scoped). The resolver runs once per
        /// user-context assembly, for authenticated principals, at the single point
        /// every transport builds that context; its grants are unioned into the
        /// <c>permissions</c> context key before any security module reads it. A
        /// database read per assembly is the expected shape (a permission change
        /// takes effect on the next request, not at token expiry); caching is the
        /// application's business. Transport shape: pgwire, RESP and LDAP assemble
        /// identity once per CONNECTION at login (a permission change takes effect on
        /// the next connection), and the Prometheus scrape service identity runs it once
        /// per scrape. The resolver is awaited on the request path; no
        /// thread blocks on it. Fail closed: a throwing
        /// resolver empties the permission set for that request and logs a Warning;
        /// a null result is treated as empty.
        /// </summary>
        public static IServiceCollection AddBifrostGrantResolver<T>(this IServiceCollection services)
            where T : class, Core.Auth.IGrantResolver
        {
            services.AddScoped<Core.Auth.IGrantResolver, T>();
            return services;
        }

        /// <summary>
        /// Delegate overload of <see cref="AddBifrostGrantResolver{T}"/>. The delegate
        /// receives the request's identity, the request's <see cref="IServiceProvider"/>
        /// (resolve scoped services such as a DbContext from it), and the request's
        /// cancellation token.
        /// </summary>
        public static IServiceCollection AddBifrostGrantResolver(
            this IServiceCollection services,
            Func<Core.Auth.AppIdentity, IServiceProvider, CancellationToken, ValueTask<IReadOnlyCollection<string>>> resolve)
        {
            if (resolve == null)
                throw new ArgumentNullException(nameof(resolve));
            services.AddScoped<Core.Auth.IGrantResolver>(sp => new DelegateGrantResolver(sp, resolve));
            return services;
        }

        private sealed class DelegateGrantResolver : Core.Auth.IGrantResolver
        {
            private readonly IServiceProvider _services;
            private readonly Func<Core.Auth.AppIdentity, IServiceProvider, CancellationToken, ValueTask<IReadOnlyCollection<string>>> _resolve;

            public DelegateGrantResolver(
                IServiceProvider services,
                Func<Core.Auth.AppIdentity, IServiceProvider, CancellationToken, ValueTask<IReadOnlyCollection<string>>> resolve)
            {
                _services = services;
                _resolve = resolve;
            }

            public ValueTask<IReadOnlyCollection<string>> ResolveAsync(Core.Auth.AppIdentity identity, CancellationToken ct)
                => _resolve(identity, _services, ct);
        }
    }
}
