using BifrostQL.Server.SchemaReload;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Mcp
{
    public static class DeclarativeToolServiceCollectionExtensions
    {
        /// <summary>Registers a declarative MCP tool document read from <paramref name="filePath"/> at host start.</summary>
        public static IServiceCollection AddBifrostMcpTools(
            this IServiceCollection services,
            string filePath)
            => services.AddBifrostMcpTools(new FileDeclarativeToolDocumentSource(filePath));

        /// <summary>
        /// Registers a document read from a stream <paramref name="openStream"/> opens at host start.
        /// Nothing is read at registration; the loader disposes the stream.
        /// </summary>
        public static IServiceCollection AddBifrostMcpTools(
            this IServiceCollection services,
            Func<CancellationToken, Task<Stream>> openStream,
            string description = "stream")
            => services.AddBifrostMcpTools(new StreamDeclarativeToolDocumentSource(openStream, description));

        /// <summary>
        /// Registers a declarative MCP tool document from <paramref name="source"/>. Nothing is read at
        /// registration; the document loads at host start.
        /// </summary>
        public static IServiceCollection AddBifrostMcpTools(
            this IServiceCollection services,
            IDeclarativeToolDocumentSource source)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(source);

            // Nothing is read here: registration is synchronous, and the document is read with
            // async I/O by the provider. The validator's StartAsync forces that read, so a missing
            // or malformed document still fails the host start, before any tool is served.
            services.AddSingleton(source);
            services.AddSingleton(provider =>
            {
                // The document's warnings belong in the application's log, not in Trace.
                var logger = provider.GetService<ILoggerFactory>()?.CreateLogger<DeclarativeToolDocumentLoader>();
                return new DeclarativeToolDocumentLoader(source,
                    logger is null ? null : warning => logger.LogWarning("{Warning}", warning));
            });
            services.AddSingleton<DeclarativeToolDocumentProvider>();
            services.AddSingleton(provider => new DeclarativeToolDocumentValidator(
                provider.GetRequiredService<DeclarativeToolDocumentProvider>(),
                provider.GetRequiredService<BifrostQL.Core.Resolvers.IQueryIntentExecutor>(),
                provider));
            services.AddSingleton<IHostedService>(provider =>
                provider.GetRequiredService<DeclarativeToolDocumentValidator>());
            // A schema reload runs the same check before its swap: a model startup would have
            // refused fails the reload, and the model the tools match stays.
            services.AddSingleton<ISchemaReloadCheck>(provider =>
                provider.GetRequiredService<DeclarativeToolDocumentValidator>());
            return services;
        }
    }
}
