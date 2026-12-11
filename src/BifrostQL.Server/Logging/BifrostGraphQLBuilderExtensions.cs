using GraphQL;
using GraphQL.DI;
using GraphQL.Execution;
using GraphQL.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System;
using System.Threading.Tasks;

namespace BifrostQL.Server.Logging
{
    public static class BifrostGraphQLBuilderExtensions
    {
        /// <summary>
        /// Logs GraphQL execution errors through Bifrost's logging module on a GraphQL.NET builder.
        /// Calls <see cref="BifrostLoggingExtensions.AddBifrostLogging"/>.
        /// </summary>
        public static IGraphQLBuilder AddBifrostErrorLogging(
            this IGraphQLBuilder builder,
            Action<BifrostLoggingConfiguration>? configureOptions = null)
        {
            if (builder == null)
                throw new ArgumentNullException(nameof(builder));

            // Add logging services
            var services = builder.Services as IServiceCollection
                ?? throw new InvalidOperationException("GraphQLBuilder.Services must be of type IServiceCollection");

            services.AddBifrostLogging(configureOptions);

            // Add middleware for error handling
            services.AddSingleton<IConfigureExecution, BifrostErrorLoggingMiddleware>();

            return builder;
        }
    }

    internal class BifrostErrorLoggingMiddleware : IConfigureExecution
    {
        private readonly BifrostLoggingModule _loggingModule;

        public BifrostErrorLoggingMiddleware(BifrostLoggingModule loggingModule)
        {
            _loggingModule = loggingModule ?? throw new ArgumentNullException(nameof(loggingModule));
        }

        // IConfigureExecution interface implementation
        public float SortOrder => 1000.0f; // Run after most other middleware

        public async Task<ExecutionResult> ExecuteAsync(ExecutionOptions options, ExecutionDelegate next)
        {
            try
            {
                var result = await next(options);

                if (result.Errors?.Count > 0)
                {
                    // A link caller's error text may quote its link value (a validation error
                    // echoes the literal it rejected), and the value is a bearer secret: log the
                    // code and path only.
                    var linkCaller = options.UserContext is IDictionary<string, object?> userContext
                        && BifrostQL.Core.Auth.LinkRead.CallerOf(userContext) is not null;
                    foreach (var error in result.Errors)
                    {
                        if (linkCaller)
                            _loggingModule.HandleLinkRequestError(error);
                        else
                            _loggingModule.HandleGraphQLError(error);
                    }
                }

                return result;
            }
            catch (OperationCanceledException) when (options.CancellationToken.IsCancellationRequested)
            {
                // Client-abort cancellation (the request's own token fired) — not a server
                // fault. Rethrow without wrapping it into an error-level log entry; the
                // HTTP middleware logs the disconnect at Debug. A cancellation thrown
                // while the token is NOT canceled is a real fault and falls through below.
                throw;
            }
            catch (Exception ex)
            {
                var error = new ExecutionError("An unhandled error has occurred.", ex);
                _loggingModule.HandleGraphQLError(error);
                throw;
            }
        }
    }
}