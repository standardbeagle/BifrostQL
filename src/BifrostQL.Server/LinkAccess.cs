using System.Globalization;
using System.Threading.RateLimiting;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using GraphQL;
using GraphQL.Types;
using GraphQL.Validation;
using GraphQLParser.AST;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// Limits on link requests: GraphQL requests the login gate lets through without sign-in
    /// because they may be link reads (<c>link-read</c>). Register your own instance before
    /// <c>AddBifrostQL</c> to tune it. Each client address gets <see cref="PermitLimit"/>
    /// requests per <see cref="Window"/>; the next answers 429 with <c>Retry-After</c>.
    /// <para>
    /// The address is <c>HttpContext.Connection.RemoteIpAddress</c>. Behind a reverse proxy that
    /// is the proxy unless the host runs <c>UseForwardedHeaders</c> first; without it every client
    /// shares one budget. With auth off there is no login gate, so this limit does not run: rely
    /// on the host's rate limiting there.
    /// </para>
    /// </summary>
    public sealed class BifrostLinkOptions
    {
        /// <summary>Link requests one client address may make per <see cref="Window"/> (default 60). Zero or less turns the limit off, leaving it to the host.</summary>
        public int PermitLimit { get; set; } = 60;

        /// <summary>The window the limit counts over (default one minute).</summary>
        public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
    }

    /// <summary>
    /// The per-address limiter behind <see cref="BifrostLinkOptions"/>. One per host; idle
    /// partitions are dropped by the limiter itself, so the set of addresses stays bounded by
    /// recent traffic.
    /// </summary>
    internal sealed class LinkRateLimiter : IDisposable
    {
        private readonly PartitionedRateLimiter<string>? _limiter;
        private readonly TimeSpan _window;

        public LinkRateLimiter(BifrostLinkOptions options)
        {
            _window = options.Window;
            if (options.PermitLimit <= 0)
                return;
            _limiter = PartitionedRateLimiter.Create<string, string>(address =>
                RateLimitPartition.GetFixedWindowLimiter(address, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = options.PermitLimit,
                    Window = options.Window,
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }));
        }

        /// <summary>Takes one permit for <paramref name="context"/>'s address; false when none is left.</summary>
        public bool TryAcquire(HttpContext context, out TimeSpan retryAfter)
        {
            retryAfter = _window;
            if (_limiter is null)
                return true;
            var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            using var lease = _limiter.AttemptAcquire(address);
            if (lease.IsAcquired)
                return true;
            if (lease.TryGetMetadata(MetadataName.RetryAfter, out var after))
                retryAfter = after;
            return false;
        }

        public void Dispose() => _limiter?.Dispose();
    }

    /// <summary>
    /// The server half of a link read (<see cref="LinkRead"/>): which requests the login gate lets
    /// through without sign-in, the headers a link response carries, and the document rule a
    /// strict link caller's GraphQL request must pass.
    /// </summary>
    internal static class LinkAdmission
    {
        /// <summary>Set on a GraphQL request the login gate admitted as a possible link read.</summary>
        internal const string GraphQlItemKey = "bifrost.link-graphql";

        /// <summary>
        /// Whether the endpoint's model allows link reads and <paramref name="context"/> is a
        /// GraphQL <c>POST</c>. Fails closed: a model that cannot be loaded admits nothing.
        /// </summary>
        public static async Task<bool> IsLinkGraphQlRequestAsync(HttpContext context, string endpointPath)
        {
            if (!HttpMethods.IsPost(context.Request.Method)
                || context.Request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) != true)
                return false;
            var model = await LoadModelAsync(context, endpointPath);
            return model is not null && LinkRead.HasLinkObjects(model);
        }

        /// <summary>
        /// Whether <paramref name="context"/> is a <c>GET</c> or <c>HEAD</c> under one of the model's
        /// <c>link-paths</c>, and not the GraphQL endpoint or the playground. Fails closed.
        /// </summary>
        public static async Task<bool> IsLinkPageAsync(HttpContext context, string endpointPath, string playgroundPath)
        {
            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
                return false;
            var path = (request.PathBase + request.Path).Value;
            if (string.IsNullOrEmpty(path) || IsUnder(path, endpointPath)
                || string.Equals(path.TrimEnd('/'), playgroundPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return false;
            var model = await LoadModelAsync(context, endpointPath);
            if (model is null)
                return false;
            IReadOnlyList<string> prefixes;
            try
            {
                prefixes = LinkRead.ParsePaths(model);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            return LinkRead.IsUnderPrefix(path, prefixes);
        }

        /// <summary>The headers every link response carries: never cached, never sent on as a referrer.</summary>
        public static void AddResponseHeaders(HttpContext context)
        {
            context.Response.OnStarting(static state =>
            {
                var headers = ((HttpContext)state).Response.Headers;
                headers.CacheControl = "no-store";
                headers["Referrer-Policy"] = "no-referrer";
                return Task.CompletedTask;
            }, context);
        }

        /// <summary>Answers 429 when <paramref name="context"/>'s address has used its link permits.</summary>
        public static bool TryAdmitRate(HttpContext context)
        {
            var limiter = context.RequestServices.GetService<LinkRateLimiter>();
            if (limiter is null || limiter.TryAcquire(context, out var retryAfter))
                return true;
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return false;
        }

        private static bool IsUnder(string path, string root)
        {
            var trimmed = root.TrimEnd('/');
            if (trimmed.Length == 0)
                return true;
            return path.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
                && (path.Length == trimmed.Length || path[trimmed.Length] == '/');
        }

        private static async Task<IDbModel?> LoadModelAsync(HttpContext context, string endpointPath)
        {
            var cache = context.RequestServices.GetService<PathCache<Inputs>>();
            if (cache is null)
                return null;
            try
            {
                var key = endpointPath.ToLowerInvariant();
                var inputs = cache.HasPath(key) ? await cache.GetValueAsync(key)
                    : cache.Count == 1 ? await cache.GetFirstValueAsync()
                    : null;
                return inputs is not null && inputs.TryGetValue("model", out var model) ? model as IDbModel : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The endpoint could not load (no connection, a refused model): nothing is admitted.
                // The request goes on to the login gate, and the GraphQL path logs the cause.
                context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(LinkAdmission))
                    .LogDebug("Link admission could not load the endpoint model; admitting nothing.");
                return null;
            }
        }
    }

    /// <summary>
    /// The document rule for a strict link caller (auth on, not signed in): one query whose root
    /// fields are link objects' list fields (or <c>_fileDownload</c>), taking only <c>filter</c>,
    /// <c>limit</c>, <c>offset</c> and <c>sort</c>, and selecting only the objects' own columns.
    /// No mutation or subscription, no introspection, no aggregate, history or other root field,
    /// no join, <c>_agg</c> or computed field. The filter's own shape and value are checked when it
    /// runs (<see cref="LinkRead.TryScope"/>), after variables are bound.
    /// </summary>
    internal sealed class LinkReadDocumentRule : ValidationRuleBase
    {
        private static readonly HashSet<string> RootArguments = new(StringComparer.Ordinal) { "filter", "limit", "offset", "sort" };
        private static readonly HashSet<string> PagedFields = new(StringComparer.Ordinal) { "data", "total", "offset", "limit" };
        private const string FileDownloadField = "_fileDownload";
        private const string FileDownloadResultType = "FileDownloadResult";

        private readonly Dictionary<string, IDbTable> _roots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IDbTable> _rowTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pagedTypes = new(StringComparer.Ordinal);
        private readonly INodeVisitor _visitor;

        public LinkReadDocumentRule(IDbModel model)
        {
            foreach (var table in model.Tables)
            {
                if (LinkRead.ColumnFor(table) is null)
                    continue;
                _roots[table.GraphQlName] = table;
                _rowTypes[table.GraphQlName] = table;
                _pagedTypes.Add(table.GraphQlName + "_paged");
            }
            _visitor = new NodeVisitors(
                new MatchingNodeVisitor<GraphQLOperationDefinition>((operation, context) =>
                {
                    if (operation.Operation != OperationType.Query)
                        Refuse(context, operation);
                }),
                new MatchingNodeVisitor<GraphQLField>(CheckField));
        }

        public override ValueTask<INodeVisitor?> GetPreNodeVisitorAsync(ValidationContext context) => new(_visitor);

        private void CheckField(GraphQLField field, ValidationContext context)
        {
            var name = field.Name.StringValue;
            if (name == "__typename")
                return;
            var parent = context.TypeInfo.GetParentType()?.GetNamedType();
            if (parent is null)
            {
                Refuse(context, field);
                return;
            }
            if (ReferenceEquals(parent, context.Schema.Query))
            {
                if (_roots.ContainsKey(name))
                {
                    foreach (var argument in field.Arguments ?? Enumerable.Empty<GraphQLArgument>())
                    {
                        if (!RootArguments.Contains(argument.Name.StringValue))
                            Refuse(context, field);
                    }
                    return;
                }
                if (name == FileDownloadField)
                    return;
                Refuse(context, field);
                return;
            }
            if (_pagedTypes.Contains(parent.Name))
            {
                if (!PagedFields.Contains(name))
                    Refuse(context, field);
                return;
            }
            if (_rowTypes.TryGetValue(parent.Name, out var table))
            {
                if (!table.GraphQlLookup.ContainsKey(name) || field.Arguments is { Count: > 0 })
                    Refuse(context, field);
                return;
            }
            if (parent.Name == FileDownloadResultType)
                return;
            Refuse(context, field);
        }

        private static void Refuse(ValidationContext context, ASTNode node)
            => context.ReportError(new LinkReadDocumentError(context, node));
    }

    /// <summary>A strict link caller's document asked for something a link may not read.</summary>
    internal sealed class LinkReadDocumentError : ValidationError
    {
        public LinkReadDocumentError(ValidationContext context, ASTNode node)
            : base(context.Document.Source, "link-read", LinkRead.RefusedMessage, node)
        {
        }
    }
}
