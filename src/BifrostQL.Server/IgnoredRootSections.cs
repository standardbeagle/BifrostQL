using BifrostQL.Core.Crypto;
using BifrostQL.Server.Auth.ApiTokens;
using BifrostQL.Server.OData;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// Says at start which root sections a host built with <c>AddBifrostEndpoints</c> carries and
    /// does not read: <c>AddBifrostQL</c> alone turns <c>ApiTokens</c>, <c>OData</c> and
    /// <c>Encryption</c> into services. What the host set up in code instead is not reported. Only
    /// a warning, so that a host that runs with such a section keeps starting.
    /// </summary>
    internal static class IgnoredRootSections
    {
        public static void Warn(IServiceProvider services)
        {
            var configuration = services.GetService<IConfiguration>();
            var registered = services.GetService<IServiceProviderIsService>();
            if (configuration is null || registered is null)
                return;

            var ignored = new List<string>();
            if (Has(ApiTokenSettings.SectionName) && !registered.IsService(typeof(ApiTokenSettings)))
                ignored.Add(ApiTokenSettings.SectionName);
            // OData with Enabled absent or false asks for nothing on any host.
            if (bool.TryParse(configuration[ODataOptions.SectionName + ":Enabled"], out var odata) && odata
                && !registered.IsService(typeof(ODataOptions)))
                ignored.Add(ODataOptions.SectionName);
            if (Has("Encryption") && !(registered.IsService(typeof(IRootKeyProvider)) && registered.IsService(typeof(IDataEncryptionKeyStore))))
                ignored.Add("Encryption");
            if (ignored.Count == 0)
                return;
            services.GetService<ILoggerFactory>()?.CreateLogger(typeof(IgnoredRootSections)).LogWarning(
                "Ignored configuration sections: {Sections}. A host built with AddBifrostEndpoints does not read them, so what " +
                "they set up is missing. Use AddBifrostQL for a host that needs them. In code, AddODataEndpoint enables OData, and an " +
                "IRootKeyProvider with an IDataEncryptionKeyStore enables field encryption.",
                string.Join(", ", ignored));

            bool Has(string name) => configuration.GetSection(name).Exists();
        }
    }
}
