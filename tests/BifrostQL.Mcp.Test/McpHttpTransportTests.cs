using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// The MCP auth matrix across BOTH transports — Streamable HTTP (this slice's new
    /// front door) and stdio (the per-call provider seam) — proving the same three
    /// outcomes on each: a valid bearer scopes reads to the caller's tenant, a missing
    /// bearer fails closed, and a token from an unmapped OIDC issuer fails closed as a
    /// sanitized MCP error (never an empty/anonymous context, never cross-tenant rows).
    ///
    /// <para>The HTTP transport is exercised end to end: a real <see cref="McpClient"/>
    /// over the TestServer's HttpClient, JSON-RPC over the wire, with the bearer carried
    /// in the <c>Authorization</c> header of every request. Identity is
    /// derived only through slice C's credential seam + the shared auth factory — this
    /// project contains no bespoke claim mapping.</para>
    /// </summary>
    public sealed class McpHttpTransportTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";
        private const string ValidToken = "tenant-a-token";
        private const string OtherTenantToken = "tenant-b-token";
        private const string UnmappedIssuerToken = "unmapped-issuer-token";

        private readonly string _connString =
            $"Data Source=mcphttp_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;

        // Bearer validation is the host's job (slice C). The adapter reads no claims; it
        // hands the whole principal to the factory. A valid token → tenant-A principal;
        // the unmapped-issuer token → a principal carrying an iss no mapper covers.
        // Revocation is modelled the way a real host models it: the validator stops
        // resolving the token.
        private static readonly HashSet<string> RevokedTokens = new(StringComparer.Ordinal);

        private static readonly McpAuthOptions Auth = new()
        {
            Mode = McpAuthMode.Bearer,
            EnableWrites = false,
            ValidateBearerToken = token => RevokedTokens.Contains(token) ? null : token switch
            {
                ValidToken => TenantPrincipal("user-a", "tenant-a"),
                OtherTenantToken => TenantPrincipal("user-b", "tenant-b"),
                UnmappedIssuerToken => UnmappedIssuerPrincipal(),
                _ => null,
            },
        };

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            foreach (var sql in new[]
            {
                """
                CREATE TABLE orders (
                    id INTEGER PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    name TEXT NOT NULL
                )
                """,
                "INSERT INTO orders(id, tenant_id, name) VALUES (1,'tenant-a','a-first'),(2,'tenant-a','a-second'),(3,'tenant-b','b-only')",
            })
            {
                await using var cmd = new SqliteCommand(sql, _keepAlive);
                await cmd.ExecuteNonQueryAsync();
            }

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            _host = await StartHostAsync();
        }

        private async Task<IHost> StartHostAsync(
            Action<IServiceCollection>? beforeMcp = null, Action<IServiceCollection>? afterMcp = null)
        {
            var builder = new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddBifrostEndpoints(o =>
                    {
                        o.AddEndpoint(e =>
                        {
                            e.ConnectionString = _connString;
                            e.Provider = "sqlite";
                            e.Path = EndpointPath;
                            e.Metadata = new[] { "*.orders { tenant-filter: tenant_id }" };
                            e.DisableAuth = true;
                        });
                    });
                    // An OIDC mapper registry (empty) makes the unmapped-issuer path
                    // reachable: with a registry present but no mapper for the token's
                    // issuer, the shared factory fails closed instead of degrading to
                    // the local claim path.
                    services.AddSingleton(new OidcClaimMapperRegistry(
                        Enumerable.Empty<KeyValuePair<string, IOidcClaimMapper>>()));
                    services.AddRouting();
                    beforeMcp?.Invoke(services);
                    services.AddBifrostMcpHttp(Auth, EndpointPath);
                    afterMcp?.Invoke(services);
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapBifrostMcp("/mcp"));
                });
            });
            return await builder.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
        }

        // ---- HTTP transport --------------------------------------------------

        [Fact]
        public async Task Http_ValidBearer_ScopesReadToTheCallersTenant()
        {
            var rows = await HttpQueryOrdersAsync($"Bearer {ValidToken}");
            rows.GetProperty("totalCount").GetInt32().Should().Be(2);
            rows.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("name").GetString())
                .Should().BeEquivalentTo("a-first", "a-second");
        }

        [Fact]
        public async Task Http_MissingBearer_RefusesRequest()
        {
            var error = await HttpQueryOrdersErrorAsync(authorization: null);
            // H9: no identity is a REFUSAL, not a read that happens to hit a tenant-filtered
            // table. The message is the adapter's constant (invariant 3): no key, no table.
            error.Should().Contain("Authentication failed");
            error.Should().NotContain("tenant_id").And.NotContain("main.orders");
        }

        /// <summary>
        /// H9: the HTTP front door under the DEFAULT (FailClosed) posture. It used to project an
        /// empty user context for every caller, so any table without tenant metadata was readable
        /// by anyone who could reach the port.
        /// </summary>
        [Fact]
        public async Task Http_FailClosedMode_NoCredential_Refuses_NeverEmptyContext()
        {
            var httpContext = new DefaultHttpContext { RequestServices = _host.Services };
            var accessor = new HttpContextAccessor { HttpContext = httpContext };
            var identity = new BifrostMcpHttpExtensions.McpHttpSessionIdentity(
                new McpAuthOptions(), accessor, sessionCredential: null);

            var act = () => identity.RevalidateAsync(CancellationToken.None).AsTask();

            await act.Should().ThrowAsync<McpIdentityException>();
        }

        [Fact]
        public async Task Http_UnmappedIssuer_FailsClosedAsSanitizedError_NeverAnonymous()
        {
            var error = await HttpQueryOrdersErrorAsync($"Bearer {UnmappedIssuerToken}");
            // Sanitized (invariant 3): the wire never names the issuer, and the read is
            // rejected — not degraded to an empty/anonymous success.
            error.Should().Contain("Authentication failed");
            error.Should().NotContain("unmapped.example");
        }

        // ---- no session: each request is served as the token it carries ----

        [Fact]
        public async Task Http_IsStateless_WhateverTheSdkDefaultIs()
        {
            // The host's own earlier choice stands in for an SDK whose default is stateful.
            using var host = await StartHostAsync(
                beforeMcp: services => services.Configure<HttpServerTransportOptions>(o => o.Stateless = false));

            using var response = await PostAsync(host, InitializeRequest, ValidToken);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.Contains(SessionIdHeader).Should().BeFalse("the transport keeps no session");
            await host.StopAsync();
        }

        /// <summary>
        /// One client, two tokens: each request gets the rows of the token it carries, and a request
        /// without one is refused, whatever the requests before it presented. A host that chooses
        /// sessions after <c>AddBifrostMcpHttp</c> gets the same: a session id carries no identity.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Http_EachRequestIsServedAsItsOwnToken_NeverAsAnEarlierOne(bool hostChoosesSessions)
        {
            using var host = await StartHostAsync(afterMcp: services =>
            {
                if (hostChoosesSessions)
                    services.Configure<HttpServerTransportOptions>(o => o.Stateless = false);
            });
            using var initialize = await PostAsync(host, InitializeRequest, ValidToken);
            var session = initialize.Headers.TryGetValues(SessionIdHeader, out var ids) ? ids.Single() : null;
            (session is not null).Should().Be(hostChoosesSessions);

            async Task<string> QueryAs(string? token)
            {
                using var response = await PostAsync(host, QueryOrdersRequest, token, session);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                return await response.Content.ReadAsStringAsync();
            }

            (await QueryAs(ValidToken)).Should().Contain("a-first").And.NotContain("b-only");
            (await QueryAs(OtherTenantToken)).Should().Contain("b-only").And.NotContain("a-first");
            (await QueryAs(null)).Should().Contain("Authentication failed").And.NotContain("a-first").And.NotContain("b-only");
            (await QueryAs(ValidToken)).Should().Contain("a-first").And.NotContain("b-only");
            await host.StopAsync();
        }

        [Fact]
        public async Task Http_CursorFromOneRequest_ContinuesInTheNext_ForTheSameCallerOnly()
        {
            await using var owner = await ConnectHttpAsync($"Bearer {ValidToken}");
            await using var other = await ConnectHttpAsync($"Bearer {OtherTenantToken}");
            var first = await owner.CallToolAsync("bifrost_query", new Dictionary<string, object?>
            {
                ["table"] = "orders", ["page"] = new Dictionary<string, object?> { ["limit"] = 1 },
            });
            var next = new Dictionary<string, object?>
            {
                ["page"] = new Dictionary<string, object?>
                {
                    ["cursor"] = first.StructuredContent!.Value.GetProperty("nextCursor").GetString(),
                },
            };

            var continued = await owner.CallToolAsync("bifrost_query", next);
            var stolen = await other.CallToolAsync("bifrost_query", next);

            continued.IsError.Should().NotBeTrue();
            continued.StructuredContent!.Value.GetProperty("rows").GetArrayLength().Should().Be(1);
            stolen.IsError.Should().BeTrue();
            stolen.Content.OfType<TextContentBlock>().Single().Text.Should().StartWith("Invalid cursor.");
        }

        /// <summary>A token that expired or was revoked loses access at the client's next request.</summary>
        [Fact]
        public async Task Http_TokenRevokedBetweenTwoRequests_TheNextOneFailsClosed()
        {
            var client = await ConnectHttpAsync($"Bearer {ValidToken}");
            try
            {
                var before = await client.CallToolAsync("bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "orders", ["detail"] = "full" });
                before.IsError.Should().NotBeTrue(
                    before.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);

                RevokedTokens.Add(ValidToken);

                var after = await client.CallToolAsync("bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "orders", ["detail"] = "full" });
                after.IsError.Should().BeTrue(
                    "a revoked credential must lose access at the next request, not at disconnect");
                after.Content.OfType<TextContentBlock>().Single().Text
                    .Should().Contain("Authentication failed");
            }
            finally
            {
                RevokedTokens.Remove(ValidToken);
                await client.DisposeAsync();
            }
        }

        // ---- stdio transport (same matrix through the per-call provider) ------

        [Fact]
        public async Task Stdio_ValidBearer_ScopesReadToTheCallersTenant()
        {
            var factory = _host.Services.GetRequiredService<IBifrostAuthContextFactory>();
            var provider = BifrostMcpAdapter.CreateUserContextProvider(factory, _host.Services, StdioBearer(ValidToken));

            var result = await StdioQueryOrdersAsync(provider);
            result.IsError.Should().NotBeTrue();
            result.StructuredContent!.Value.GetProperty("totalCount").GetInt32().Should().Be(2);
        }

        [Fact]
        public async Task Stdio_MissingBearer_Refuses()
        {
            var factory = _host.Services.GetRequiredService<IBifrostAuthContextFactory>();
            var provider = BifrostMcpAdapter.CreateUserContextProvider(factory, _host.Services, StdioBearer("no-such-token"));

            var result = await StdioQueryOrdersAsync(provider);
            result.IsError.Should().BeTrue();
            // Same contract as the HTTP transport: refuse, sanitized message, no identifiers.
            var text = result.Content.OfType<TextContentBlock>().Single().Text;
            text.Should().Contain("Authentication failed");
            text.Should().NotContain("tenant_id").And.NotContain("main.orders");
        }

        [Fact]
        public async Task Stdio_UnmappedIssuer_FailsClosedAsSanitizedError()
        {
            var factory = _host.Services.GetRequiredService<IBifrostAuthContextFactory>();
            var provider = BifrostMcpAdapter.CreateUserContextProvider(factory, _host.Services, StdioBearer(UnmappedIssuerToken));

            var result = await StdioQueryOrdersAsync(provider);
            result.IsError.Should().BeTrue();
            var text = result.Content.OfType<TextContentBlock>().Single().Text;
            text.Should().Contain("Authentication failed");
            text.Should().NotContain("unmapped.example");
        }

        // ---- a host factory's ordinal context is normalised at the projection seam ----

        private static IDictionary<string, object?> TwinTenantKeys() =>
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = "user-a", ["tenant_id"] = "tenant-a", ["Tenant_Id"] = "tenant-b",
            };

        [Fact]
        public async Task Stdio_HostFactoryTwinCaseKeys_RefusesAsSanitizedError()
        {
            var provider = BifrostMcpAdapter.CreateUserContextProvider(
                new FixedAuthContextFactory(TwinTenantKeys), _host.Services, StdioBearer(ValidToken));

            var result = await StdioQueryOrdersAsync(provider);
            result.IsError.Should().BeTrue("which of two case-variant tenant keys a module reads is undefined");
            result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("Authentication failed");
        }

        [Fact]
        public async Task Stdio_HostFactoryOrdinalCaseVariantKey_IsNormalised()
        {
            var provider = BifrostMcpAdapter.CreateUserContextProvider(
                new FixedAuthContextFactory(() => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = "user-a", ["Tenant_Id"] = "tenant-a",
                }), _host.Services, StdioBearer(ValidToken));

            var context = await provider(CancellationToken.None);
            context.TryGetValue("tenant_id", out var tenant).Should().BeTrue();
            tenant.Should().Be("tenant-a");
        }

        [Fact]
        public async Task Http_HostFactoryTwinCaseKeys_RefusedAtRevalidation()
        {
            var services = new ServiceCollection()
                .AddSingleton<IBifrostAuthContextFactory>(new FixedAuthContextFactory(TwinTenantKeys))
                .BuildServiceProvider();
            var httpContext = new DefaultHttpContext { RequestServices = services };
            httpContext.Request.Headers.Authorization = $"Bearer {ValidToken}";
            var accessor = new HttpContextAccessor { HttpContext = httpContext };
            var identity = new BifrostMcpHttpExtensions.McpHttpSessionIdentity(Auth, accessor, ValidToken);

            var act = () => identity.RevalidateAsync(CancellationToken.None).AsTask();

            await act.Should().ThrowAsync<McpIdentityException>();
        }

        // ---- a host factory returning null is refused with the funnelled refusal ----

        [Fact]
        public async Task Http_HostFactoryReturnsNull_RefusedAtRevalidation()
        {
            var services = new ServiceCollection()
                .AddSingleton<IBifrostAuthContextFactory>(new FixedAuthContextFactory(() => null!))
                .BuildServiceProvider();
            var httpContext = new DefaultHttpContext { RequestServices = services };
            httpContext.Request.Headers.Authorization = $"Bearer {ValidToken}";
            var accessor = new HttpContextAccessor { HttpContext = httpContext };
            var identity = new BifrostMcpHttpExtensions.McpHttpSessionIdentity(Auth, accessor, ValidToken);

            var act = () => identity.RevalidateAsync(CancellationToken.None).AsTask();

            await act.Should().ThrowAsync<McpIdentityException>();
        }

        [Fact]
        public async Task Stdio_HostFactoryReturnsNull_RefusesAsSanitizedError()
        {
            var provider = BifrostMcpAdapter.CreateUserContextProvider(
                new FixedAuthContextFactory(() => null!), _host.Services, StdioBearer(ValidToken));

            var result = await StdioQueryOrdersAsync(provider);
            result.IsError.Should().BeTrue();
            result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("Authentication failed");
        }

        // ---- a resolver failing under the caller's cancelled token is a cancellation ----

        [Fact]
        public async Task Http_ResolverThrowsItsOwnTypeUnderACancelledToken_SurfacesAsCancellation()
        {
            // SqlClient raises SqlException, not OperationCanceledException, when the token cancels
            // a command. MCP's identity funnel catches only its own refusal types, so that throw
            // escaped as an unhandled driver exception instead of a cancellation.
            using var aborted = new CancellationTokenSource();
            await using var services = new ServiceCollection()
                .AddSingleton(_host.Services.GetRequiredService<IBifrostAuthContextFactory>())
                .AddBifrostGrantResolver((identity, sp, ct) =>
                {
                    aborted.Cancel();
                    throw new InvalidOperationException("Operation cancelled by user.");
                })
                .BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            var httpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            httpContext.Request.Headers.Authorization = $"Bearer {ValidToken}";
            var identity = new BifrostMcpHttpExtensions.McpHttpSessionIdentity(
                Auth, new HttpContextAccessor { HttpContext = httpContext }, ValidToken);

            var act = () => identity.RevalidateAsync(aborted.Token).AsTask();

            (await act.Should().ThrowAsync<OperationCanceledException>())
                .Which.CancellationToken.Should().Be(aborted.Token);
        }

        private sealed class FixedAuthContextFactory : IBifrostAuthContextFactory
        {
            private readonly Func<IDictionary<string, object?>> _create;
            public FixedAuthContextFactory(Func<IDictionary<string, object?>> create) => _create = create;
            public IDictionary<string, object?> CreateUserContext(HttpContext context) => _create();
        }

        // ---- helpers ---------------------------------------------------------

        private const string SessionIdHeader = "Mcp-Session-Id";

        private const string InitializeRequest =
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"probe","version":"1.0"}}}""";

        private const string QueryOrdersRequest =
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"bifrost_query","arguments":{"table":"orders","detail":"full"}}}""";

        /// <summary>One raw request, so the test sees the headers and picks the token of each.</summary>
        private static async Task<HttpResponseMessage> PostAsync(IHost host, string body, string? token, string? session = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost/mcp")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (session is not null)
                request.Headers.Add(SessionIdHeader, session);
            return await host.GetTestClient().SendAsync(request);
        }

        private async Task<McpClient> ConnectHttpAsync(string? authorization)
        {
            var httpClient = _host.GetTestClient();
            var headers = new Dictionary<string, string>();
            if (authorization is not null)
                headers["Authorization"] = authorization;

            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri("http://localhost/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = headers,
            }, httpClient);
            // No discovery probe timer: TestServer aborts the open response when it fires, and the
            // client reports that as a failure instead of falling back. Kestrel falls back.
            return await McpClient.CreateAsync(transport, new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan });
        }

        private async Task<System.Text.Json.JsonElement> HttpQueryOrdersAsync(string authorization)
        {
            var client = await ConnectHttpAsync(authorization);
            try
            {
                var result = await client.CallToolAsync("bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "orders", ["detail"] = "full" });
                result.IsError.Should().NotBeTrue(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                return result.StructuredContent!.Value;
            }
            finally { await client.DisposeAsync(); }
        }

        private async Task<string> HttpQueryOrdersErrorAsync(string? authorization)
        {
            var client = await ConnectHttpAsync(authorization);
            try
            {
                var result = await client.CallToolAsync("bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "orders", ["detail"] = "full" });
                result.IsError.Should().BeTrue("the read must be rejected, never an empty/anonymous success");
                return result.Content.OfType<TextContentBlock>().Single().Text;
            }
            finally { await client.DisposeAsync(); }
        }

        private async Task<CallToolResult> StdioQueryOrdersAsync(Func<CancellationToken, ValueTask<IDictionary<string, object?>>> provider)
        {
            var executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
            var options = BifrostMcpServerFactory.CreateServerOptions(executor, EndpointPath, userContextProviderAsync: provider);

            var clientToServer = new System.IO.Pipelines.Pipe();
            var serverToClient = new System.IO.Pipelines.Pipe();
            var transport = new ModelContextProtocol.Server.StreamServerTransport(
                clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-stdio-matrix");
            await using var server = ModelContextProtocol.Server.McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
            try
            {
                return await client.CallToolAsync("bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "orders", ["detail"] = "full" });
            }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try { await run; } catch (OperationCanceledException) { }
            }
        }

        private static McpAuthOptions StdioBearer(string token) => new()
        {
            Mode = McpAuthMode.Bearer,
            ValidateBearerToken = Auth.ValidateBearerToken,
            CredentialSource = () => $"Bearer {token}" is var h ? McpCredentialSources.ExtractBearerToken(h) : null,
        };

        private static ClaimsPrincipal TenantPrincipal(string userId, string tenantId) =>
            new(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(LocalAuthClaims.Tenant, tenantId),
            }, authenticationType: "test"));

        private static ClaimsPrincipal UnmappedIssuerPrincipal() =>
            new(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "user-x"),
                new Claim("iss", "https://unmapped.example/"),
            }, authenticationType: "oidc"));
    }
}
