using BifrostQL.Core.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// Warns at startup about a name in a profile's <c>modules</c> list that no registered module has.
    /// The profile runs without the module the operator meant, which nothing else says. A warning and
    /// not a refusal: a profile may name a module only some of its hosts register.
    /// </summary>
    internal sealed class UnknownProfileModuleWarning : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var logger = app.ApplicationServices.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.Server.Profiles");
            if (logger is not null)
                Warn(app.ApplicationServices, logger);
            next(app);
        };

        private static void Warn(IServiceProvider services, ILogger logger)
        {
            var listed = services.GetRequiredService<BifrostProfileRegistry>().All
                .Where(profile => profile.Modules is { Length: > 0 }).ToList();
            if (listed.Count == 0)
                return;

            var known = ((IEnumerable<object>)services.GetRequiredService<IFilterTransformers>())
                .Concat(services.GetRequiredService<IMutationTransformers>())
                .Concat(services.GetRequiredService<IQueryObservers>())
                .OfType<IModuleNamed>().Select(module => module.ModuleName)
                .Concat(ModuleApiRegistry.Modules.Select(module => module.ModuleName))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var profile in listed)
            {
                var unknown = profile.Modules!.Where(name => !known.Contains(name)).ToList();
                if (unknown.Count > 0)
                    logger.LogWarning(
                        "Profile '{Profile}' lists unknown modules: {Unknown}. No registered module has that name, so it has " +
                        "no effect. Registered modules: {Known}.",
                        profile.Name, string.Join(", ", unknown.Select(name => $"'{name}'")),
                        string.Join(", ", known.Order(StringComparer.Ordinal)));
            }
        }
    }
}
