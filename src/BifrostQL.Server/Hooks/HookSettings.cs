using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Server.Hooks
{
    /// <summary>Who a hook route admits.</summary>
    internal enum HookAuth
    {
        /// <summary>No identity. Rate limited per client IP.</summary>
        Anonymous,

        /// <summary>The signed-in identity (cookie or bearer), else 401.</summary>
        Session,

        /// <summary>HTTP Basic credentials from configuration, compared in constant time.</summary>
        Basic,
    }

    /// <summary>What a hook route does with an admitted call.</summary>
    internal enum HookHandlerKind
    {
        /// <summary>Stores the call in the inbox table and answers 200.</summary>
        Inbox,

        /// <summary>Calls a SQL function and answers with what it returns.</summary>
        Function,
    }

    /// <summary>How a hook route's request signature is checked.</summary>
    internal enum HookSignatureScheme
    {
        /// <summary>HMAC-SHA256 of the raw body, in a header as hex, base64 or <c>sha256=</c>hex.</summary>
        HmacSha256,

        /// <summary>The <c>t=&lt;unix&gt;,v1=&lt;hex&gt;</c> header: HMAC-SHA256 of <c>"&lt;t&gt;.&lt;body&gt;"</c>.</summary>
        TimestampedHmacSha256,

        /// <summary>Slack's <c>v0</c> scheme: HMAC-SHA256 of <c>v0:&lt;timestamp&gt;:&lt;body&gt;</c>.</summary>
        SlackV0,
    }

    /// <summary>A route's signature check, as configured.</summary>
    internal sealed record HookSignatureSettings(
        HookSignatureScheme Scheme,
        string Header,
        IReadOnlyList<string> Secrets,
        int ToleranceSeconds)
    {
        /// <summary>Whether the scheme signs a timestamp, so a stale one is refused.</summary>
        public bool IsTimestamped => Scheme is HookSignatureScheme.TimestampedHmacSha256 or HookSignatureScheme.SlackV0;

        /// <summary>Never prints the secrets.</summary>
        public override string ToString() => $"{Scheme} ({Header}, {Secrets.Count} secret(s))";
    }

    /// <summary>One route of the <c>Hooks:Routes</c> table, validated.</summary>
    internal sealed record HookRoute(
        string Name,
        IReadOnlySet<string> Methods,
        HookAuth Auth,
        string? Username,
        string? Password,
        int RateLimitPerMinute,
        HookSignatureSettings? Signature,
        HookHandlerKind Handler,
        string Source,
        string? DeliveryIdPath,
        string? DeliveryIdHeader,
        string? Function,
        string? ResumeFunction,
        bool ResumeFunctionDeclared,
        int MaxBodyBytes,
        int MaxAwaitSeconds)
    {
        /// <summary>
        /// Whether the caller proves who it is with something it holds (Basic credentials or a
        /// signature). The rate limit then counts only failed proofs, so a provider's own traffic
        /// is never throttled while guessing is.
        /// </summary>
        public bool IsCredentialed => Auth == HookAuth.Basic || Signature is not null;

        /// <summary>Never prints the password or the signing secrets.</summary>
        public override string ToString() => $"hook route '{Name}' ({Auth}, {Handler})";
    }

    /// <summary>
    /// The <c>Hooks</c> configuration section (X-72, inbound hooks), parsed and validated in one
    /// place. <see cref="FromConfiguration"/> is both the parser the endpoint uses and the startup
    /// validator: every problem is collected and thrown together, naming the route and key, never
    /// a secret.
    /// </summary>
    internal sealed class HookSettings
    {
        /// <summary>The configuration section name (root level, beside <c>Cdc</c> and <c>JwtSettings</c>).</summary>
        public const string SectionKey = "Hooks";

        /// <summary>Default mount path.</summary>
        public const string DefaultPath = "/hooks";

        /// <summary>Default channel awaited <c>function</c> calls listen on.</summary>
        public const string DefaultAwaitChannel = "bifrost_await";

        /// <summary>Default rate limit for <c>anonymous</c> and <c>basic</c> routes, per client IP per minute.</summary>
        public const int DefaultRateLimitPerMinute = 60;

        /// <summary>Default body cap of an <c>inbox</c> route.</summary>
        public const int DefaultInboxMaxBodyBytes = 256 * 1024;

        /// <summary>Default body cap of a <c>function</c> route.</summary>
        public const int DefaultFunctionMaxBodyBytes = 1024 * 1024;

        /// <summary>Largest body cap a route may declare.</summary>
        public const int MaxBodyBytesCeiling = 16 * 1024 * 1024;

        /// <summary>Default and default ceiling of an awaited call's wait, in seconds.</summary>
        public const int DefaultMaxAwaitSeconds = 25;

        /// <summary>Largest wait a route may allow.</summary>
        public const int MaxAwaitSecondsCeiling = 120;

        /// <summary>Default signature timestamp tolerance, in seconds.</summary>
        public const int DefaultToleranceSeconds = 300;

        /// <summary>Default cap on calls waiting on a notification at once, process-wide.</summary>
        public const int DefaultMaxWaiters = 500;

        /// <summary>Default cap on calls one caller (a user, or a client address) holds waiting at once.</summary>
        public const int DefaultMaxWaitersPerCaller = 10;

        /// <summary>Longest key (the path segment after the route name) a route accepts.</summary>
        public const int MaxKeyLength = 512;

        private static readonly Regex RouteName = new("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant);
        private static readonly Regex QualifiedName = new(
            "^[A-Za-z_][A-Za-z0-9_$]{0,62}(\\.[A-Za-z_][A-Za-z0-9_$]{0,62})?$", RegexOptions.CultureInvariant);
        private static readonly Regex ChannelName = new("^[a-z_][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
        private static readonly Regex HeaderName = new("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,128}$", RegexOptions.CultureInvariant);
        private static readonly Regex JsonPath = new(
            "^[A-Za-z0-9_$-]{1,128}(\\.[A-Za-z0-9_$-]{1,128}){0,15}$", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> KnownMethods = new(StringComparer.Ordinal)
            { "GET", "POST", "PUT", "PATCH", "DELETE" };

        private HookSettings(
            string path, string? endpoint, string? inboxTable, string awaitChannel, int maxWaiters,
            int maxWaitersPerCaller, IReadOnlyList<HookRoute> routes)
        {
            MaxWaitersPerCaller = maxWaitersPerCaller;
            Path = path;
            Endpoint = endpoint;
            InboxTable = inboxTable;
            AwaitChannel = awaitChannel;
            MaxWaiters = maxWaiters;
            Routes = routes;
            _byName = routes.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        }

        private readonly Dictionary<string, HookRoute> _byName;

        /// <summary>The mount path (<c>Hooks:Path</c>, default <c>/hooks</c>).</summary>
        public string Path { get; }

        /// <summary>The GraphQL endpoint path whose database the hooks use; null means the only one.</summary>
        public string? Endpoint { get; }

        /// <summary>The inbox table (<c>Hooks:Inbox:Table</c>), or null when no route stores calls.</summary>
        public string? InboxTable { get; }

        /// <summary>The channel awaited calls listen on (<c>Hooks:AwaitChannel</c>).</summary>
        public string AwaitChannel { get; }

        /// <summary>Most calls waiting on a notification at once (<c>Hooks:MaxWaiters</c>).</summary>
        public int MaxWaiters { get; }

        /// <summary>Most calls one caller holds waiting at once (<c>Hooks:MaxWaitersPerCaller</c>).</summary>
        public int MaxWaitersPerCaller { get; }

        /// <summary>The routes, in configuration order.</summary>
        public IReadOnlyList<HookRoute> Routes { get; }

        /// <summary>The route named <paramref name="name"/> (case-insensitive), or null.</summary>
        public HookRoute? Find(string name) => _byName.TryGetValue(name, out var route) ? route : null;

        /// <summary>
        /// Reads and validates the root <c>Hooks</c> section. Null when the section is absent or
        /// declares no routes. Throws <see cref="InvalidOperationException"/> listing every problem.
        /// </summary>
        public static HookSettings? FromConfiguration(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            var section = configuration.GetSection(SectionKey);
            if (!section.Exists())
                return null;
            return Parse(section);
        }

        /// <summary>The inbox as a table BifrostQL writes, with the columns <see cref="HookDatabase"/> requires of it.</summary>
        internal static readonly EngineTable Inbox = new(
            "the hook inbox", "the hook routes", ["source", "received_at", "delivery_id", "payload", "processed_at", "error"]);

        /// <summary>
        /// What <c>Hooks:Inbox:Table</c> means to the endpoint <paramref name="endpointPath"/>, or null when it is not
        /// set. It holds without routes too: rows an earlier configuration stored stay closed.
        /// </summary>
        internal static EngineTableReference? InboxReferenceFor(
            string endpointPath, IConfiguration? configuration, int endpointCount)
        {
            var section = configuration?.GetSection(SectionKey);
            if (section?["Inbox:Table"] is not { Length: > 0 } table)
                return null;
            var isOwn = section["Endpoint"] is { Length: > 0 } endpoint
                ? string.Equals(endpoint, endpointPath, StringComparison.OrdinalIgnoreCase)
                : endpointCount == 1;
            return new EngineTableReference(Inbox, table, isOwn);
        }

        /// <summary>Parses a <c>Hooks</c> section; see <see cref="FromConfiguration"/>.</summary>
        internal static HookSettings? Parse(IConfigurationSection section)
        {
            var problems = new List<string>();

            var path = section["Path"] is { Length: > 0 } p ? p.TrimEnd('/') : DefaultPath;
            if (!path.StartsWith('/') || path.Length < 2 || path.Contains("//", StringComparison.Ordinal))
                problems.Add($"Hooks:Path must be an absolute path such as '{DefaultPath}'.");

            var endpoint = section["Endpoint"] is { Length: > 0 } e ? e : null;

            var inboxTable = section["Inbox:Table"] is { Length: > 0 } t ? t : null;
            if (inboxTable is not null && !QualifiedName.IsMatch(inboxTable))
                problems.Add("Hooks:Inbox:Table must be a table name, optionally schema-qualified (schema.table).");

            var awaitChannel = section["AwaitChannel"] is { Length: > 0 } c ? c : DefaultAwaitChannel;
            if (!ChannelName.IsMatch(awaitChannel))
                problems.Add("Hooks:AwaitChannel must be a lowercase identifier (letters, digits, underscore).");

            var maxWaiters = ReadInt(section, "MaxWaiters", DefaultMaxWaiters, 1, 100_000, "Hooks:MaxWaiters", problems);
            var maxPerCaller = ReadInt(section, "MaxWaitersPerCaller", DefaultMaxWaitersPerCaller, 1, 100_000,
                "Hooks:MaxWaitersPerCaller", problems);

            var routes = new List<HookRoute>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var routeSection in section.GetSection("Routes").GetChildren())
            {
                var route = ParseRoute(routeSection, index++, inboxTable, problems);
                if (route is null)
                    continue;
                if (!names.Add(route.Name))
                    problems.Add($"Hooks:Routes: the route name '{route.Name}' is declared twice.");
                routes.Add(route);
            }

            if (problems.Count > 0)
                throw new InvalidOperationException(
                    "The Hooks configuration is invalid:" + Environment.NewLine + "- " +
                    string.Join(Environment.NewLine + "- ", problems));

            if (routes.Count == 0)
                return null;
            return new HookSettings(path, endpoint, inboxTable, awaitChannel, maxWaiters, maxPerCaller, routes);
        }

        private static HookRoute? ParseRoute(
            IConfigurationSection s, int index, string? inboxTable, List<string> problems)
        {
            var name = s["Name"];
            if (string.IsNullOrWhiteSpace(name) || !RouteName.IsMatch(name))
            {
                problems.Add($"Hooks:Routes[{index}]: Name must be 1-64 letters, digits, '-' or '_', starting with a letter or digit.");
                return null;
            }
            var at = $"Hooks route '{name}'";
            var count = problems.Count;

            var methods = ReadList(s, "Methods").Select(m => m.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
            if (methods.Count == 0)
                methods.Add("POST");
            foreach (var m in methods.Where(m => !KnownMethods.Contains(m)))
                problems.Add($"{at}: Methods holds '{m}'; allowed are {string.Join(", ", KnownMethods)}.");

            HookAuth auth = default;
            switch (s["Auth"]?.Trim().ToLowerInvariant())
            {
                case "anonymous": auth = HookAuth.Anonymous; break;
                case "session": auth = HookAuth.Session; break;
                case "basic": auth = HookAuth.Basic; break;
                case null or "":
                    problems.Add($"{at}: Auth is required (anonymous, session or basic)."); break;
                default:
                    problems.Add($"{at}: Auth must be anonymous, session or basic."); break;
            }

            var username = s["Username"];
            var password = s["Password"];
            if (auth == HookAuth.Basic)
            {
                if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
                    problems.Add($"{at}: basic auth needs Username and Password.");
                else if (username.Contains(':', StringComparison.Ordinal))
                    problems.Add($"{at}: a basic Username may not contain ':'.");
            }
            else if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
            {
                problems.Add($"{at}: Username and Password apply only to basic auth.");
            }

            var defaultRate = auth == HookAuth.Session ? 0 : DefaultRateLimitPerMinute;
            var rate = ReadInt(s, "RateLimitPerMinute", defaultRate, 0, 1_000_000, $"{at}: RateLimitPerMinute", problems);

            var signature = ParseSignature(s.GetSection("Signature"), at, problems);

            HookHandlerKind handler = default;
            switch (s["Handler"]?.Trim().ToLowerInvariant())
            {
                case "inbox": handler = HookHandlerKind.Inbox; break;
                case "function": handler = HookHandlerKind.Function; break;
                case null or "":
                    problems.Add($"{at}: Handler is required (inbox or function)."); break;
                default:
                    problems.Add($"{at}: Handler must be inbox or function."); break;
            }

            var source = s["Source"] is { Length: > 0 } src ? src : name;
            var deliveryIdPath = s["DeliveryIdPath"] is { Length: > 0 } dp ? dp : null;
            var deliveryIdHeader = s["DeliveryIdHeader"] is { Length: > 0 } dh ? dh : null;
            var function = s["Function"] is { Length: > 0 } fn ? fn : null;
            var resumeDeclared = s["ResumeFunction"] is { Length: > 0 };
            var resume = resumeDeclared ? s["ResumeFunction"] : function is null ? null : function + "_resume";

            if (handler == HookHandlerKind.Inbox)
            {
                if (inboxTable is null)
                    problems.Add($"{at}: an inbox route needs Hooks:Inbox:Table.");
                if (source.Length > 128)
                    problems.Add($"{at}: Source is longer than 128 characters.");
                if (deliveryIdPath is not null && !JsonPath.IsMatch(deliveryIdPath))
                    problems.Add($"{at}: DeliveryIdPath must be a dotted JSON member path such as 'id' or 'data.object.id'.");
                if (deliveryIdHeader is not null && !HeaderName.IsMatch(deliveryIdHeader))
                    problems.Add($"{at}: DeliveryIdHeader is not a header name.");
                if (deliveryIdPath is not null && deliveryIdHeader is not null)
                    problems.Add($"{at}: declare DeliveryIdPath or DeliveryIdHeader, not both.");
                if (function is not null || resumeDeclared)
                    problems.Add($"{at}: Function and ResumeFunction apply only to function routes.");
            }
            else if (handler == HookHandlerKind.Function)
            {
                if (function is null)
                    problems.Add($"{at}: a function route needs Function.");
                else if (!QualifiedName.IsMatch(function))
                    problems.Add($"{at}: Function must be a function name, optionally schema-qualified (schema.name).");
                if (resume is not null && !QualifiedName.IsMatch(resume))
                    problems.Add($"{at}: ResumeFunction must be a function name, optionally schema-qualified.");
                if (s["Source"] is { Length: > 0 } || deliveryIdPath is not null || deliveryIdHeader is not null)
                    problems.Add($"{at}: Source, DeliveryIdPath and DeliveryIdHeader apply only to inbox routes.");
            }

            var defaultBody = handler == HookHandlerKind.Inbox ? DefaultInboxMaxBodyBytes : DefaultFunctionMaxBodyBytes;
            var maxBody = ReadInt(s, "MaxBodyBytes", defaultBody, 1, MaxBodyBytesCeiling, $"{at}: MaxBodyBytes", problems);
            var maxAwait = ReadInt(s, "MaxAwaitSeconds", DefaultMaxAwaitSeconds, 1, MaxAwaitSecondsCeiling,
                $"{at}: MaxAwaitSeconds", problems);

            if (problems.Count > count)
                return null;
            return new HookRoute(name, methods, auth, username, password, rate, signature, handler, source,
                deliveryIdPath, deliveryIdHeader, function, resume, resumeDeclared, maxBody, maxAwait);
        }

        private static HookSignatureSettings? ParseSignature(IConfigurationSection s, string at, List<string> problems)
        {
            if (!s.Exists())
                return null;
            HookSignatureScheme scheme;
            switch (s["Scheme"]?.Trim().ToLowerInvariant())
            {
                case "hmac-sha256": scheme = HookSignatureScheme.HmacSha256; break;
                case "timestamped-hmac-sha256": scheme = HookSignatureScheme.TimestampedHmacSha256; break;
                case "slack-v0": scheme = HookSignatureScheme.SlackV0; break;
                default:
                    problems.Add($"{at}: Signature:Scheme must be hmac-sha256, timestamped-hmac-sha256 or slack-v0.");
                    return null;
            }

            var header = s["Header"];
            if (scheme == HookSignatureScheme.SlackV0)
            {
                if (!string.IsNullOrEmpty(header))
                    problems.Add($"{at}: slack-v0 reads X-Slack-Signature and X-Slack-Request-Timestamp; it takes no Header.");
                header = HookSignature.SlackSignatureHeader;
            }
            else if (string.IsNullOrEmpty(header) || !HeaderName.IsMatch(header))
            {
                problems.Add($"{at}: Signature:Header must name the header that carries the signature.");
            }

            var secrets = ReadList(s, "Secrets");
            if (secrets.Count == 0)
                problems.Add($"{at}: Signature:Secrets needs at least one secret (comma-separated to rotate).");

            var tolerance = ReadInt(s, "ToleranceSeconds", DefaultToleranceSeconds, 1, 3600,
                $"{at}: Signature:ToleranceSeconds", problems);
            if (scheme == HookSignatureScheme.HmacSha256 && s["ToleranceSeconds"] is not null)
                problems.Add($"{at}: hmac-sha256 signs no timestamp, so ToleranceSeconds does not apply.");

            return new HookSignatureSettings(scheme, header ?? string.Empty, secrets, tolerance);
        }

        // A value given as one comma-separated string or as an array of strings.
        private static List<string> ReadList(IConfigurationSection s, string key)
        {
            var item = s.GetSection(key);
            IEnumerable<string?> raw = item.Value is not null
                ? item.Value.Split(',')
                : item.GetChildren().Select(c => c.Value);
            return raw.Select(v => v?.Trim()).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();
        }

        private static int ReadInt(
            IConfigurationSection s, string key, int fallback, int min, int max, string label, List<string> problems)
        {
            var raw = s[key];
            if (string.IsNullOrWhiteSpace(raw))
                return fallback;
            if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            {
                problems.Add($"{label} must be a whole number from {min} to {max}.");
                return fallback;
            }
            return value;
        }
    }
}
