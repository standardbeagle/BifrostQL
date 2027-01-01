using System.Text.Json;
using System.Xml.Linq;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.OData;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.OData
{
    /// <summary>
    /// Middleware-level behavior: the endpoint owns only HTTP/OData codec — it authenticates via
    /// the injected authenticator, serves the two discovery documents (service document as OData
    /// JSON, <c>$metadata</c> as CSDL XML) filtered to the caller's readable tables, answers any
    /// key predicate with a clean 400, maps every failure to a deterministic OData
    /// JSON error envelope, and never leaks internal or credential detail onto the wire.
    /// </summary>
    public sealed class ODataMiddlewareTests
    {
        private static ODataMiddleware Build(
            IODataBasicCredentialStore? store = null,
            ODataOptions? options = null,
            IQueryIntentExecutor? reads = null)
        {
            var opts = options ?? new ODataOptions();
            var authenticator = new ODataAuthenticator(BifrostAuthContextFactory.Instance, store);
            RequestDelegate next = _ => throw new InvalidOperationException("the OData endpoint terminates the request");
            return new ODataMiddleware(next, opts, authenticator, reads ?? StubReads(), NullLogger<ODataMiddleware>.Instance);
        }

        /// <summary>A reads stub whose model is never reached on the auth-negative paths.</summary>
        private static IQueryIntentExecutor StubReads()
        {
            var reads = Substitute.For<IQueryIntentExecutor>();
            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(Array.Empty<IDbTable>());
            reads.GetModelAsync(Arg.Any<string?>()).Returns(Task.FromResult(model));
            reads.GetModelAsync(Arg.Any<string?>(), Arg.Any<IDictionary<string, object?>?>()).Returns(Task.FromResult(model));
            return reads;
        }

        private static async Task<(int Status, string ContentType, string Body)> Run(
            ODataMiddleware middleware, HttpContext ctx)
        {
            ctx.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(ctx);
            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            return (ctx.Response.StatusCode, ctx.Response.ContentType ?? string.Empty, body);
        }

        private static JsonElement ErrorOf(string body)
            => JsonDocument.Parse(body).RootElement.GetProperty("error");

        // ---- auth-negative contract (data path never reached) ---------------------------------

        [Fact]
        public async Task Anonymous_request_returns_401_with_challenge_and_json_envelope()
        {
            var options = new ODataOptions { Realm = "TestRealm" };
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";

            var (status, contentType, body) = await Run(Build(options: options), ctx);

            status.Should().Be(401);
            ErrorOf(body).GetProperty("code").GetString().Should().Be("Unauthorized");
            contentType.Should().Contain("json");
            ctx.Response.Headers.WWWAuthenticate.ToString().Should().Contain("Basic realm=\"TestRealm\"");
        }

        [Fact]
        public async Task Bad_basic_credentials_return_401_without_leaking_the_secret()
        {
            var store = new FakeODataBasicCredentialStore().Add(
                ODataTestAuth.Username, ODataTestAuth.Password, ODataTestAuth.Principal());
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";
            ODataTestAuth.SetBasicOverHttps(ctx, ODataTestAuth.Username, "wrong-password");

            var (status, _, body) = await Run(Build(store), ctx);

            status.Should().Be(401);
            body.Should().NotContain(ODataTestAuth.Password);
            body.Should().NotContain("wrong-password");
        }

        [Theory]
        [InlineData("POST")]
        [InlineData("PUT")]
        [InlineData("PATCH")]
        [InlineData("DELETE")]
        public async Task Non_read_method_returns_405_without_serving_data(string method)
        {
            // The OData surface is read-only. A write verb must be refused with 405 — never
            // authenticated-and-served read data with its body ignored. The gate runs before auth,
            // so an authenticated principal on the context still gets 405, not a 200 read.
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = method;
            ctx.Request.Path = "/Orders";

            var (status, _, body) = await Run(Build(), ctx);

            status.Should().Be(405);
            ErrorOf(body).GetProperty("code").GetString().Should().Be("MethodNotAllowed");
            ctx.Response.Headers.Allow.ToString().Should().Contain("GET").And.Contain("HEAD");
        }

        [Theory]
        [InlineData("GET")]
        [InlineData("HEAD")]
        public async Task Read_methods_pass_the_method_gate(string method)
        {
            // GET/HEAD are the read verbs the surface supports; the gate must let them through to
            // the normal routing (here a 404 for the unknown set on the stub model), never 405.
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = method;
            ctx.Request.Path = "/Orders";

            var (status, _, _) = await Run(Build(), ctx);

            status.Should().NotBe(405, "GET and HEAD must pass the read-only method gate");
        }

        [Fact]
        public async Task Configured_public_service_root_wins_over_the_client_supplied_host_header()
        {
            // The Host header is client-supplied: reflecting it into @odata.context / nextLink
            // URLs lets a forged Host steer any client that follows the emitted links (host-header
            // injection behind a proxy that forwards Host verbatim). With PublicServiceRoot
            // configured, the emitted URLs must be built from it — the forged host never appears.
            var options = new ODataOptions { PublicServiceRoot = "https://api.example.com/odata/" };
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Scheme = "http";
            ctx.Request.Host = new HostString("evil.attacker.example");
            ctx.Request.Path = "/";

            var (status, _, body) = await Run(Build(options: options), ctx);

            status.Should().Be(200);
            body.Should().Contain("https://api.example.com/odata/$metadata",
                "the configured public root (trailing slash trimmed) builds the context URL");
            body.Should().NotContain("evil.attacker.example",
                "a client-forged Host header must never be reflected into emitted links");
        }

        [Fact]
        public async Task Unknown_entity_set_path_returns_not_found_404()
        {
            // Entity-set reads are implemented (slice 3); a request to a set the model does not expose
            // (the stub model has no tables) is a clean 404 — indistinguishable from an unauthorized
            // set, so the endpoint is never an existence oracle.
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/Orders";

            var (status, _, body) = await Run(Build(), ctx);

            status.Should().Be(404);
            ErrorOf(body).GetProperty("code").GetString().Should().Be("NotFound");
        }

        [Fact]
        public async Task Key_predicate_path_returns_bad_request_400()
        {
            // Single-entity-by-key reads are not supported: the caller addresses one entity with
            // $filter, so a key predicate is the caller's request to change (400), checked before the
            // set is resolved (the stub model has no tables, and the answer is still 400, not 404).
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/Orders(1)";

            var (status, _, body) = await Run(Build(), ctx);

            status.Should().Be(400);
            ErrorOf(body).GetProperty("code").GetString().Should().Be("BadRequest");
        }

        [Fact]
        public async Task Cancelled_request_writes_no_body()
        {
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.RequestAborted = new CancellationToken(canceled: true);
            ctx.Response.Body = new MemoryStream();

            await Build().InvokeAsync(ctx);

            ctx.Response.Body.Length.Should().Be(0, "a client abort short-circuits before any write");
        }

        // ---- discovery documents (real model, identity-filtered) ------------------------------

        [Fact]
        public async Task Service_document_returns_odata_json_listing_readable_entity_sets_only()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("mw-doc", Metadata, Seed);
            var options = new ODataOptions { Endpoint = ODataRealDbHarness.EndpointPath };

            // Authenticated, non-admin caller (no admin role) hitting the endpoint root.
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/";

            var (status, contentType, body) = await Run(Build(options: options, reads: harness.Reads), ctx);

            status.Should().Be(200);
            contentType.Should().Contain("application/json");
            var value = JsonDocument.Parse(body).RootElement.GetProperty("value").EnumerateArray()
                .Select(v => v.GetProperty("name").GetString()).ToList();
            // EntitySet names are the tables' schema-derived GraphQL names (camelCase).
            value.Should().Contain(new[] { "orders", "orderLines", "tags" });
            value.Should().NotContain("customers");  // create-only → not readable by a non-admin
            value.Should().NotContain("auditLog");   // create-only → not readable by a non-admin
        }

        /// <summary>
        /// A read that straddles a schema reload is refused by the intent executor with
        /// <see cref="QueryIntentExecutor.StaleModelCode"/>. It is retryable, so it answers 503
        /// with the retry text, not the generic 500 InternalError that hid it and logged it at
        /// Error. The same message without the code is the control: the mapping keys on the code.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_read_refused_by_a_schema_reload_answers_503_with_the_retry_text(bool tagged)
        {
            var reads = Substitute.For<IQueryIntentExecutor>();
            reads.GetModelAsync(Arg.Any<string?>()).Returns<Task<IDbModel>>(_ => throw BifrostErrorSink.Sanitized(
                QueryIntentExecutor.StaleModelMessage, "test", "test", tagged ? QueryIntentExecutor.StaleModelCode : null));
            reads.GetModelAsync(Arg.Any<string?>(), Arg.Any<IDictionary<string, object?>?>()).Returns<Task<IDbModel>>(_ => throw BifrostErrorSink.Sanitized(
                QueryIntentExecutor.StaleModelMessage, "test", "test", tagged ? QueryIntentExecutor.StaleModelCode : null));
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/orders";

            var (status, _, body) = await Run(Build(reads: reads), ctx);

            if (tagged)
            {
                status.Should().Be(503);
                ErrorOf(body).GetProperty("code").GetString().Should().Be("SchemaReloaded");
                ErrorOf(body).GetProperty("message").GetString().Should().Be(QueryIntentExecutor.StaleModelMessage);
            }
            else
            {
                status.Should().Be(500);
                ErrorOf(body).GetProperty("code").GetString().Should().Be("InternalError");
            }
        }

        [Fact]
        public async Task Metadata_returns_csdl_xml_document()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("mw-meta", Metadata, Seed);
            var options = new ODataOptions { Endpoint = ODataRealDbHarness.EndpointPath };

            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/$metadata";

            var (status, contentType, body) = await Run(Build(options: options, reads: harness.Reads), ctx);

            status.Should().Be(200);
            contentType.Should().Contain("application/xml");
            var root = XDocument.Parse(body).Root!;
            root.Name.LocalName.Should().Be("Edmx");
            ((string?)root.Attribute("Version")).Should().Be("4.0");
        }

        /// <summary>
        /// OData 4.0 Protocol §8.1.5 requires <c>OData-Version</c> on every response, errors included.
        /// </summary>
        [Theory]
        [InlineData("GET", "/", true, 200)]
        [InlineData("GET", "/$metadata", true, 200)]
        [InlineData("GET", "/orders", true, 200)]
        [InlineData("HEAD", "/", true, 200)]
        [InlineData("GET", "/", false, 401)]
        [InlineData("GET", "/orders(1)", true, 400)]
        [InlineData("GET", "/nothing", true, 404)]
        [InlineData("POST", "/orders", true, 405)]
        public async Task Every_response_declares_odata_version_4(string method, string path, bool authenticated, int expected)
        {
            await using var harness = await ODataRealDbHarness.StartAsync("mw-version", Metadata, Seed);
            var options = new ODataOptions { Endpoint = ODataRealDbHarness.EndpointPath };
            var ctx = authenticated ? new DefaultHttpContext { User = ODataTestAuth.Principal() } : new DefaultHttpContext();
            ctx.Request.Method = method;
            ctx.Request.Path = path;

            var (status, _, body) = await Run(Build(options: options, reads: harness.Reads), ctx);

            status.Should().Be(expected, body);
            ctx.Response.Headers["OData-Version"].ToString().Should().Be("4.0");
        }

        [Fact]
        public async Task An_internal_error_declares_odata_version_4()
        {
            var reads = Substitute.For<IQueryIntentExecutor>();
            reads.GetModelAsync(Arg.Any<string?>(), Arg.Any<IDictionary<string, object?>?>())
                .Returns<Task<IDbModel>>(_ => throw new InvalidOperationException("boom"));
            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/orders";

            var (status, _, _) = await Run(Build(reads: reads), ctx);

            status.Should().Be(500);
            ctx.Response.Headers["OData-Version"].ToString().Should().Be("4.0");
        }

        private static readonly string[] Seed =
        {
            "CREATE TABLE Customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL);",
            "CREATE TABLE Orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES Customers(id), total REAL, created_at DATETIME);",
            "CREATE TABLE OrderLines (order_id INTEGER NOT NULL REFERENCES Orders(id), line_no INTEGER NOT NULL, qty INTEGER NOT NULL, PRIMARY KEY (order_id, line_no));",
            "CREATE TABLE Tags (id INTEGER PRIMARY KEY, label TEXT NOT NULL);",
            "CREATE TABLE AuditLog (id INTEGER PRIMARY KEY, message TEXT NOT NULL);",
        };

        private static readonly string[] Metadata =
        {
            "main.Customers { policy-actions: create }",
            "main.Orders { policy-actions: read }",
            "main.AuditLog { policy-actions: create }",
        };
    }
}
