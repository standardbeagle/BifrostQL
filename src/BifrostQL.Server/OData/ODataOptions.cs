namespace BifrostQL.Server.OData
{
    /// <summary>
    /// Configuration for the opt-in OData v4 HTTP endpoint. Disabled by default; a host enables
    /// it explicitly via <see cref="BifrostSetupOptions.AddODataEndpoint"/> or
    /// <see cref="BifrostMultiDbOptions.AddODataEndpoint"/>, mirroring the opt-in posture of the
    /// other protocol adapters (S3, pgwire, RESP). Enabling it does not alter the existing
    /// GraphQL/binary routes — the adapter is mounted on its own branch at <see cref="RoutePrefix"/>.
    /// </summary>
    public sealed class ODataOptions
    {
        /// <summary>Whether the OData endpoint is enabled. Default: false (opt-in).</summary>
        public bool Enabled { get; set; }

        /// <summary>Path prefix the endpoint listens under. Default: "/odata".</summary>
        public string RoutePrefix { get; set; } = "/odata";

        /// <summary>
        /// The realm advertised in the <c>WWW-Authenticate</c> challenge emitted on a 401. Only
        /// a label for interactive Basic clients; carries no security weight.
        /// </summary>
        public string Realm { get; set; } = "BifrostQL";

        /// <summary>
        /// The registered GraphQL endpoint path (e.g. <c>/graphql</c>) whose cached model and
        /// connection every OData request runs against: the service and <c>$metadata</c> documents
        /// and every entity-set and <c>$expand</c> read. Null selects the single registered
        /// endpoint. Checked when the endpoint is mounted: null on a multi-endpoint host, or a path
        /// no endpoint is registered under, refuses to start.
        /// </summary>
        public string? Endpoint { get; set; }

        /// <summary>
        /// The page size applied to an entity-set read when the request supplies no <c>$top</c>.
        /// Every collection response is bounded so a caller can never pull an unbounded result set
        /// with a single request. Default: 100.
        /// </summary>
        public int DefaultPageSize { get; set; } = 100;

        /// <summary>
        /// The upper bound a requested <c>$top</c> is clamped to. A caller asking for more rows than
        /// this receives at most this many — the server-side ceiling on a single read. Default: 1000.
        /// </summary>
        public int MaxPageSize { get; set; } = 1000;

        /// <summary>
        /// The HMAC key the opaque server-driven-paging continuation token (<c>$skiptoken</c>) is
        /// signed with. A configured secret keeps continuation tokens valid across restarts and
        /// across a horizontally-scaled fleet; without one a per-instance random key is generated
        /// (a startup warning is logged) — tokens then resolve only within this process's lifetime.
        /// The token carries position only; the key is the tamper/replay guard, never the
        /// authorization boundary (tenant/policy scope is re-applied per request by the pipeline).
        /// </summary>
        public string? ContinuationTokenSecret { get; set; }

        /// <summary>
        /// How long a continuation token stays valid after it is minted. An expired token fails
        /// closed as a clean OData 400, exactly like a tampered one, so a stale nextLink can never
        /// silently serve a wrong page. Default: 15 minutes.
        /// </summary>
        public TimeSpan ContinuationTokenTtl { get; set; } = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The absolute service root advertised in <c>@odata.context</c> pointers and paging
        /// nextLinks (e.g. <c>https://api.example.com/odata</c>). When null (default) the root is
        /// derived from the request's own Scheme/Host/PathBase — which reflects the CLIENT-supplied
        /// Host header into every emitted URL. Behind a reverse proxy, or on any deployment that
        /// does not enforce host filtering, set this explicitly so a forged Host header cannot
        /// steer OData clients that follow the emitted links (host-header injection / link
        /// poisoning). Trailing slash is ignored.
        /// </summary>
        public string? PublicServiceRoot { get; set; }

        /// <summary>
        /// The upper bound on the number of related rows a single <c>$expand</c> navigation may
        /// return across the whole page. A request whose expansion would exceed this fails closed as
        /// a clean OData 400 rather than materializing an unbounded fan-out — the row-count ceiling
        /// on one level of expansion (.claude/rules/protocol-adapter-security.md invariant 6).
        /// Default: 1000.
        /// </summary>
        public int MaxExpandFanout { get; set; } = 1000;

        /// <summary>
        /// Basic credential attempts one client IP may make per <see cref="BasicAuthAttemptWindow"/>,
        /// across all usernames. An attempt over the cap is refused with 429 before the credential
        /// store is asked or any password hashing runs. Default: 100.
        /// </summary>
        public int MaxBasicAuthAttemptsPerSource { get; set; } = 100;

        /// <summary>
        /// Basic credential attempts one username may receive per <see cref="BasicAuthAttemptWindow"/>,
        /// across all clients, bounding a distributed guess at one login. Default: 100.
        /// </summary>
        public int MaxBasicAuthAttemptsPerAccount { get; set; } = 100;

        /// <summary>The window both Basic attempt caps count over. Default: 1 minute.</summary>
        public TimeSpan BasicAuthAttemptWindow { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Development-only override: accept <c>Basic</c> credentials on a cleartext (non-HTTPS)
        /// request. <b>Off by default.</b> While off, a Basic request whose
        /// <c>HttpRequest.IsHttps</c> is false is refused with 403 <c>HttpsRequired</c> before the
        /// header is decoded, the attempt limiter is charged or the credential store is asked, so
        /// the refusal never varies by account. Turning it on logs a startup warning. Bearer
        /// requests are unaffected.
        ///
        /// <para>Behind a TLS-terminating reverse proxy, <c>IsHttps</c> describes the proxy-to-app
        /// hop unless the host runs <c>UseForwardedHeaders</c> (with <c>XForwardedProto</c> and the
        /// proxy in <c>KnownProxies</c>/<c>KnownNetworks</c>) before <c>UseBifrostOData</c>.
        /// Configure that instead of this override. A raw <c>X-Forwarded-Proto</c> header is
        /// client-forgeable and is never read here.</para>
        /// </summary>
        public bool AllowCleartextBasicAuth { get; set; }

        /// <summary>
        /// Accept Basic credentials <c>&lt;email&gt;:&lt;API token&gt;</c>, checked against the
        /// <c>ApiTokens</c> table, so a client that only speaks Basic (Excel, Power BI) connects with a
        /// personal token. The username must be the token's person's email. Needs an <c>ApiTokens</c>
        /// section; the attempt caps and the HTTPS rule apply as to any Basic credential. Default: false.
        /// </summary>
        public bool BasicFromApiTokens { get; set; }

        /// <summary>The root configuration section that enables the endpoint without code (<c>OData</c>).</summary>
        public const string SectionName = "OData";

        /// <summary>
        /// The endpoint the <c>OData</c> configuration section enables, or null when the section is
        /// absent or <c>Enabled</c> is not true. Every key binds to the property of the same name.
        /// </summary>
        public static ODataOptions? FromConfiguration(Microsoft.Extensions.Configuration.IConfiguration? configuration)
        {
            var section = configuration?.GetSection(SectionName);
            if (section is null || !section.Exists())
                return null;
            var options = new ODataOptions();
            Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(section, options, o => o.ErrorOnUnknownConfiguration = true);
            if (!options.Enabled)
                return null;
            if (!options.RoutePrefix.StartsWith('/'))
                throw new InvalidOperationException($"OData:RoutePrefix must start with '/', not '{options.RoutePrefix}'.");
            options.FromConfigurationSection = true;
            return options;
        }

        /// <summary>True when the options came from the <c>OData</c> section, so <c>UseBifrostQL</c> mounts the endpoint itself.</summary>
        internal bool FromConfigurationSection { get; private set; }

        /// <summary>Set once the endpoint is mounted, so a second <c>UseBifrostOData</c> call is a no-op.</summary>
        internal bool Mounted { get; set; }
    }
}
