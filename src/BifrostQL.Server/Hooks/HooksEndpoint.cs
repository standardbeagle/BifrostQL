using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Hooks
{
    /// <summary>
    /// Mounts the inbound hooks (<c>Hooks</c> section) when the configuration declares routes.
    /// <c>UseBifrostQL</c> and <c>UseBifrostEndpoints</c> call it after authentication has populated
    /// the caller and before the login gate, so a hook route is never sent to a sign-in page and
    /// never served the SPA's <c>index.html</c>: the mount answers every path under it, an unknown
    /// route with 404.
    /// </summary>
    internal static class HooksEndpoint
    {
        /// <summary>
        /// Parses <c>Hooks</c> (an invalid section fails the pipeline build, so the host does not
        /// start) and maps <c>Hooks:Path</c>. No section, or no routes, maps nothing.
        /// </summary>
        public static void MapIfConfigured(IApplicationBuilder app, bool authEnabled)
        {
            var services = app.ApplicationServices;
            var configuration = services.GetService<IConfiguration>();
            if (configuration is null)
                return;
            var settings = HookSettings.FromConfiguration(configuration);
            if (settings is null)
                return;

            var endpoints = services.GetService<PathCache<Inputs>>()
                ?? throw new InvalidOperationException("Inbound hooks need a BifrostQL endpoint: call AddBifrostQL or AddBifrostEndpoints.");
            var logger = services.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.Server.Hooks")
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            var time = services.GetService<TimeProvider>() ?? TimeProvider.System;
            var database = new HookDatabase(settings, endpoints, logger, time);
            var hub = new HookAwaitHub(settings.AwaitChannel, settings.MaxWaiters, settings.MaxWaitersPerCaller, time, logger);

            foreach (var route in settings.Routes)
            {
                if (route.Auth == HookAuth.Session && !authEnabled)
                    logger.LogWarning("Inbound hook '{Route}' is a session route, but authentication is off: it answers 401 to every call.", route.Name);
                if (route.Signature is not null && route.DeliveryIdHeader is not null)
                    logger.LogWarning("Inbound hook '{Route}' takes its delivery id from a header no signature covers: a replayed delivery with a new id is stored again. Prefer DeliveryIdPath, inside the signed body.", route.Name);
                if (route.Signature?.Scheme == HookSignatureScheme.HmacSha256 && route.Handler == HookHandlerKind.Function)
                    logger.LogWarning("Inbound hook '{Route}' checks an hmac-sha256 signature, which signs no timestamp: a captured call can be replayed at any time, so its function must be idempotent.", route.Name);
                if (route.Auth == HookAuth.Anonymous && route.Signature is null && route.Handler == HookHandlerKind.Inbox)
                    logger.LogWarning("Inbound hook '{Route}' stores anonymous, unsigned calls in the inbox: anyone can add a row. Add a Signature unless that is intended.", route.Name);
            }
            logger.LogInformation("Inbound hooks mounted at {Path}: {Routes}.", settings.Path,
                string.Join(", ", settings.Routes.Select(r => r.Name)));

            var lifetime = services.GetService<IHostApplicationLifetime>();
            if (lifetime is not null)
            {
                // Checked once the host is up, so a missing table or function is named in the log at
                // startup rather than at the first call. Whatever fails here, a later call checks again.
                lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
                {
                    try
                    {
                        await database.ResolveAsync(lifetime.ApplicationStopping).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Inbound hooks: the startup check could not run; a later call retries it.");
                    }
                }));
                lifetime.ApplicationStopping.Register(() => _ = hub.DisposeAsync().AsTask());
            }

            app.Map(settings.Path, branch => branch.UseMiddleware<HooksMiddleware>(settings, database, hub, time, logger));
        }
    }
}
