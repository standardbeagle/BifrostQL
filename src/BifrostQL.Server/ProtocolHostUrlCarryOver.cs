using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BifrostQL.Server
{
    /// <summary>
    /// Keeps the host's hosting URLs bound once a protocol adapter adds its own listener. The
    /// gRPC, RESP, pgwire and LDAP listeners are declared in code
    /// (<see cref="KestrelServerOptions.Listen(IPAddress, int, Action{ListenOptions})"/>), and
    /// Kestrel treats ANY code-declared endpoint as replacing the URLs from <c>UseUrls</c>,
    /// <c>ASPNETCORE_URLS</c> or <c>--urls</c> ("Overriding address(es)..."), so registering an
    /// adapter silently unbound the host's own HTTP port (its GraphQL endpoint with it).
    ///
    /// <para>The hosting layer copies those URLs into <see cref="IServerAddressesFeature"/> before
    /// it builds the pipeline, and Kestrel binds only at start, so this startup filter turns each
    /// URL into a code-declared listener next to the adapters' and clears the list. Each adapter
    /// registers it through <see cref="AddTo"/>, which adds it once however many adapters a host
    /// registers. <c>UseBifrostHttp3</c> does not: it declares the host's own HTTPS and HTTP
    /// endpoints, which replace the hosting URLs by design. Endpoints from
    /// the <c>Kestrel:Endpoints</c> configuration section are already additive and are untouched.
    /// With <see cref="KestrelServerOptions"/>' <c>PreferHostingUrls</c> set, Kestrel binds the
    /// URLs itself, so nothing is carried. A URL Kestrel could not have bound either fails startup
    /// here, which is what Kestrel would have done.</para>
    /// </summary>
    internal sealed class ProtocolHostUrlCarryOver : IStartupFilter
    {
        private readonly IOptions<KestrelServerOptions> _kestrel;
        private readonly ILogger<ProtocolHostUrlCarryOver> _logger;

        /// <summary>Registers the carry-over once, whichever adapters register it.</summary>
        internal static void AddTo(IServiceCollection services) =>
            services.TryAddEnumerable(ServiceDescriptor.Transient<IStartupFilter, ProtocolHostUrlCarryOver>());

        public ProtocolHostUrlCarryOver(IOptions<KestrelServerOptions> kestrel, ILogger<ProtocolHostUrlCarryOver> logger)
        {
            _kestrel = kestrel;
            _logger = logger;
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var addresses = app.ServerFeatures.Get<IServerAddressesFeature>();
            if (addresses is not null && !addresses.PreferHostingUrls && !addresses.Addresses.IsReadOnly && addresses.Addresses.Count > 0)
            {
                // Read only when there is a URL to carry. Materializing KestrelServerOptions runs
                // every adapter's PostConfigure listener callback, and RESP/pgwire/LDAP resolve
                // their connection handler there from KestrelServerOptions.ApplicationServices,
                // which only Kestrel's own setup assigns: on a host without Kestrel (TestServer,
                // no hosting URLs) the read threw NullReferenceException at startup.
                var kestrel = _kestrel.Value;
                foreach (var url in addresses.Addresses)
                {
                    Bind(kestrel, BindingAddress.Parse(url));
                    _logger.LogDebug("Hosting URL {Url} carried onto Kestrel beside the protocol listeners.", url);
                }
                addresses.Addresses.Clear();
            }
            next(app);
        };

        private static void Bind(KestrelServerOptions kestrel, BindingAddress address)
        {
            Action<ListenOptions> configure = string.Equals(address.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                ? listen => listen.UseHttps()
                : _ => { };

            if (address.IsNamedPipe)
            {
                kestrel.ListenNamedPipe(address.NamedPipeName, configure);
                return;
            }
            if (address.IsUnixPipe)
            {
                kestrel.ListenUnixSocket(address.UnixPipePath, configure);
                return;
            }
            if (string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                kestrel.ListenLocalhost(address.Port, configure);
                return;
            }
            if (IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip))
            {
                kestrel.Listen(ip, address.Port, configure);
                return;
            }
            // "*", "+", or a host name: Kestrel binds every interface for these, as it would have.
            kestrel.ListenAnyIP(address.Port, configure);
        }
    }
}
