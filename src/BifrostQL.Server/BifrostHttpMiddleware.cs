using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Workflows;
using BifrostQL.Model;
using BifrostQL.Server.Logging;
using GraphQL;
using GraphQL.Transport;
using GraphQL.Types;
using Microsoft.Extensions.Options;

namespace BifrostQL.Server
{
    // ReSharper disable once ClassNeverInstantiated.Global
    public class BifrostHttpMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IGraphQLSerializer _serializer;
        private readonly BifrostDocumentExecutor _executor;
        private readonly ILogger<BifrostHttpMiddleware> _logger;

        public BifrostHttpMiddleware(
            RequestDelegate next,
            IGraphQLSerializer serializer,
            IDocumentExecuter documentExecutor,
            ILogger<BifrostHttpMiddleware> logger)
        {
            _next = next;
            _serializer = serializer;
            _executor = new BifrostDocumentExecutor(documentExecutor);
            _logger = logger;
            // Wire the shared sanitized-error sink once so lookup misses on the
            // GraphQL path (query-model parse, generic/file resolvers) log their
            // raw detail server-side. Core construction paths have no DI, so the
            // seam is static; first host to build wins, later sets are no-ops.
            BifrostErrorSink.Attach(logger);
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (!IsGraphQLRequest(context.Request))
            {
                await _next(context);
                return;
            }

            // One funnel for body parse + identity projection + execution (M13): every
            // condition maps to a GraphQL-shaped error with a status of its own — 400 for a
            // malformed body, 403 for an unprojectable identity — and no exception text ever
            // reaches the wire (.claude/rules/protocol-adapter-security.md invariants 3/10).
            GraphQLRequest? request;
            try
            {
                request = await _serializer.ReadAsync<GraphQLRequest>(context.Request.Body, context.RequestAborted);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                // The server stopped reading at its own body limit; an inline upload is the usual one.
                _logger.LogDebug(ex, "GraphQL request body is over the server's limit.");
                await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, BodyTooLargeMessage);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "GraphQL request body could not be parsed.");
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The request body could not be parsed.");
                return;
            }
            if (request == null)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The request body could not be parsed.");
                return;
            }

            // The shared gate is the ONLY identity projection on this mount. Anonymous stays
            // anonymous here (an empty user context): per-endpoint auth enforcement lives in
            // the branch gate UseBifrostEndpoints installs, not in this middleware. A FAULTED
            // projection (unmapped OIDC issuer, subject-less principal) is refused here and
            // never escapes to the host as an unhandled fault.
            var (outcome, userContext) = await BifrostIdentityGate.ProjectAsync(context);
            if (outcome == BifrostIdentityOutcome.Unavailable)
            {
                // The database under the projection failed: the server's fault, retryable.
                BifrostIdentityGate.WriteUnavailableHeaders(context);
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    BifrostIdentityGate.UnavailableMessage);
                return;
            }
            if (outcome == BifrostIdentityOutcome.Unprojectable)
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden,
                    "The caller identity is not accepted by this deployment.");
                return;
            }

            // A caller with no sign-in is a link caller (BifrostQL.Core.Auth.LinkRead): it may read a
            // link-read object by its exact link value. When the login gate let it through only for
            // that (auth on), it is strict: it reaches link objects and nothing else, and every
            // refusal answers 401. No claim can stamp the marker: it is an object, set only here.
            var strictLink = context.Items.ContainsKey(LinkAdmission.GraphQlItemKey);
            // A principal that authenticated but projects to an empty context is not a link
            // caller: it signed in, so it reads a link object only through policy lines.
            if (outcome == BifrostIdentityOutcome.Anonymous && !(context.User?.Identity?.IsAuthenticated ?? false))
            {
                LinkRead.MarkCaller(userContext, strictLink);
                LinkAdmission.AddResponseHeaders(context);
            }
            else
            {
                userContext.Remove(LinkRead.UserContextKey);
                if (strictLink)
                {
                    await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, LinkRead.RefusedMessage);
                    return;
                }
            }

            // The Idempotency-Key header reaches the resolvers only through this one key, which
            // is overwritten or removed on every request so no identity claim can supply it.
            if (!OperationIdHeader.TryRead(context.Request, out var operationId))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, OperationIdHeader.MultipleValuesMessage);
                return;
            }
            OperationIdConfig.Carry(userContext, operationId);

            var options = new ExecutionOptions
            {
                Query = request.Query,
                Variables = request.Variables,
                OperationName = request.OperationName,
                Extensions = request.Extensions,
                RequestServices = context.RequestServices,
                CancellationToken = context.RequestAborted,
                UserContext = userContext,
            };

            ExecutionResult result;
            try
            {
                result = await _executor.ExecuteAsync(options);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client disconnected mid-execution — routine, not a server fault.
                // One quiet line, no stack trace; the response can't be delivered anyway.
                _logger.LogDebug("GraphQL request canceled: client disconnected.");
                return;
            }
            catch (Exception ex) when (StatementTimeoutOf(ex, context.RequestAborted) is { } timeout)
            {
                if (ThrowsStatementTimeoutToHost(context))
                    throw new BifrostStatementTimeoutException(timeout);
                _logger.LogWarning(ex, "GraphQL request ended at the database's statement time limit.");
                result = new ExecutionResult { Errors = new ExecutionErrors { StatementTimeoutError(timeout) } };
            }
            catch (Exception ex)
            {
                // Log full exception with stack trace server-side; never expose details to clients.
                _logger.LogError(ex, "GraphQL execution failed");

                result = new ExecutionResult
                {
                    Errors = new ExecutionErrors
                    {
                        new ExecutionError("An unexpected server error occurred.")
                    }
                };
            }

            // A statement the database cancelled at its own time limit: its transaction has rolled
            // back. By default it is answered here like every other database condition, a GraphQL
            // error with code STATEMENT_TIMEOUT and a sentence a client can show, whatever raised
            // it (BifrostQL, a transformer or a hook). A host that owns the answer
            // (BifrostHttpOptions.ThrowStatementTimeoutToHost) gets it thrown instead, with nothing
            // written, so its middleware answers it (503, say); that is thrown for any field of the
            // document, so a sibling field's committed write is reported by the host.
            if (result.Errors is { } errors
                && errors.Any(error => StatementTimeoutOf(error, context.RequestAborted) is not null))
            {
                var throwToHost = ThrowsStatementTimeoutToHost(context);
                var answered = new ExecutionErrors();
                foreach (var error in errors)
                {
                    if (StatementTimeoutOf(error, context.RequestAborted) is not { } timeout)
                    {
                        answered.Add(error);
                        continue;
                    }
                    if (throwToHost)
                        throw new BifrostStatementTimeoutException(timeout);
                    answered.Add(AsStatementTimeoutError(error, timeout));
                }
                result.Errors = answered;
            }

            // A link request that was not a link read answers 401 with one constant text, whatever
            // refused it (the document rule, the read funnel, a short value): the reply tells a
            // guesser nothing a plain 401 would not, and never echoes the value it sent.
            if (IsLinkRefusal(result, strictLink, userContext))
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, LinkRead.RefusedMessage);
                return;
            }

            context.Response.ContentType = "application/json";
            context.Response.StatusCode = 200;
            await _serializer.WriteAsync(context.Response.Body, result, context.RequestAborted);
        }

        /// <summary>
        /// Whether <paramref name="result"/> is a link caller's refused request: for a strict link
        /// caller any error at all (it may only make link reads, so an error is never one), for an
        /// auth-off link caller an error a link rule raised.
        /// </summary>
        private static bool IsLinkRefusal(ExecutionResult result, bool strictLink, IDictionary<string, object?> userContext)
        {
            if (result.Errors is not { Count: > 0 } errors || LinkRead.CallerOf(userContext) is null)
                return false;
            if (strictLink)
                return true;
            return errors.Any(error => error.InnerException is LinkReadRefusedException
                || error.Message == LinkRead.RefusedMessage);
        }

        /// <summary>
        /// The exception in <paramref name="ex"/>'s chain that says the database ended a statement
        /// at its time limit (<see cref="BifrostExecutionError.IsStatementTimeout"/>), or null. A
        /// request whose own token is cancelled has none: its <c>57014</c> is the client leaving.
        /// </summary>
        private static Exception? StatementTimeoutOf(Exception ex, CancellationToken requestAborted)
            => !requestAborted.IsCancellationRequested && BifrostExecutionError.IsStatementTimeout(ex) ? ex : null;

        /// <summary>Whether the host asked to answer statement timeouts itself (<see cref="BifrostHttpOptions"/>).</summary>
        private static bool ThrowsStatementTimeoutToHost(HttpContext context)
            => context.RequestServices?.GetService<IOptions<BifrostHttpOptions>>()?.Value.ThrowStatementTimeoutToHost ?? false;

        /// <summary>The one wire shape of a statement timeout on this mount: the fixed sentence and
        /// <c>extensions.code</c> <c>STATEMENT_TIMEOUT</c>; the driver error stays server-side.</summary>
        private static ExecutionError StatementTimeoutError(Exception timeout)
            => new(BifrostExecutionError.StatementTimeoutMessage, timeout) { Code = BifrostExecutionError.StatementTimeoutCode };

        /// <summary><paramref name="error"/> in that one shape, keeping its path and locations.</summary>
        private static ExecutionError AsStatementTimeoutError(ExecutionError error, Exception timeout)
        {
            if (error.Code == BifrostExecutionError.StatementTimeoutCode
                && error.Message == BifrostExecutionError.StatementTimeoutMessage)
                return error;
            var replacement = StatementTimeoutError(timeout);
            replacement.Path = error.Path;
            if (error.Locations is { } locations)
                foreach (var location in locations)
                    replacement.AddLocation(location);
            return replacement;
        }

        /// <summary>What every GraphQL mount answers, with 413, for a body over the server's limit.</summary>
        internal const string BodyTooLargeMessage = "The request body is too large.";

        /// <summary>
        /// The one error writer for this mount's funnel: a GraphQL-shaped
        /// <c>{"errors":[...]}</c> body under a condition-mapped status, carrying only the
        /// generic message — never exception text
        /// (.claude/rules/protocol-adapter-security.md invariant 3).
        /// </summary>
        private async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
        {
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = statusCode;
            var result = new ExecutionResult
            {
                Errors = new ExecutionErrors { new ExecutionError(message) },
            };
            await _serializer.WriteAsync(context.Response.Body, result, context.RequestAborted);
        }

        private static bool IsGraphQLRequest(HttpRequest request)
        {
            return string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
                && request.ContentType != null
                && request.ContentType.Contains("application/json", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Raised when a GraphQL request path matches no registered endpoint in a deployment
    /// that has more than one. Prevents an unrouted path from silently resolving to the
    /// first registered database's schema.
    /// </summary>
    internal sealed class UnknownBifrostEndpointException : Exception
    {
        public UnknownBifrostEndpointException(string? pathBase, string? path, string? hint = null)
            : base($"No BifrostQL endpoint registered for pathBase='{LogText.Escape(pathBase)}' path='{LogText.Escape(path)}'.{hint}")
        {
        }

        public UnknownBifrostEndpointException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Marks a call of the workflow executor, or of what judges for one on a route of the host's
    /// own (<see cref="PolicyGateAccessor"/>). <paramref name="Endpoint"/> is the host's
    /// <c>Workflows:Endpoint</c>, used when no write started the call and no request path names an
    /// endpoint.
    /// </summary>
    internal sealed record WorkflowCall(string? Endpoint)
    {
        /// <summary>The call with the host's configured endpoint.</summary>
        public static WorkflowCall From(IServiceProvider services)
            => new(services.GetService<IConfiguration>()?["Workflows:Endpoint"]);
    }

    public class BifrostDocumentExecutor : IDocumentExecuter
    {
        private readonly IDocumentExecuter _documentExecutor;
        public BifrostDocumentExecutor(IDocumentExecuter documentExecutor)
        {
            _documentExecutor = documentExecutor ?? throw new ArgumentNullException(nameof(documentExecutor));
        }

        /// <summary>Set by the workflow executor; null for a GraphQL request, which only its path can route.</summary>
        internal WorkflowCall? Workflow { get; init; }

        public async Task<ExecutionResult> ExecuteAsync(ExecutionOptions options)
        {
            var services = options.RequestServices!;
            var context = services.GetService<IHttpContextAccessor>()?.HttpContext;
            var extensionsLoader = services.GetRequiredService<PathCache<Inputs>>();
            // app.Map() strips the matched prefix from Path and moves it to PathBase, so the
            // endpoint is looked up by PathBase before Path (ResolveExtensionsAsync).
            var userContext = options.UserContext as IDictionary<string, object?> ?? new Dictionary<string, object?>();
            var (setup, error) = await BifrostExecutionPipeline.PrepareAsync(
                services, context,
                () => ResolveExtensionsAsync(extensionsLoader, context, Workflow),
                userContext,
                context?.TraceIdentifier ?? Guid.NewGuid().ToString("N"));
            if (setup is null)
                return new ExecutionResult { Errors = new ExecutionErrors { new ExecutionError(error!) } };

            options.Schema = setup.Schema;
            options.Extensions = setup.Extensions;
            // A strict link caller (auth on, not signed in) may send only a link read.
            if (LinkRead.CallerOf(userContext) is { Strict: true })
                options.ValidationRules = GraphQL.Validation.DocumentValidator.CoreRules
                    .Append(new LinkReadDocumentRule(setup.Model,
                        services.GetService<BifrostLinkOptions>()?.MaxRootFields ?? new BifrostLinkOptions().MaxRootFields))
                    .ToList();
            return await _documentExecutor.ExecuteAsync(options);
        }

        /// <summary>
        /// The endpoint a document runs on. A workflow call that a write started uses the write's
        /// (<see cref="WriteEndpoint"/>) and nothing else. Any other uses the one the request's path
        /// names. A workflow call with no request, or with one whose path names none, uses <see cref="WorkflowCall.Endpoint"/> when
        /// the host set it. Without either, the only registered one; among several nothing is guessed
        /// (<see cref="UnknownBifrostEndpointException"/>).
        /// </summary>
        internal static async Task<Inputs> ResolveExtensionsAsync(
            PathCache<Inputs> cache, HttpContext? context, WorkflowCall? workflow = null)
        {
            if (workflow is not null && WriteEndpoint.Current is { } write)
                return await ResolveWriteEndpointAsync(cache, write);

            // When using app.Map(), the matched path moves to PathBase and Path becomes the remainder.
            // Try PathBase first (where app.Map puts the endpoint path), then Path.
            // The PathCache is ordinal-keyed while app.Map matches case-insensitively, so a
            // request to /GraphQL/sales arrives with that casing but the loader is registered
            // under the lowercase key. Normalize the lookup key so mixed-case paths resolve.
            var pathBase = NormalizePathKey(context?.Request.PathBase.Value);
            if (!string.IsNullOrEmpty(pathBase) && cache.HasPath(pathBase))
                return await cache.GetValueAsync(pathBase);

            var path = NormalizePathKey(context?.Request.Path.Value);
            if (!string.IsNullOrEmpty(path) && cache.HasPath(path))
                return await cache.GetValueAsync(path);

            // A workflow no write started: a timer, a hosted service or a route of the host's own.
            if (NormalizePathKey(workflow?.Endpoint) is { Length: > 0 } named)
                return cache.HasPath(named)
                    ? await cache.GetValueAsync(named)
                    : throw new UnknownBifrostEndpointException(
                        $"Workflows:Endpoint '{workflow!.Endpoint}' is not a registered GraphQL endpoint.");

            // No endpoint named. Falling back to the first registered endpoint is only
            // safe with a single endpoint (single-DB deployment). With multiple endpoints,
            // serving the first DB's schema for an unmatched path silently answers the query
            // against the wrong database — reject instead so a caller can't cross DB
            // boundaries by hitting an unrouted path.
            if (cache.Count > 1)
                throw context is null
                    ? new UnknownBifrostEndpointException(
                        $"{cache.Count} GraphQL endpoints are registered and no request names one; set Workflows:Endpoint to the one that workflows started without a request use.")
                    : new UnknownBifrostEndpointException(pathBase, path, workflow is null
                        ? null
                        : " A workflow run from a route that names no endpoint needs one: set Workflows:Endpoint.");

            return await FirstEndpointAsync(cache);
        }

        /// <summary>
        /// The endpoint of <paramref name="write"/>. A write whose model names none (a host's own
        /// loader built it) is certain only where one endpoint exists.
        /// </summary>
        private static async Task<Inputs> ResolveWriteEndpointAsync(PathCache<Inputs> cache, WriteEndpoint write)
        {
            if (NormalizePathKey(write.Path) is { Length: > 0 } path && cache.HasPath(path))
                return await cache.GetValueAsync(path);
            if (cache.Count > 1)
                throw new UnknownBifrostEndpointException(
                    $"A workflow run or audit row that a write started could not tell which of the {cache.Count} endpoints the write happened on, so it was refused.");
            return await FirstEndpointAsync(cache);
        }

        private static async Task<Inputs> FirstEndpointAsync(PathCache<Inputs> cache)
            => await cache.GetFirstValueAsync()
                ?? throw new InvalidOperationException("No BifrostQL schemas are configured. Set a connection string first.");

        /// <summary>
        /// Normalizes a request path to the lowercase key form under which endpoint loaders
        /// are registered. app.Map matches case-insensitively but PathCache keys ordinally,
        /// so this bridges the two without editing Core/PathCache.
        /// </summary>
        private static string? NormalizePathKey(string? path)
            => string.IsNullOrEmpty(path) ? path : path.ToLowerInvariant();

        public Inputs Combine(IReadOnlyDictionary<string, object?> input1, IReadOnlyDictionary<string, object?> input2)
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kv in input1)
            {
                dict[kv.Key] = kv.Value;
            }
            // Values from input2 override input1 (e.g. the per-profile "model").
            foreach (var kv in input2)
            {
                dict[kv.Key] = kv.Value;
            }
            return new Inputs(dict);
        }
    }
}
