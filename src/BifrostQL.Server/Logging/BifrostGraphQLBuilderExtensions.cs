using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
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
        private readonly LinkReadDeclarations? _linkReads;

        public BifrostErrorLoggingMiddleware(BifrostLoggingModule loggingModule, LinkReadDeclarations? linkReads = null)
        {
            _linkReads = linkReads;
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
                    var withhold = MayHoldLinkValue(options);
                    foreach (var error in result.Errors)
                    {
                        if (withhold)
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

        /// <summary>
        /// Whether this request may hold a link value. A strict link caller's does: the login gate
        /// let it in only as a link read. With auth off every caller is marked, so the mark alone
        /// says nothing, and the request holds one unless the host has no link object at all.
        /// </summary>
        private bool MayHoldLinkValue(ExecutionOptions options)
        {
            var caller = LinkRead.CallerOf(options.UserContext);
            if (caller is null)
                return false;
            if (caller.Strict || _linkReads is null)
                return true;
            var served = options.Extensions is { } extensions && extensions.TryGetValue("model", out var model)
                ? model as IDbModel
                : null;
            return _linkReads.MayHoldLinkObject(served);
        }
    }
}