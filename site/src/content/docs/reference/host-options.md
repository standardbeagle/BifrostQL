---
title: BifrostQL Host Options & Registration Reference
description: Reference for BifrostQL ASP.NET Core registration methods and options classes for GraphQL, pgwire, RESP, LDAP, gRPC, OData, S3, MCP, and local auth.
---

A BifrostQL host is an ASP.NET Core app. It registers services with the `Add*` methods below and
mounts endpoints with `Use*` / `Map*`. Each front door configures its behavior through an options
class, configured in code callbacks. The `appsettings.json` keys a host reads are listed in the
[Configuration Reference](/BifrostQL/reference/configuration/).

Reflection over `BifrostQL.Server` and `BifrostQL.Mcp` generates the registration table and the
settable `*Options` class tables below. Defaults come from a fresh instance of each options class.
Integer byte limits are in bytes, and `TimeSpan` defaults are formatted in `ms`, `s`, `min`, or `h`
(`infinite` for `Timeout.InfiniteTimeSpan`). A default shown as `—` is unset: the property's
description says whether that turns the setting off, lets the host resolve it at runtime, or marks
a required member (`PgWireOptions.ServerCertificate` aborts startup if unset; `FeedOptions.Title`,
`FeedOptions.Link`, and `FeedOptions.Author` are C# `required` properties).

Fluent setup builders and configuration classes without public setters or an `Options` suffix
(`BifrostSetupOptions`, `BifrostMultiDbOptions`, `BifrostEndpointConfig`,
`BifrostLoggingConfiguration`, and `OidcClaimMapperBuilder`) are omitted from the generated
`*Options` section and documented in [Fluent setup and configuration types](#fluent-setup-and-configuration-types)
below.

Start with [Installation & Setup](/BifrostQL/getting-started/) for a minimal host, and
[Configuration Reference](/BifrostQL/reference/configuration/) for `appsettings.json`. Listener
exposure for the non-HTTP front doors defaults to loopback; see each front door's guide before
widening it.

## Minimal host and middleware ordering

Middleware placement matters because `UseBifrostQL()` and `UseBifrostEndpoints()` add
`UseAuthentication()` when authentication is enabled. HTTP mounts that inspect `HttpContext.User`
must run after authentication middleware, and the SPA fallback must run last so it does not shadow
API routes:

```csharp
using BifrostQL.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostInfo();
builder.Services.AddBifrostSavedObjects(savedObjectStore);

var app = builder.Build();

app.UseBifrostInfo();          // before UseBifrostQL / UseBifrostEndpoints
app.UseBifrostQL();            // mounts /graphql and adds UseAuthentication when auth is enabled
app.UseBifrostBlobs();         // after UseBifrostQL (reads HttpContext.User)
app.UseBifrostSavedObjects();  // after UseBifrostQL (reads HttpContext.User)
app.UseBifrostAppMetadata();   // after UseBifrostQL (reads HttpContext.User)
app.UseBifrostSpa();           // last, so the index.html fallback does not shadow API routes

await app.RunAsync();
```

| Pipeline position | Calls | Reason |
|---|---|---|
| Before `UseBifrostQL` / `UseBifrostEndpoints` | `UseBifrostInfo`, `UseWebSockets` (before `UseBifrostBinary`), explicit `UseAuthentication` (when `DisableAuth` is `true` with `UseBifrostLocalAuth`) | Info headers wrap downstream responses; WebSockets must be active before `UseBifrostBinary`; explicit auth populates `HttpContext.User` when GraphQL auth is disabled. |
| Core GraphQL mount | `UseBifrostQL` or `UseBifrostEndpoints` | Adds `UseAuthentication()` and `UseCookiePolicy()` when auth is enabled, maps the OIDC sign-out route (`JwtSettings:SignOutPath`) when `JwtSettings` is bound, then maps GraphQL and GraphiQL. |
| After authentication / `UseBifrostQL` | `UseBifrostBlobs`, `UseBifrostSavedObjects`, `UseBifrostAppMetadata`, `UseBifrostChat`, `UseBifrostBinary`, `UseBifrostLocalAuth`, `UseBifrostOData` (for Bearer), `UseBifrostFeeds` (for Bearer) | Mounting ahead of authentication makes every caller appear anonymous. |
| Order-independent opt-in mounts | `UseBifrostS3`, `UseBifrostPrometheus`, `MapBifrostGrpcAsync`, `MapBifrostMcp` | Each authenticates on its own protocol or dedicated route/listener (call `UseBifrostPrometheus` and `UseBifrostS3` unconditionally; both no-op when unregistered). |
| Last in pipeline | `UseBifrostSpa` | Serves static assets and falls back unmatched routes to `index.html`. |

Dedicated protocol front doors and nested options configure in service registration:

```csharp
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Prometheus;

// Dedicated TCP front door (pgwire): ServerCertificate and IPgCredentialStore are both required.
builder.Services.AddSingleton<IPgCredentialStore, MyPgCredentialStore>();
builder.Services.AddBifrostPgwire(o =>
{
    o.Port = 5432;
    o.ServerCertificate = X509Certificate2.CreateFromPemFile("server.crt", "server.key");
});

// Nested options (Prometheus /metrics): business metrics stay off until armed.
builder.Services.AddBifrostPrometheus(o =>
{
    o.Security.BusinessMetricsEnabled = true;
    o.Security.ScrapeCredential = builder.Configuration["Prometheus:ScrapeCredential"];
    o.Security.ServiceIdentity = servicePrincipal;
    o.Exposition.RoutePath = "/metrics";
    o.Exposition.CacheTtl = TimeSpan.FromSeconds(10);
    o.Collection.QueryTimeout = TimeSpan.FromSeconds(10);
});
```

## Registration methods (Add*, Use*, Map*)

All methods below ship in the `BifrostQL.Server` NuGet package except `AddBifrostMcpHttp`,
`AddBifrostMcpTools`, and `MapBifrostMcp`, which ship in `BifrostQL.Mcp`. The companion method for
`UseBifrostAppMetadata` — `AddBifrostAppMetadata(IAppMetadataSource)` and
`AddBifrostAppMetadata(IReadOnlyList<IAppMetadataSource>)` — ships in `BifrostQL.Core` (namespace
`BifrostQL.Core.AppMetadata`) and therefore does not appear in the generated server/MCP table.

<!-- generated:begin registration-methods -->
| Method | Extends | Parameters | Description |
|---|---|---|---|
| `AddBifrostCdcSinks` | `IHealthChecksBuilder` | `string name`, `HealthStatus? failureStatus`, `IEnumerable<string>? tags` | Adds the CDC sink health check: `builder.Services.AddHealthChecks().AddBifrostCdcSinks();`. A paused sink reports `failureStatus` (default Unhealthy). |
| `AddBifrostDatabaseErrorMapper<T>` | `IServiceCollection` |  | Registers `T` as an `Resolvers.IDatabaseErrorMapper`: a constraint violation a GraphQL field fails on is answered with the error the mapper returns (its own code and sentence), or BifrostQL's answer when it returns null. Several mappers are asked in registration order. A singleton: a mapper reads only the violation it is handed. |
| `AddBifrostEndpoints` | `IServiceCollection` | `Action<BifrostMultiDbOptions> optionSetter` | Registers multiple BifrostQL database endpoints. Each endpoint serves a different database at its own GraphQL path with independent configuration. |
| `AddBifrostEngine` | `IServiceCollection` |  | Registers the BifrostEngine and its dependencies in the DI container. Call during service configuration, before UseBifrostFrontend. |
| `AddBifrostErrorLogging` | `IGraphQLBuilder` | `Action<BifrostLoggingConfiguration>? configureOptions` | Logs GraphQL execution errors through Bifrost's logging module on a GraphQL.NET builder. Calls `BifrostLoggingExtensions.AddBifrostLogging`. |
| `AddBifrostFeeds` | `IServiceCollection` | `FeedOptions feed`, `Action<FeedEndpointOptions>? configure` | Registers the opt-in feed endpoint's services: the mounting `Feeds.FeedEndpointOptions`, the presentation/bounds `feed`, the `Feeds.FeedAuthenticator` (which resolves the shared `Server.IBifrostAuthContextFactory` and an optional host-supplied `Feeds.IFeedCredentialStore` — a Bearer-only deployment registers none and scoped-token requests then fail closed), and the `Feeds.FeedReadPlanner` over `Resolvers.IQueryIntentExecutor`. Idempotent registrations use `TryAdd` so a host may override any seam before calling this. |
| `AddBifrostGrantResolver<T>` | `IServiceCollection` |  | Registers a per-request grant resolver (scoped). The resolver runs once per user-context assembly, for authenticated principals, at the single point every transport builds that context; its grants are unioned into the `permissions` context key before any security module reads it. A database read per assembly is the expected shape (a permission change takes effect on the next request, not at token expiry); caching is the application's business. Transport shape: pgwire, RESP and LDAP assemble identity once per CONNECTION at login (a permission change takes effect on the next connection), and the Prometheus scrape service identity runs it once per scrape. The resolver is awaited on the request path; no thread blocks on it. Fail closed: a throwing resolver empties the permission set for that request and logs a Warning; a null result is treated as empty. |
| `AddBifrostGrantResolver` | `IServiceCollection` | `Func<AppIdentity, IServiceProvider, CancellationToken, ValueTask<IReadOnlyCollection<string>>> resolve` | Delegate overload of `BifrostServiceCollectionExtensions.AddBifrostGrantResolver`. The delegate receives the request's identity, the request's `System.IServiceProvider` (resolve scoped services such as a DbContext from it), and the request's cancellation token. |
| `AddBifrostGrpc` | `IServiceCollection` | `Action<GrpcWireOptions> configure` | Registers the opt-in gRPC front door and binds its dedicated HTTP/2 listener on the port `Grpc.GrpcWireOptions` configures (a bind failure aborts startup). The host also calls `BifrostGrpcExtensions.MapBifrostGrpcAsync` to expose the routes. |
| `AddBifrostInfo` | `IServiceCollection` |  | Registers required services for the BifrostQL info endpoint. Call during service configuration (before Build). |
| `AddBifrostLdap` | `IServiceCollection` | `Action<LdapWireOptions> configure` | Adds the LDAP front door. The options are validated eagerly here so a misconfigured limit (or an illegal port) fails at registration rather than after the listener binds, and again at `LdapWireAdapter.StartAsync` so host startup aborts on any invalid config. |
| `AddBifrostLocalAuth` | `IServiceCollection` | `string connectionString`, `Action<LocalAuthOptions>? configure` | Registers local DB-backed user login for self-hosted deployments. The app-user table lives in the same database BifrostQL serves, reached through a server-side `Model.IDbConnFactory` built from `connectionString` — the database credentials never reach the client. Adds cookie authentication and the `Auth.LocalUserStore`; pair with `UseBifrostLocalAuth()` to map the login/logout endpoints. The app-user table is not served by any endpoint until a metadata rule names it (`LocalAuthOptions.UserTable`). |
| `AddBifrostLogging` | `IServiceCollection` | `Action<BifrostLoggingConfiguration>? configureOptions` | Registers the settings and module Bifrost's own error logging and query observer read. Sinks and levels come from the host's logging configuration. |
| `AddBifrostMcpHttp` | `IServiceCollection` | `McpAuthOptions? authOptions`, `string? endpoint` | Registers the BifrostQL MCP server on the Streamable HTTP transport. `authOptions` selects the auth posture (default `McpAuthMode.FailClosed`) and the write opt-in; `endpoint` selects the registered GraphQL endpoint whose cached model/connection the tools execute against (null = the single registered endpoint). Call `BifrostMcpHttpExtensions.MapBifrostMcp` to expose the route. |
| `AddBifrostMcpTools` | `IServiceCollection` | `string filePath` | Registers a declarative MCP tool document read from `filePath` at host start. |
| `AddBifrostMcpTools` | `IServiceCollection` | `IDeclarativeToolDocumentSource source` | Registers a declarative MCP tool document from `source`. Nothing is read at registration; the document loads at host start. |
| `AddBifrostMcpTools` | `IServiceCollection` | `Func<CancellationToken, Task<Stream>> openStream`, `string description` | Registers a document read from a stream `openStream` opens at host start. Nothing is read at registration; the loader disposes the stream. |
| `AddBifrostOidcClaimMappers` | `IServiceCollection` | `Action<OidcClaimMapperBuilder> configure` | Registers OIDC claim mappers so authenticated Microsoft 365 and Google principals normalize to the same `Auth.AppIdentity` contract local auth produces. Each mapper is keyed by the issuer URL of the OIDC provider it maps; `UseUiAuth()` selects a mapper by the principal's `iss` claim and re-issues the cookie in the shared local-auth claim shape. Pair with the `AddOpenIdConnect("oauth2", ...)` wiring already configured by AddBifrostQL. The pairs compose with the one `JwtSettings:Mapper` registers for `JwtSettings:Authority`, and with earlier calls; an issuer registered twice throws `System.ArgumentException` at registration. |
| `AddBifrostPgwire` | `IServiceCollection` | `Action<PgWireOptions> configure` | Adds the pgwire front door. The host must separately register an `Pgwire.IPgCredentialStore` (the identity source pg logins authenticate against) and set `PgWireOptions.ServerCertificate` — both are hard requirements, enforced fail-fast at startup, so the port can never come up authenticating anonymously or without TLS. |
| `AddBifrostPrometheus` | `IServiceCollection` | `Action<PrometheusServerOptions> configure` | Registers the opt-in Prometheus `/metrics` front door: the credential gate, scope resolver, collectors and engine self-metrics. Business metrics stay off until `PrometheusServerOptions.Security` enables them and sets a credential. Mount it with `BifrostPrometheusExtensions.UseBifrostPrometheus`. |
| `AddBifrostQL` | `IServiceCollection` | `Action<BifrostSetupOptions> optionSetter` | Registers BifrostQL for a host: `optionSetter` names the configuration section, auth, modules and protocol adapters on `Server.BifrostSetupOptions`. Pair it with `BifrostServiceCollectionExtensions.UseBifrostQL` to mount the endpoint. |
| `AddBifrostResp` | `IServiceCollection` | `Action<RespWireOptions> configure` | Adds the RESP front door. The host must separately register an `Resp.IRespCredentialStore` (the identity source AUTH authenticates against) — a hard requirement, resolved fail-fast at startup, so an auth-required port can never come up without an identity source. It also registers the built-in command handlers: GET, MGET, EXISTS, TYPE, HGETALL, HGET, HMGET, SCAN, and the SET, HSET, HMSET, DEL and MSET write commands. Any other `Resp.IRespCommandHandler` registered in DI joins the connection handler's dispatch table. |
| `AddBifrostSavedObjects` | `IServiceCollection` | `ISavedObjectStore store` | Registers the saved-object store implementation for the endpoint to resolve. |
| `MapBifrostGrpcAsync` | `IEndpointRouteBuilder` | `CancellationToken cancellationToken` | Loads the endpoint model, then maps the dynamic Get/List/Stream service and the identity-filtered reflection service into the endpoint pipeline. Requires `UseRouting`/endpoint routing (the default in minimal hosting). |
| `MapBifrostMcp` | `IEndpointRouteBuilder` | `string pattern` | Maps the Streamable HTTP MCP endpoint (default `/mcp`). |
| `UseBifrostAppMetadata` | `IApplicationBuilder` | `Action<BifrostAppMetadataOptions>? configure` | Maps the app-metadata overlay endpoint, which serves the loaded `AppMetadata.AppMetadataModel` as the stable camelCase JSON contract for SPA and React Native clients. The endpoint returns an empty overlay when none has been registered via `AddBifrostAppMetadata`, so it always serves the stable contract. |
| `UseBifrostBinary` | `IApplicationBuilder` | `string path`, `int chunkThreshold`, `int ackWindow`, `string[]? allowedOrigins`, `string? graphqlPath`, `bool? requireAuthentication`, `int maxConnections`, `TimeSpan? firstFrameTimeout`, `TimeSpan? idleTimeout`, `TimeSpan? ackTimeout`, `TimeSpan? writeTimeout` | Maps the BifrostQL binary WebSocket endpoint at the specified path. Clients connect via WebSocket and exchange protobuf-encoded binary frames. Large responses are automatically chunked with CRC32 integrity checksums and backpressure via ACK windowing. Requires AddBifrostEngine() in service configuration and UseWebSockets() before this call. |
| `UseBifrostBlobs` | `IApplicationBuilder` | `Action<BifrostBlobOptions>? configure` | Mounts the direct binary-link endpoint (see `Server.BifrostBlobMiddleware`). Mount it after `UseBifrostQL()` / `UseBifrostEndpoints()`: a mount ahead of the authentication middleware they add sees every caller as anonymous. The auth requirement is the served endpoint's (`MountAuthRequirement`) unless `BifrostBlobOptions.RequireAuth` overrides it. Refuses to mount when `BifrostBlobOptions.Endpoint` is null with several endpoints registered, or names no registered endpoint. |
| `UseBifrostChat` | `IApplicationBuilder` | `Action<BifrostChatOptions>? configure` | Maps the BifrostQL chat endpoints (`Server.BifrostChatMiddleware`): `POST {Path}/conversations` and `POST {Path}/conversations/{id}/messages` (SSE streaming). Opt-in — call after `AddBifrostEndpoints`/`AddBifrostQL` and after `UseAuthentication` in the pipeline, mirroring `BifrostServiceCollectionExtensions.UseBifrostAppMetadata`. Fails fast at startup, not on the first user request: the options are validated here and `Chat.IChatCompletionService` is resolved eagerly, so a deployment with chat endpoints registered but no Anthropic api key configured refuses to start. |
| `UseBifrostEndpoints` | `IApplicationBuilder` |  | Maps all registered BifrostQL database endpoints to their configured paths. Call after AddBifrostEndpoints in the service configuration. With auth enabled and `JwtSettings` bound, it also maps the OIDC login's sign-out route, `POST {JwtSettings:SignOutPath}` (default `/auth/logout`). |
| `UseBifrostFeeds` | `IApplicationBuilder` |  | Mounts the feed endpoint on its own `FeedEndpointOptions.RoutePrefix` branch when it has been enabled via `BifrostFeedExtensions.AddBifrostFeeds`. A no-op when unregistered/disabled, so a host can call it unconditionally, and it never alters existing routes. |
| `UseBifrostFrontend` | `IApplicationBuilder` | `string path`, `IProtocolFrontend frontend`, `bool? requireAuthentication` | Maps a protocol frontend to a specific endpoint path. The frontend handles parsing and serialization; the BifrostEngine handles execution. |
| `UseBifrostGraphQL` | `IApplicationBuilder` | `string path`, `bool? requireAuthentication` | Maps the default GraphQL frontend to a specific endpoint path. Convenience method that creates a GraphQLFrontend from the registered IGraphQLSerializer. |
| `UseBifrostHttp3` | `WebApplicationBuilder` | `Action<BifrostHttp3Options>? configure` | Configures Kestrel to support HTTP/3 alongside HTTP/1.1 and HTTP/2. HTTP/3 runs over QUIC, eliminating TCP head-of-line blocking and enabling 0-RTT reconnection and connection migration. The HTTPS endpoint is configured with `HttpProtocols.Http1AndHttp2AndHttp3` so clients can negotiate the best available protocol via ALPN. An optional HTTP endpoint serves HTTP/1.1 and HTTP/2 traffic without TLS. Requires a valid TLS certificate (development certificate or configured cert). |
| `UseBifrostInfo` | `IApplicationBuilder` | `Action<BifrostInfoOptions>? configure` | Adds the BifrostQL info endpoint and server header middleware. Call before UseBifrostQL/UseBifrostEndpoints in the pipeline. |
| `UseBifrostLocalAuth` | `IApplicationBuilder` |  | Registers the local auth login and logout endpoints on the application pipeline. Call after authentication middleware so the issued cookie is honored on subsequent requests. |
| `UseBifrostOData` | `IApplicationBuilder` |  | Mounts the opt-in OData v4 HTTP endpoint when it has been enabled via `BifrostSetupOptions.AddODataEndpoint` / `BifrostMultiDbOptions.AddODataEndpoint`. A no-op when the endpoint was not enabled, so a host can call it unconditionally, and it never alters the existing GraphQL/binary routes — the adapter is mounted on its own branch at `ODataOptions.RoutePrefix`. |
| `UseBifrostPrometheus` | `IApplicationBuilder` |  | Mounts the opt-in Prometheus `/metrics` endpoint when it has been registered via `BifrostPrometheusExtensions.AddBifrostPrometheus`. A no-op when it was not registered, so a host can call it unconditionally, and it never alters the existing GraphQL/binary routes — the endpoint is mounted on its own branch at `PrometheusExpositionOptions.RoutePath`. Eagerly resolves the credential gate so the slice-3 arming posture warning fires at startup. |
| `UseBifrostQL` | `IApplicationBuilder` |  | Mounts the GraphQL endpoint and playground with the login gate covering every route (`BifrostAuthGateScope.AllRoutes`). Requires `AddBifrostQL`. |
| `UseBifrostQL` | `IApplicationBuilder` | `BifrostAuthGateScope gateScope` | Mounts the GraphQL endpoint and playground. With auth enabled, `gateScope` decides which requests the login gate (`UIAuthMiddleware.UseUiAuth`) covers: `BifrostAuthGateScope.AllRoutes` (the default) gates every request that reaches this point in the pipeline, the host's own routes included; `BifrostAuthGateScope.BifrostRoutes` gates only the GraphQL endpoint and the playground, so the host's other routes keep whatever authorization they declare. Choosing `BifrostRoutes` widens what an anonymous caller reaches: every host route must then carry its own authorization. With auth enabled and `JwtSettings` bound, it also maps the OIDC login's sign-out route, `POST {JwtSettings:SignOutPath}` (default `/auth/logout`), ahead of the login gate. |
| `UseBifrostS3` | `IApplicationBuilder` |  | Mounts the opt-in S3-compatible HTTP endpoint when it has been enabled via `BifrostSetupOptions.AddS3Endpoint` / `BifrostMultiDbOptions.AddS3Endpoint`. A no-op when the endpoint was not enabled, so a host can call it unconditionally. |
| `UseBifrostSavedObjects` | `IApplicationBuilder` | `Action<BifrostSavedObjectsOptions>? configure` | Adds the `/_saved-objects` CRUD middleware to the pipeline. Mount it after `UseBifrostQL()` / `UseBifrostEndpoints()`: a mount ahead of the authentication middleware they add sees every caller as anonymous. The auth requirement comes from `MountAuthRequirement` unless `BifrostSavedObjectsOptions.RequireAuth` overrides it. |
| `UseBifrostSchemaReload` | `IApplicationBuilder` | `Action<BifrostSchemaReloadEndpointOptions>? configure` | Mounts `POST /_schema-reload`, the admin-only trigger that reloads the schema without restarting the host (see `SchemaReload.IBifrostSchemaReloader`). Mount it after `UseBifrostQL()` / `UseBifrostEndpoints()`: a mount ahead of the authentication they add sees every caller as anonymous, and is refused. Refuses to mount when `BifrostSchemaReloadEndpointOptions.GraphQlEndpoint` cannot name one registered endpoint. |
| `UseBifrostSpa` | `IApplicationBuilder` | `Action<BifrostSpaOptions>? configure` | Serves static SPA assets and adds an `index.html` route fallback that does not shadow GraphQL, the GraphQL playground, health, or `/api` routes. Call after `UseBifrostQL` so the GraphQL endpoint is registered first. |
| `UseUiAuth` | `IApplicationBuilder` |  | The login gate `UseBifrostQL` installs when auth is on. An unauthenticated API caller (bearer token or JSON request) gets 401; a browser is sent to the OIDC login, which returns it to `/`, or to the local path and query it asked for when `JwtSettings:RetainRequestUrl` is true. Authenticated requests continue. |
<!-- generated:end registration-methods -->

### Parameter defaults and return types for key methods

Every `Add*` method on `IServiceCollection` returns `IServiceCollection`, except `AddBifrostMcpHttp`
which returns `IMcpServerBuilder`. Every `Use*` method on `IApplicationBuilder` returns
`IApplicationBuilder`, `UseBifrostHttp3` returns `WebApplicationBuilder`, `MapBifrostGrpcAsync`
returns `Task` (`cancellationToken = default`), and `MapBifrostMcp` returns
`IEndpointConventionBuilder` (`pattern = "/mcp"`).

All 11 parameters of `UseBifrostBinary` are optional:

| Parameter | Default |
|---|---|
| `path` | `"/bifrost-ws"` |
| `chunkThreshold` | `65536` (`ChunkSender.DefaultChunkThreshold`, 64 KiB) |
| `ackWindow` | `8` (`ChunkSender.DefaultAckWindow`) |
| `allowedOrigins` | `null` (same-origin only) |
| `graphqlPath` | `null` (single registered endpoint) |
| `requireAuthentication` | `null` (inherits from served endpoint) |
| `maxConnections` | `100` (`BifrostBinaryMiddleware.DefaultMaxConnections`) |
| `firstFrameTimeout` | `null` (`30 s`, `BifrostBinaryMiddleware.DefaultFirstFrameTimeout`) |
| `idleTimeout` | `null` (`10 min`, `BifrostBinaryMiddleware.DefaultIdleTimeout`) |
| `ackTimeout` | `null` (`60 s`, `ChunkSender.DefaultAckTimeout`) |
| `writeTimeout` | `null` (`30 s`, `BifrostBinaryMiddleware.DefaultWriteTimeout`) |

## Options classes and default values

Use this index to find which registration method or parent property consumes each options class:

| Options class | Package | Consumed by | Guide |
|---|---|---|---|
| [`BifrostAppMetadataOptions`](#bifrostappmetadataoptions) | `BifrostQL.Server` | `UseBifrostAppMetadata` | [App Metadata Overlay](/BifrostQL/concepts/app-metadata-overlay/) |
| [`BifrostBlobOptions`](#bifrostbloboptions) | `BifrostQL.Server` | `UseBifrostBlobs` | — |
| [`BifrostChatOptions`](#bifrostchatoptions) | `BifrostQL.Server` | `UseBifrostChat` | [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/) |
| [`BifrostHttp3Options`](#bifrosthttp3options) | `BifrostQL.Server` | `UseBifrostHttp3` | [Configuration Reference](/BifrostQL/reference/configuration/) |
| [`BifrostInfoOptions`](#bifrostinfooptions) | `BifrostQL.Server` | `UseBifrostInfo` | — |
| [`BifrostSavedObjectsOptions`](#bifrostsavedobjectsoptions) | `BifrostQL.Server` | `UseBifrostSavedObjects` | [Saved Objects](/BifrostQL/concepts/saved-objects/) |
| [`BifrostSpaOptions`](#bifrostspaoptions) | `BifrostQL.Server` | `UseBifrostSpa` | [Hosted SPA / API Mode](/BifrostQL/guides/hosted-spa/) |
| [`FeedEndpointOptions`](#feedendpointoptions) | `BifrostQL.Server` | `AddBifrostFeeds` (`configure` callback) | [Syndication Feeds](/BifrostQL/guides/feeds/) |
| [`FeedOptions`](#feedoptions) | `BifrostQL.Server` | `AddBifrostFeeds` (`feed` parameter) | [Syndication Feeds](/BifrostQL/guides/feeds/) |
| [`GrpcWireOptions`](#grpcwireoptions) | `BifrostQL.Server` | `AddBifrostGrpc` | [gRPC Endpoint](/BifrostQL/guides/grpc/) |
| [`LdapWireOptions`](#ldapwireoptions) | `BifrostQL.Server` | `AddBifrostLdap` | [LDAP Directory Endpoint](/BifrostQL/guides/ldap/) |
| [`LocalAuthOptions`](#localauthoptions) | `BifrostQL.Server` | `AddBifrostLocalAuth` | [Authentication](/BifrostQL/guides/authentication/) |
| [`McpAuthOptions`](#mcpauthoptions) | `BifrostQL.Mcp` | `AddBifrostMcpHttp` / DI singleton for `BifrostMcpAdapter` | [MCP Server](/BifrostQL/guides/mcp-server/) |
| [`McpToolBudgetOptions`](#mcptoolbudgetoptions) | `BifrostQL.Mcp` | `McpToolPolicyOptions.Budget` | [Authoring MCP Tools](/BifrostQL/guides/mcp-tool-authoring/) |
| [`McpToolPolicyOptions`](#mcptoolpolicyoptions) | `BifrostQL.Mcp` | `McpAuthOptions.ToolPolicy` | [Authoring MCP Tools](/BifrostQL/guides/mcp-tool-authoring/) |
| [`ODataOptions`](#odataoptions) | `BifrostQL.Server` | `BifrostSetupOptions.AddODataEndpoint` / `BifrostMultiDbOptions.AddODataEndpoint` | [OData v4 Endpoint](/BifrostQL/guides/odata/) |
| [`PgWireOptions`](#pgwireoptions) | `BifrostQL.Server` | `AddBifrostPgwire` | [PostgreSQL Wire Protocol (pgwire)](/BifrostQL/guides/pgwire/) |
| [`PrometheusCollectionOptions`](#prometheuscollectionoptions) | `BifrostQL.Server` | `PrometheusServerOptions.Collection` | [Prometheus Metrics](/BifrostQL/guides/prometheus/) |
| [`PrometheusExpositionOptions`](#prometheusexpositionoptions) | `BifrostQL.Server` | `PrometheusServerOptions.Exposition` | [Prometheus Metrics](/BifrostQL/guides/prometheus/) |
| [`PrometheusScrapeSecurityOptions`](#prometheusscrapesecurityoptions) | `BifrostQL.Server` | `PrometheusServerOptions.Security` | [Prometheus Metrics](/BifrostQL/guides/prometheus/) |
| [`PrometheusServerOptions`](#prometheusserveroptions) | `BifrostQL.Server` | `AddBifrostPrometheus` | [Prometheus Metrics](/BifrostQL/guides/prometheus/) |
| [`RespWireOptions`](#respwireoptions) | `BifrostQL.Server` | `AddBifrostResp` | [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/) |
| [`S3Options`](#s3options) | `BifrostQL.Server` | `BifrostSetupOptions.AddS3Endpoint` / `BifrostMultiDbOptions.AddS3Endpoint` | [S3-Compatible Object Endpoint](/BifrostQL/guides/s3/) |

Note on generated delegate nullability: in `McpAuthOptions`, the full C# signatures of
`CredentialSource` and `ValidateBearerToken` carry nullable generic return arguments —
`Func<string?>?` and `Func<string, ClaimsPrincipal?>?` — which the generated table renders without
the inner `?`.

Note on `LocalAuthOptions` startup requirements: `RequireMfa` defaults to `true`, which requires
setting `MfaKeyRef` and registering both `IRootKeyProvider` and a durable `IDataEncryptionKeyStore`
(validated during `AddBifrostLocalAuth` and at host startup by `LocalAuthStateProvisioner`). For a
password-only host, set `RequireMfa = false` explicitly.

<!-- generated:begin options-classes -->
### `BifrostAppMetadataOptions`

Namespace `BifrostQL.Server`. Configuration for the BifrostQL app-metadata overlay endpoint. The endpoint serves the loaded `AppMetadata.AppMetadataModel` as the stable camelCase JSON contract defined by `AppMetadata.AppMetadataJson`, ready for consumption by SPA and React Native clients.

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Whether the app-metadata endpoint is enabled. Default: true. |
| `Path` | `string` | `/_app-metadata` | The path for the app-metadata endpoint. Default: "/_app-metadata". |
| `RequireAuth` | `bool?` | — | Overrides whether authentication is required to access the endpoint. Null (the default) inherits the requirement of the GraphQL endpoint the overlay is filtered against (`BifrostAppMetadataOptions.GraphQlEndpoint`) through `MountAuthRequirement`, the one derivation every HTTP mount uses: required unless that endpoint sets `DisableAuth`, and required when no endpoint is registered (several with none named, or an unregistered name, refuse the mount). |
| `GraphQlEndpoint` | `string?` | — | The registered GraphQL endpoint path whose cached model the overlay is filtered against. Null selects the single registered endpoint. With several registered and none named, or a path no endpoint is registered under, `UseBifrostAppMetadata` refuses to mount rather than guess. |

### `BifrostBlobOptions`

Namespace `BifrostQL.Server`. Options for the direct binary-link endpoint. Caps are part of the contract: an unbounded response is a defect, not a default.

| Property | Type | Default | Description |
|---|---|---|---|
| `Path` | `string` | `/_blob` | Base path. Default `/_blob`. |
| `RequireAuth` | `bool?` | — | Overrides whether a caller must present an identity that projects to a non-empty Bifrost user context. Null (the default) inherits the requirement of the GraphQL endpoint blobs are read from (`BifrostBlobOptions.Endpoint`) through `MountAuthRequirement`: the blob URL serves the same rows the endpoint does, so it carries the same gate, and it fails closed when the endpoint cannot be identified. |
| `Endpoint` | `string?` | — | The registered GraphQL endpoint whose cached model/connection blobs are read from. Null selects the single registered endpoint. With several registered and none named, or a path no endpoint is registered under, `UseBifrostBlobs` refuses to mount rather than guess. |
| `MaxBlobBytes` | `int` | `33554432` | Upper bound on a served blob, in decoded bytes. Over the cap is an explicit 413, never a truncated body; HTTP Range only windows the wire. Default 32 MiB. |
| `ServeFileColumns` | `bool` | `true` | Whether the endpoint also serves file columns (a `file` column, or one whose column declares `storage`): the object the row's file pointer names, read from its storage bucket after the same row read `_fileDownload` runs. On by default, so a stored upload in local storage has a browser address. False serves binary columns only. |

### `BifrostChatOptions`

Namespace `BifrostQL.Server`. Configuration for the BifrostQL chat endpoints (see `Server.BifrostChatMiddleware`).

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Whether the chat endpoints are enabled. Default: true. |
| `Path` | `string` | `/_chat` | Base path the chat endpoints mount under. Default: "/_chat". |
| `GraphQlEndpoint` | `string?` | — | The registered GraphQL endpoint path whose schema (and chat table pair) the chat endpoints serve. Chat connector tools (explore, media, plan) build from and run against this endpoint, and plan confirmations key their identity by its model. Null uses the single registered endpoint. |
| `HistoryLimit` | `int` | `50` | Maximum number of stored messages sent to the model per completion, newest kept. A conversation longer than this is truncated from the oldest side — the model never sees the truncated turns. Default: 50. |
| `MaxMessageLength` | `int` | `32768` | Maximum length of a single chat message's `content`, in characters. Every persisted message rides later completions in history (up to `BifrostChatOptions.HistoryLimit` of them), so an unbounded message is an unbounded per-completion payload: an over-cap message is rejected with 400 before any store call. The request body itself is bounded at 6 × MaxMessageLength + 1 KiB (the worst legal JSON encoding writes each character as a six-byte `\uXXXX` escape, plus the envelope); over that is 413 before the body is materialized. Default: 32768. |
| `SystemPrompt` | `string?` | — | Optional system prompt prepended to every completion request. Deployment configuration only — never client input. |
| `MaxToolIterations` | `int` | `8` | Maximum model turns per completion when chat connectors expose tools (see `ChatCompletionToolOptions.MaxToolIterations`). Exceeding it ends the stream with `error {code:"tool-loop-limit"}` and persists no assistant row. Default: 8. |
| `MaxMediaBytes` | `int` | `16777216` | Largest stored media value the `GET {Path}/media/{table}/{id}` route serves, in decoded bytes. The stored size is measured on the database side before the value is read (BlobByteLengthProbe); a larger value answers 413 `media-too-large` without entering memory. Default: 16 MiB. |
| `Profile` | `string?` | — | A registered profile every chat request runs under: its metadata overlay (hidden tables and columns, read-only tables, row filters, policy) shapes the tools the model is given and every read and write those tools run. The client cannot choose another profile on the chat mount: `X-BifrostQL-Profile` and `?profile=` are ignored. A caller without the profile's `requireRole` gets 403 before the request body is read. Null (the default) runs chat under the caller's projected context, which is the endpoint's base model unless the host's identity projection stamps a profile. |

### `BifrostHttp3Options`

Namespace `BifrostQL.Server`. Options for configuring HTTP/3 support in BifrostQL's Kestrel server. HTTP/3 uses QUIC transport, providing benefits over HTTP/2: - Independent streams eliminate head-of-line blocking - 0-RTT connection establishment via TLS 1.3 reduces reconnect latency - Connection migration allows seamless IP changes (mobile networks) Protocol fallback is automatic via ALPN negotiation: HTTP/3 (QUIC) -> HTTP/2 (TCP+TLS) -> HTTP/1.1 (TCP+TLS)

| Property | Type | Default | Description |
|---|---|---|---|
| `HttpsPort` | `int` | `5001` | The HTTPS port to listen on. Defaults to 5001. HTTP/3 requires TLS, so only HTTPS endpoints support HTTP/3. |
| `HttpPort` | `int?` | `5000` | Optional HTTP port for plaintext traffic (HTTP/1.1 and HTTP/2 only). Set to null to disable plaintext HTTP. Defaults to 5000. |
| `ListenAddress` | `IPAddress` | `127.0.0.1` | The IP address both endpoints bind to. Defaults to `IPAddress.Loopback`: an undeclared exposure is loopback. Binding `IPAddress.Any` (or a LAN address) publishes the HTTPS endpoint and the plaintext `BifrostHttp3Options.HttpPort` to that network, so widening is an explicit operator decision. |

### `BifrostHttpOptions`

Namespace `BifrostQL.Server`. Options for the GraphQL HTTP mount (`Server.BifrostHttpMiddleware`). Configure with `services.Configure<BifrostHttpOptions>(o => ...)`; an unconfigured host gets the defaults below.

| Property | Type | Default | Description |
|---|---|---|---|
| `ThrowStatementTimeoutToHost` | `bool` | `false` | How a statement the database cancelled at its own time limit (PostgreSQL `statement_timeout`, SQLSTATE `57014`, or a driver command timeout) is answered. By default (`false`) the mount answers it itself, like every other database condition: HTTP 200 with a GraphQL error whose `extensions.code` is `STATEMENT_TIMEOUT`, with a sentence a client can show (`This took too long, so the database stopped it. Nothing it was changing was saved; try again.`). |

### `BifrostInfoOptions`

Namespace `BifrostQL.Server`. Configuration for the BifrostQL info/status endpoint and server headers.

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Whether the info endpoint is enabled. Default: true. |
| `Path` | `string` | `/_info` | The path for the info endpoint. Default: "/_info". |
| `RequireAuth` | `bool` | `true` | Whether authentication is required to access the info endpoint. Default: true. The response leaks the server version, database engine, active security-module class names, and schema hash — reconnaissance an attacker can use — so it is gated by default. Set to false to expose an anonymous status/health endpoint. |
| `IncludeSchemaHash` | `bool` | `true` | Whether to include the X-BifrostQL-Schema-Hash header on responses. Default: true. |

### `BifrostLinkOptions`

Namespace `BifrostQL.Server`. Limits on link requests: GraphQL requests the login gate lets through without sign-in because they may be link reads (`link-read`). Register your own instance before `AddBifrostQL` to tune it. Each client address gets `BifrostLinkOptions.PermitLimit` requests per `BifrostLinkOptions.Window`; the next answers 429 with `Retry-After`.

| Property | Type | Default | Description |
|---|---|---|---|
| `PermitLimit` | `int` | `60` | Link requests one client address may make per `BifrostLinkOptions.Window` (default 60). Zero or less turns the limit off, leaving it to the host. |
| `Window` | `TimeSpan` | `1 min` | The window the limit counts over (default one minute). |
| `MaxRootFields` | `int` | `4` | The most link lookups (root fields) one link request may hold (default 4). With the permit limit this bounds the values one address can try: by default 240 a minute. |

### `BifrostSavedObjectsOptions`

Namespace `BifrostQL.Server`. Options for the `/_saved-objects` CRUD endpoint. A parallel pipeline to the read-only app-metadata overlay (deliberately not merged — see AGENTS.md), sharing its camelCase-JSON conventions but adding write verbs.

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Whether the endpoint answers. `false` leaves the path to the rest of the pipeline. |
| `Path` | `string` | `/_saved-objects` | Base path for the endpoint. Default `/_saved-objects`. |
| `RequireAuth` | `bool?` | — | Overrides whether a caller must present an identity that projects to a non-empty Bifrost user context (otherwise 401). Null (the default) inherits the requirement from `MountAuthRequirement`: the endpoint `BifrostSavedObjectsOptions.GraphQlEndpoint` selects (required unless it sets `DisableAuth`), and required when no endpoint is registered. |
| `MaxRequestBodyBytes` | `int` | `524288` | Largest PUT body read, in received bytes (default 512 KiB: twice the 256 KB definition cap, leaving room for the envelope). A larger body is refused with 413 before it is buffered, so the definition cap is not the first bound a request meets. |
| `GraphQlEndpoint` | `string?` | — | The registered GraphQL endpoint path whose model names the tenant claim (`tenant-context-key`) the owner partition is keyed by, and whose auth requirement the mount inherits. Null selects the single registered endpoint. With several registered and none named, or a path no endpoint is registered under, `UseBifrostSavedObjects` refuses to mount rather than guess. |

### `BifrostSchemaReloadEndpointOptions`

Namespace `BifrostQL.Server.SchemaReload`. Options for the `POST /_schema-reload` trigger.

| Property | Type | Default | Description |
|---|---|---|---|
| `Path` | `string` | `/_schema-reload` | The path the trigger answers on. Default `/_schema-reload`. |
| `GraphQlEndpoint` | `string?` | — | The registered GraphQL endpoint path this trigger reloads, and whose `policy-admin-role` gates it. Null selects the single registered endpoint. With several registered, mount the trigger once per endpoint, each at its own path. |

### `BifrostSchemaReloadOptions`

Namespace `BifrostQL.Server.SchemaReload`. Tuning for schema reloads and the PostgreSQL reload channel listener.

| Property | Type | Default | Description |
|---|---|---|---|
| `MinInterval` | `TimeSpan` | `2 s` | Least time between the starts of two reloads of one endpoint (default 2 seconds), so a burst of notifications cannot keep the host rebuilding. A request that arrives sooner waits for the interval, coalesced with every other request made meanwhile. |
| `ReconnectInitialDelay` | `TimeSpan` | `1 s` | First wait before the channel listener reconnects after a lost connection (default 1 second). Doubles per failed attempt. |
| `ReconnectMaxDelay` | `TimeSpan` | `1 min` | Longest wait between the channel listener's reconnect attempts (default 1 minute). |
| `ListenerKeepAlive` | `TimeSpan` | `30 s` | Longest silence before the channel listener probes its connection (default 30 seconds). |

### `BifrostSpaOptions`

Namespace `BifrostQL.Server`. Configuration for `SpaHostingExtensions.UseBifrostSpa`. Controls where SPA assets are served from and which request paths are excluded from the `index.html` route fallback.

| Property | Type | Default | Description |
|---|---|---|---|
| `AssetDirectory` | `string?` | — | Directory containing the built SPA assets (the folder holding `index.html`). When null or empty, the host's default web root (`wwwroot`) is used. |
| `ExcludedPathPrefixes` | `IReadOnlyCollection<string>` | `/graphql, /api, /health, /hooks` | Path prefixes that bypass the SPA `index.html` fallback so that GraphQL, the GraphQL playground, health checks, and API routes are not shadowed. Defaults to `/graphql`, `/api`, `/health`, and `/hooks` (inbound hooks). |

### `FeedEndpointOptions`

Namespace `BifrostQL.Server.Feeds`. Mounting configuration for the opt-in feed HTTP endpoint: which branch it listens on and which registered GraphQL endpoint's cached model/connection its reads resolve against. The feed's presentation + bounds live on the separate `Feeds.FeedOptions` the host supplies to `BifrostFeedExtensions.AddBifrostFeeds`.

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Whether the feed endpoint is mounted. Set true by `AddBifrostFeeds`; default false (opt-in). |
| `RoutePrefix` | `string` | `/feeds` | The path branch the endpoint listens under. Default: `/feeds`. |
| `Endpoint` | `string?` | — | The registered GraphQL endpoint whose cached model/connection feed reads execute against. Null selects the single registered endpoint; with multiple endpoints it selects one and an unknown path fails fast (never a silent fallback to another database). |

### `FeedOptions`

Namespace `BifrostQL.Server.Feeds`. Server-side configuration for a syndication feed surface. The presentation fields (`FeedOptions.Title`/`FeedOptions.Link`/`FeedOptions.Description`) are operator-supplied channel/feed metadata — never row data — so they are trusted text the writers still escape. The bounds (`FeedOptions.MaxItems`/`FeedOptions.DefaultItems`) are the server-side ceiling and fallback a caller's requested `limit` is clamped to, so an unbounded or oversized request can never widen the page (.claude/rules/protocol-adapter-security.md — an adapter's declared bound is the only limit it may set).

| Property | Type | Default | Description |
|---|---|---|---|
| `MaxItems` | `int` | `50` | The server-side maximum number of items any single feed request may return. |
| `DefaultItems` | `int` | `20` | The page size used when a caller supplies no `limit`. Clamped to `FeedOptions.MaxItems`. |
| `Title` | `string` | — | The channel/feed title (RSS `<title>`, Atom `<title>`). |
| `Link` | `string` | — | Required public web address of your site, such as `https://shop.example.com/`. It appears as the site link in RSS and Atom feeds and forms the base of each feed's own address. Use the public address readers open, not an internal one. |
| `Author` | `string` | — | The operator-supplied feed-level author name. RFC 4287 §4.1.1 makes an Atom feed invalid without a feed- or entry-level author, so this is required and flows to the Atom `<author><name>`. Trusted operator text — the writer still escapes it. |
| `Description` | `string?` | — | The channel description (RSS requires it; Atom has no equivalent required field). |

### `GrpcWireOptions`

Namespace `BifrostQL.Server.Grpc`. Settings for the gRPC front door, which stays off until the host calls `AddBifrostGrpc`. Every call requires a valid bearer token or is rejected with `UNAUTHENTICATED`, and no setting allows anonymous calls. Invalid settings stop the server from starting.

| Property | Type | Default | Description |
|---|---|---|---|
| `Port` | `int` | `5090` | The TCP port the dedicated HTTP/2 listener binds. A value outside 1..65535 is a startup configuration error (fail-fast). A bind failure on this port aborts host startup — the adapter never comes up half-bound. |
| `Endpoint` | `string?` | — | The registered GraphQL endpoint path whose cached DbModel/schema/connection the gRPC reads execute against. Null selects the single registered endpoint; with several registered it is required and an unknown path fails fast (no silent fallback). |
| `BindAddress` | `IPAddress` | `127.0.0.1` | The IP address this listener binds to. Defaults to loopback (127.0.0.1) : the adapter is reachable only from the host until an operator deliberately widens it. |
| `MaxConcurrentConnections` | `int` | `100` | Maximum number of concurrent connections the HTTP/2 listener accepts. Kestrel's default is UNLIMITED, so the gRPC front door had no bound on sockets, threads or memory an unauthenticated peer could consume — the pgwire/RESP listeners cap this and gRPC did not. Enforced by per-listener admission middleware: the slot is reserved at ACCEPT — before any HTTP/2 frame and before the TLS handshake — and refused connections are aborted with no Bifrost work done. Deliberately NOT `KestrelServerOptions.Limits.MaxConcurrentConnections`: that limit is process-global and would silently throttle the host's own HTTP listeners too. Default 100, matching the other adapters. |
| `RequireTls` | `bool` | `false` | When true the listener must be configured for TLS: `GrpcWireOptions.TlsCertificatePath` must resolve to a readable certificate file, or startup aborts. gRPC over cleartext (h2c) is the default for local/in-proxy deployments; production should terminate TLS. |
| `TlsCertificatePath` | `string?` | — | Path to the PKCS#12 (`.pfx`) certificate the listener serves when `GrpcWireOptions.RequireTls` is set. The file must contain the private key — a certificate-only file cannot terminate TLS and aborts startup. |
| `TlsCertificatePassword` | `string?` | — | The password protecting `GrpcWireOptions.TlsCertificatePath`, or null for an unprotected file. A wrong password is a startup abort, never a silent fall back to cleartext. |
| `MaxStreamRows` | `int` | `10000` | The hard upper bound on rows a server-streaming List may emit. A streaming read can never emit unbounded rows: the read intent's Limit is clamped to this value, so a hostile or accidental full-table stream is bounded by config (protocol-adapter-security invariant 6). Must be positive. |
| `ListPageSize` | `int` | `1000` | The page size a unary List returns. Clamped to `GrpcWireOptions.MaxStreamRows`. Must be positive. |
| `PageTokenSecret` | `string?` | — | The secret keying the HMAC on List page tokens. A configured secret keeps continuation tokens valid across restarts and across a horizontally-scaled fleet; absent one, a per-instance random key is generated (integrity-protected but not portable across restarts/instances) and the trade-off is logged, never silent. The token is position-only, so the MAC is a tamper/replay guard — the live read pipeline, not the token, is the authorization boundary (criterion 3). |
| `PageTokenTtl` | `TimeSpan` | `15 min` | How long a List page token stays valid before it fails closed exactly like a forged one. |
| `EnableWrites` | `bool` | `false` | The GLOBAL opt-in for the gRPC write surface — Insert/Update/Delete RPCs. OFF by default (a read-only front door): the whole mutation surface is absent from dynamic dispatch and from reflection, so with writes disabled no mutation intent is ever built and the RPCs cannot even be probed for behavior (fail-closed by construction — protocol-adapter-security invariant 7). Turning it on exposes the mutation RPCs ONLY for tables that also carry the per-table `grpc-write: enabled` allow-list metadata, and logs a startup WARNING (a posture change worth surfacing). Enabling it never widens what a single call may write: every write still routes through the full `TableMutationPipeline` under the caller's identity, so tenant/policy scope is enforced structurally. |
| `Manifest` | `GrpcFieldNumberManifest` | (object) | The field-number manifest pinning each column's wire number (gRPC Schema Contract ADR). Defaults to an empty manifest, which allocates deterministic numbers from the live schema. A checked-in manifest keeps numbers stable across schema drift. The full model is reconciled against this once at startup so dynamic dispatch and identity-filtered reflection agree on every field number. |

### `LdapWireOptions`

Namespace `BifrostQL.Server.Ldap`. Configuration for the LDAPv3 protocol front door. The front door is opt-in — it exists only when a host calls `AddBifrostLdap`. It serves simple bind, search, StartTLS/LDAPS, Unbind and Abandon; SASL and every write verb are non-goals, answered with `unwillingToPerform` rather than left to hang.

| Property | Type | Default | Description |
|---|---|---|---|
| `Port` | `int` | `389` | TCP port the front door listens on. Default 389 (the LDAP port). |
| `BindAddress` | `IPAddress` | `127.0.0.1` | Address the front door binds. Default `IPAddress.Loopback`: an undeclared exposure posture IS loopback, so merely registering this database front door never publishes it to every network the host sits on. Widening it (loopback -> LAN -> public) is an operator decision that has to be written down here. See AGENTS.md "Listener exposure posture". |
| `MaxMessageLength` | `int` | `1048576` | Hard cap on the byte length of a single LDAPMessage, applied on the UNAUTHENTICATED path. A definite-length prefix beyond this is refused with a protocol error BEFORE the body buffer is allocated, so a hostile length prefix cannot force a giant allocation. Default 1 MiB. |
| `MaxNestingDepth` | `int` | `32` | Hard cap on how deeply a search filter may nest (`and`/`or`/`not`). The filter decoder consumes one physical stack frame per level and, because the whole message is already buffered, the recursion is synchronous — an unguarded decoder would grow the stack without bound on a deeply-nested filter until an uncatchable `StackOverflowException` tore down the whole host process. The decoder refuses to descend past this cap, raising a clean protocol error instead. Default 32: real filters nest only a handful deep, so 32 is generous headroom while a chain that deep is hostile. |
| `MaxFilterComponents` | `int` | `1024` | Hard cap on the total number of filter nodes in one SearchRequest, bounding CPU / list growth within an already size-capped message. Default 1024. |
| `MaxSearchAttributes` | `int` | `1024` | Hard cap on the number of attributes a single SearchRequest may request. Default 1024. |
| `MaxConnections` | `int` | `100` | Maximum number of concurrent connections across the whole front door — BOTH the cleartext and LDAPS listeners, so opening the second port does not double the ceiling. The N+1th connection is refused cleanly and closed — never left to crash or hang — enforced lock-free by `Server.LdapConnectionLimiter`. Default 100, matching the pgwire and RESP listeners: these caps bound what an unauthenticated peer can make the host hold, so they are set per front door, not per protocol's taste. |
| `IdleTimeout` | `TimeSpan` | `5 min` | How long a connection may sit idle (no complete message received) before it is closed. Bounds a peer that opens a socket and stalls, holding a connection slot indefinitely. Default 5 minutes. |
| `WriteTimeout` | `TimeSpan` | `1 min` | Longest a single response write or flush may stall on a peer that is not reading. Without it a client could send searches and never read the entries: the server's flush waits on a full transport window and holds the connection slot past both `LdapWireOptions.AuthenticationTimeout` and `LdapWireOptions.IdleTimeout`. Before a credentialed bind the write is ALSO cut at the remaining pre-auth budget. A stall bound, not a response budget: a search result that keeps draining keeps going. Must be positive. Default 1 minute. |
| `Endpoint` | `string?` | — | Registered BifrostQL endpoint path whose directory model this front door serves. Null selects the single registered endpoint. |
| `MaxSearchResults` | `int` | `1000` | Hard ceiling on the entries ONE search may return, applied whatever the client asked for. A client's own `sizeLimit` can only narrow this, never raise it, so an authenticated peer cannot turn a single request into an unbounded read. A search that reaches the ceiling answers `sizeLimitExceeded` with the entries found so far. Default 1000. |
| `MaxPageSize` | `int` | `500` | Largest page a client may request through the paged-results control. A larger request is silently narrowed to this — narrowing a page size costs the client only another round trip, whereas honouring it would let the control bypass `LdapWireOptions.MaxSearchResults`. Default 500. |
| `SearchBatchSize` | `int` | `200` | Rows fetched from the query pipeline per round trip while filling a page. The filter pushdown is a sound OVER-approximation, so some fetched rows are dropped by the exact evaluation and a page may need more than one batch. Default 200. |
| `MaxSearchDuration` | `TimeSpan` | `30 s` | Wall-clock ceiling on ONE search, whatever the client's `timeLimit` asked for. A client can only narrow it. A search that runs out of time answers `timeLimitExceeded` rather than holding the connection. Default 30 seconds. |
| `MaxMembersPerEntry` | `int` | `1000` | Hard cap on the member DNs resolved for ONE group entry. Group membership is a fan-out: without a bound, a single search over a large group table multiplies into an arbitrarily large read. A group with more members than this returns `adminLimitExceeded` for the search rather than a silently truncated member list — a truncated list would misreport who is in the group. Default 1000. |
| `MaxMembershipValuesPerSearch` | `int` | `10000` | Hard cap on the `member` and `memberOf` values ONE search request resolves, summed over every entry, both attributes and every group family. The per-entry bound alone still lets a page of `LdapWireOptions.MaxSearchResults` groups resolve `MaxSearchResults × MaxMembersPerEntry` values. Each membership read is limited to what is left of this total before its rows are consumed; a search that would exceed it returns `adminLimitExceeded` rather than a silently truncated member list. Default 10000. Must be at least 1. |
| `MemberOfEnabled` | `bool` | `false` | Whether an entry publishes the reverse `memberOf` attribute. Off by default: it costs an extra bounded query per search and most clients do not read it. |
| `PagedResultsCookieSecret` | `string?` | — | Secret keying the HMAC over paged-results cookies. Leaving it unset generates a random per-process key, which is safe but invalidates outstanding cookies whenever the process restarts or across instances behind a load balancer — set it explicitly for either. |
| `PagedResultsCookieTtl` | `TimeSpan` | `10 min` | How long a paged-results cookie stays valid. A stale cookie is refused exactly like a forged one, so the window bounds how long a leaked cookie is worth anything. Default 10 minutes. |
| `AnonymousBindEnabled` | `bool` | `false` | Whether an anonymous bind (zero-length DN + zero-length password) is admitted. Default FALSE (fail-closed): an anonymous bind is refused with invalidCredentials unless a deployment explicitly opts in. When enabled, an admitted anonymous session may read only the RootDSE / subschema until a later policy explicitly grants data search (criterion 4). |
| `MaxPasswordLength` | `int` | `4096` | Hard cap on the byte length of a presented simple-bind password. A password beyond this is refused BEFORE it reaches the adaptive password hasher, so an oversized password cannot be weaponized as a hash-DoS (criterion 3). Default 4096 bytes — far above any real password, yet a bound. |
| `MaxBindAttemptsPerSource` | `int` | `100` | Failed binds admitted from one address within `LdapWireOptions.BindRateLimitWindow`, over all accounts, before further binds from it are refused. A successful bind does not count, nor does one the credential store gave no answer for; one still being verified does until it ends. Default 100. Counted this way in versions after NuGet `0.4.1326`. |
| `MaxBindAttemptsPerAccount` | `int` | `10` | Failed binds admitted from one address to one bind DN within `LdapWireOptions.BindRateLimitWindow` before that address's further binds to that DN are refused. Other addresses keep their own count. A successful bind does not count. Default 10. Counted this way in versions after NuGet `0.4.1326`. |
| `MaxBindAttemptsPerAccountAcrossSources` | `int` | `100` | Failed binds admitted to one bind DN from all addresses together within `LdapWireOptions.BindRateLimitWindow` before binds to that DN are refused. An address that signed in to the DN in the last 24 hours is not refused by this limit. That is remembered in memory, so after a restart an address has to sign in once more. Default 100. In versions after NuGet `0.4.1326`. |
| `BindRateLimitWindow` | `TimeSpan` | `1 min` | The fixed window over which the three bind limits are counted. Default 1 minute. |
| `AuthenticationTimeout` | `TimeSpan` | `30 s` | Pre-auth deadline: how long a connection may stay UNAUTHENTICATED before it is closed. The admission slot is taken at accept, so a peer that never authenticates would otherwise hold it for the whole `LdapWireOptions.IdleTimeout` window while failing binds keep the connection non-idle — an unauthenticated slot-exhaustion vector the idle timeout does not cover. Once a CREDENTIALED bind succeeds the session is bounded by `LdapWireOptions.IdleTimeout` instead. The deadline is fixed at accept: an ANONYMOUS bind neither retires nor re-arms it (anonymous binds are not rate limited, so a per-bind window could be renewed forever), so a credential-less peer holds a slot no longer than one that never bound. Default 30 seconds, matching the pgwire handshake and RESP authentication deadlines. |
| `AllowInsecureSimpleBind` | `bool` | `false` | DEVELOPMENT ONLY. When true, a credentialed simple bind is admitted on a CLEARTEXT connection — the presented password crosses the wire in the clear, readable by anything on the path. Default FALSE: without LDAPS or a completed StartTLS, a credentialed bind is refused with `confidentialityRequired` before the credential is read. |
| `ServerCertificate` | `X509Certificate2?` | — | The server certificate presented on the LDAPS listener and by a StartTLS upgrade. One certificate serves both surfaces so they cannot diverge. Takes precedence over `LdapWireOptions.TlsCertificatePath`; leaving both unset means a cleartext-only front door, where StartTLS is answered `unavailable` and every credentialed bind is refused. |
| `TlsCertificatePath` | `string?` | — | Path to a PKCS#12 (.pfx) file holding the server certificate AND its private key, used when `LdapWireOptions.ServerCertificate` is not supplied. A path that cannot be loaded aborts startup — it is never treated as "no certificate configured", because that would silently downgrade a listener the operator meant to be confidential. |
| `TlsCertificatePassword` | `string?` | — | Password for `LdapWireOptions.TlsCertificatePath`, when the file is protected. |
| `LdapsPort` | `int?` | — | TCP port for the implicit-TLS (LDAPS) listener, conventionally 636. Null (the default) means no LDAPS listener: the front door serves the cleartext port only, where StartTLS is the route to confidentiality. Setting it REQUIRES a configured certificate — an LDAPS port with nothing to present is a startup failure, not a cleartext port. It binds the same `LdapWireOptions.BindAddress` as the cleartext listener, so both share one declared posture. |
| `TlsHandshakeTimeout` | `TimeSpan` | `30 s` | Deadline for a TLS handshake to complete, on the LDAPS listener and on a StartTLS upgrade. The admission slot is already held when the handshake starts, so a peer that stalls mid-handshake would otherwise hold it for the whole idle window. Default 30 seconds, matching `LdapWireOptions.AuthenticationTimeout`. |

### `LocalAuthOptions`

Namespace `BifrostQL.Server.Auth`. Configuration for local DB-backed user login. The app-user table lives in the same database BifrostQL already serves (resolved through the shared `Model.IDbConnFactory`); column and table names are configurable so a deployment can point local auth at whatever schema its app-user rows use. Database credentials are reached only through the server-side connection factory and are never exposed to the client.

| Property | Type | Default | Description |
|---|---|---|---|
| `UserTable` | `string` | `app_users` | Table holding app-user rows. Defaults to `app_users`. No endpoint or profile serves a table of this name until a base metadata rule names it, without a wildcard, and sets `visibility: visible` (`dbo.app_users { visibility: visible; policy-actions: read }`). Versions up to NuGet `0.4.1326` serve it unless a `visibility: hidden` rule hides it. |
| `LoginColumn` | `string` | `email` | Column matched against the submitted login name. Defaults to `email`. |
| `IdColumn` | `string` | `id` | Stable user identifier column. Defaults to `id`. |
| `PasswordHashColumn` | `string` | `password_hash` | Column holding the hashed password. Defaults to `password_hash`. Never served after NuGet `0.4.1326`: no metadata rule makes it readable or writable through an endpoint, and a served table with a computed column over it, `search` on it, or `deferrable` is refused when the model loads. |
| `DisplayNameColumn` | `string` | `display_name` | Optional display-name column. Defaults to `display_name`. |
| `TenantColumn` | `string` | `tenant_id` | Optional tenant identifier column. Defaults to `tenant_id`. |
| `RolesColumn` | `string` | `roles` | Optional column holding a delimited role list (e.g. `admin,editor`). Defaults to `roles`. When the table is served, only a caller a `write-requires` rule on this column names, or the model's `policy-admin-role`, may write it. |
| `MemberTable` | `string?` | — | Optional table holding member-profile rows, used to enrich the login identity with a `household_id` claim. Member-claim enrichment is opt-in: it runs only when `LocalAuthOptions.MemberTable`, `LocalAuthOptions.MemberUserIdColumn`, and `LocalAuthOptions.MemberHouseholdColumn` are all set. Null by default. |
| `MemberUserIdColumn` | `string?` | — | Column on `LocalAuthOptions.MemberTable` holding the FK back to the app-user id (`LocalAuthOptions.IdColumn`). Used to resolve the caller's member row during login. Null by default. |
| `MemberHouseholdColumn` | `string?` | — | Column on `LocalAuthOptions.MemberTable` holding the household identifier. When the resolved member row carries a non-null value, it is surfaced as the `household_id` provider claim so the households policy row-scope resolves for the caller. Null by default. |
| `LoginPath` | `string` | `/auth/login` | Login path for the local auth endpoint. Defaults to `/auth/login`. |
| `LogoutPath` | `string` | `/auth/logout` | Logout path for the local auth endpoint. Defaults to `/auth/logout`. |
| `SessionPath` | `string` | `/auth/session` | Read-session path for the local auth endpoint. Defaults to `/auth/session`. |
| `MaxLoginAttemptsPerSource` | `int` | `20` | Login attempts one client IP may make within `LocalAuthOptions.LoginAttemptWindow`, across every login it names, before the endpoint answers 429 without verifying. Every attempt counts (it is reserved before the password hash runs). Must be at least 1. Defaults to 20. |
| `MaxLoginAttemptsPerAccount` | `int` | `10` | Login attempts one login may receive within `LocalAuthOptions.LoginAttemptWindow`, from every source IP combined, before the endpoint answers 429 without verifying. Bounds guessing spread over many IPs; the cost is that a flood against one login also holds its owner out until the window rolls over. Must be at least 1. Defaults to 10. |
| `LoginAttemptWindow` | `TimeSpan` | `5 min` | Fixed window over which both login-attempt caps are counted. Defaults to 5 minutes. |
| `SessionLifetime` | `TimeSpan` | `8 h` | Absolute lifetime of a login session, counted from sign-in. Activity does not extend it. Defaults to 8 hours. |
| `SessionIdleTimeout` | `TimeSpan` | `15 min` | A session with no request for this long is revoked (PCI DSS 8.2.8 asks for 15 minutes or less). Activity is recorded at most once per `min(1 minute, SessionIdleTimeout / 15)`, so a session can outlive the timeout by that much. Must be positive and no longer than `LocalAuthOptions.SessionLifetime`. Defaults to 15 minutes. |
| `SessionRevalidationInterval` | `TimeSpan` | `1 min` | How often an issued session re-reads its user row. A deleted or disabled user, a changed password, or a changed tenant, role list or household revokes every session of that user at the first request after this interval. `TimeSpan.Zero` re-reads on every request. Defaults to 1 minute. |
| `MaxConcurrentSessions` | `int?` | — | Most live sessions one user may hold. A sign-in past the cap revokes that user's oldest sessions. Null (the default) is no cap; otherwise at least 1. |
| `DisabledColumn` | `string?` | — | Optional column on `LocalAuthOptions.UserTable` marking an account disabled (NULL, false or 0 is enabled). A disabled account cannot sign in, and its live sessions are revoked at the next revalidation. Null (the default) reads no such column. |
| `AdminRole` | `string?` | — | Role that may call the session and lockout administration endpoints under `LocalAuthOptions.AdminPath`. Null (the default) maps no administration endpoint; `Auth.LocalAuthAdministration` stays available to host code either way. |
| `AdminPath` | `string` | `/auth/admin` | Base path of the administration endpoints. Defaults to `/auth/admin`. |
| `LockoutThreshold` | `int` | `10` | Consecutive failed logins against one account that lock it (PCI DSS 8.3.4 asks for at most 10). Counted per account across every source, beside and separate from the `LocalAuthOptions.MaxLoginAttemptsPerAccount` rate window. A success or an unlock resets it. Defaults to 10; at least 1. |
| `LockoutDuration` | `TimeSpan?` | `30 min` | How long a locked account stays locked (PCI DSS 8.3.4 asks for at least 30 minutes or until an administrator unlocks it). Null locks until `LocalAuthAdministration.UnlockAccountAsync`. Defaults to 30 minutes. |
| `PasswordChangePath` | `string` | `/auth/password` | Password-change path for the local auth endpoint. Defaults to `/auth/password`. |
| `MinPasswordLength` | `int` | `12` | Fewest characters (Unicode scalar values) a new password may have (PCI DSS 8.3.6 asks for 12). Applies to passwords set through `LocalAuthOptions.PasswordChangePath`. Defaults to 12. |
| `PasswordRequiresLetterAndDigit` | `bool` | `true` | A new password must contain at least one letter and one digit (PCI DSS 8.3.6). Defaults to true; set false where a length-only policy (NIST SP 800-63B) governs instead. |
| `MaxPasswordLength` | `int` | `256` | Most characters a new password may have. Defaults to 256; at least `LocalAuthOptions.MinPasswordLength`. |
| `PasswordHistoryCount` | `int` | `4` | A new password may not equal the current one or any of this many passwords before it (PCI DSS 8.3.7 asks for 4). The store keeps the current hash plus that many per user. 0 checks only the current password. Defaults to 4; at most 24. |
| `MaxPasswordAge` | `TimeSpan?` | — | Longest a password stays valid after it was set through `LocalAuthOptions.PasswordChangePath` (PCI DSS 8.3.9 rotation). A sign-in past it answers 403 `password_expired` and issues no session; the password-change endpoint still accepts it. An account whose password was never changed through the endpoint has no recorded change date and counts as expired. Null (the default) never expires a password. |
| `PasswordHashIterations` | `int` | `210000` | PBKDF2 iteration count for password hashes this host writes (ASP.NET Core Identity V3: PBKDF2-HMAC-SHA512, 128-bit salt, 256-bit subkey). A stored hash below the count still verifies and is rehashed at the configured count on the next successful login. Defaults to `LocalAuthOptions.DefaultPasswordHashIterations` (OWASP's figure for PBKDF2-HMAC-SHA512); must be at least `LocalAuthOptions.MinPasswordHashIterations`, the same figure, so configuration can only strengthen it. Tests that need cheap hashing pass their own `Identity.IPasswordHasher` to `Auth.LocalUserStore` instead. |
| `RequireMfa` | `bool` | `true` | Every local sign-in needs a second factor (PCI DSS 4.0 8.4.2, HIPAA 164.312(d)). An enrolled user's password answers `mfa-required` with a challenge ticket instead of a session; a user who has not enrolled gets an enrollment-only session (`mfa-enrollment-required`) that reaches nothing but `LocalAuthOptions.MfaPath``/enroll`, `/enroll/confirm` and logout. Needs `LocalAuthOptions.MfaKeyRef`. Defaults to true: set false to let users who have not enrolled sign in with a password alone (enrolled users still need their factor). |
| `RequireMfaForRoles` | `IList<string>` | empty | Roles whose members need a second factor when `LocalAuthOptions.RequireMfa` is false (for example only the administrators who reach the cardholder data environment). Needs `LocalAuthOptions.MfaKeyRef` when not empty. Empty by default. |
| `MfaKeyRef` | `string?` | — | Field-encryption key-ref (`provider:id`, e.g. `config:mfa`) whose data key encrypts TOTP secrets at rest. The host registers an `IRootKeyProvider` and a durable `IDataEncryptionKeyStore`; a missing one fails the host start. Null (the default) turns MFA off: no MFA endpoint is mapped, and a user who enrolled earlier cannot sign in until it is set again (403 `mfa_unavailable`), so removing it never skips a factor. |
| `MfaPath` | `string` | `/auth/mfa` | Base path of the MFA endpoints. Defaults to `/auth/mfa`. |
| `MfaIssuer` | `string` | `BifrostQL` | Issuer shown by authenticator apps (the `otpauth://` label and `issuer`). Defaults to `BifrostQL`. |
| `MfaTotpAlgorithm` | `LocalTotpAlgorithm` | `Sha1` | HMAC of new enrollments. Defaults to SHA-1, the only one every authenticator app reads. |
| `MfaTotpDigits` | `int` | `6` | Code length of new enrollments, 6 to 8. Defaults to 6. |
| `MfaTotpPeriodSeconds` | `int` | `30` | Time step of new enrollments in seconds, 15 to 300. Defaults to 30. |
| `MfaChallengeLifetime` | `TimeSpan` | `5 min` | How long a challenge ticket from a verified password stays usable. Defaults to 5 minutes; at most 15. |
| `MfaEnrollmentTimeout` | `TimeSpan` | `10 min` | How long an unconfirmed enrollment, and an enrollment-only session, lasts. Defaults to 10 minutes. |
| `MaxMfaChallengeAttempts` | `int` | `5` | Wrong codes one challenge ticket accepts before it is spent. Defaults to 5; at least 1. |
| `MaxMfaAttemptsPerSource` | `int` | `20` | Second-factor attempts (login step two, enrollment start, enrollment confirm, disable, regenerate) one client IP may make within `LocalAuthOptions.LoginAttemptWindow` before 429. Counted before the code is checked; each 429 is audited with reason `rate-limited`. Defaults to 20; at least 1. |
| `MaxMfaAttemptsPerAccount` | `int` | `10` | Second-factor attempts one account may receive within `LocalAuthOptions.LoginAttemptWindow`, from every source combined, before 429 (audited with reason `rate-limited`). Enrollment starts count too. Wrong codes also count toward `LocalAuthOptions.LockoutThreshold`. Defaults to 10; at least 1. |

### `McpAuthOptions`

Namespace `BifrostQL.Mcp`. Configuration for the `Mcp.BifrostMcpAdapter` auth surface. Register (optionally) alongside the adapter; when absent the adapter defaults to `McpAuthMode.FailClosed`.

| Property | Type | Default | Description |
|---|---|---|---|
| `Mode` | `McpAuthMode` | `FailClosed` | The auth mode. Defaults to `McpAuthMode.FailClosed` — the dangerous anonymous and bearer surfaces are OFF until a deployment explicitly opts in. |
| `EnableWrites` | `bool` | `false` | Whether the MCP write tools (`bifrost_insert`, `bifrost_update`, `bifrost_delete`) are exposed. Defaults to `false` — the dangerous write surface is OFF until a deployment explicitly opts in, mirroring the RESP `EnableWrites` posture. When disabled the write tools are never listed, so a disabled surface builds zero intent and cannot be probed; enabling it is a posture change the adapter logs as a startup warning. Writes route exclusively through `Resolvers.IMutationIntentExecutor` (the full mutation pipeline). |
| `BearerToken` | `string?` | — | The bearer token presented for the session (sourced by the host from its environment/ configuration; a stdio session has one caller). Used only in `McpAuthMode.Bearer` and only when `McpAuthOptions.CredentialSource` is not set. Null or empty presents no credential, so identity fails closed. |
| `CredentialSource` | `Func<string>?` | — | Per-transport credential-extraction seam. When set, this delegate — not `McpAuthOptions.BearerToken` — supplies the raw credential for the session/request in `McpAuthMode.Bearer`. It knows only WHERE the credential is read (a stdio process env var / initialize-handshake value, or an HTTP `Authorization: Bearer` header), never HOW identity is projected: the extracted credential still flows through the identical `McpAuthOptions.ValidateBearerToken` + `Server.IBifrostAuthContextFactory` projection, so swapping stdio for HTTP changes only the read step. Build one with `Mcp.McpCredentialSources`. A source that returns null (unset env var, missing header) presents no credential, so identity fails closed — never anonymous. |
| `ValidateBearerToken` | `Func<string, ClaimsPrincipal>?` | — | Validates a presented bearer token, returning the authenticated `Claims.ClaimsPrincipal` for a valid token or `null` for an invalid one. The host supplies its JWT handler here; the adapter never reads claims itself — it hands the whole principal to `Server.IBifrostAuthContextFactory` for projection. Null validator (or null token) yields no identity. |
| `CredentialStore` | `IMcpCredentialStore?` | — | Optional OIDC / token-exchange credential store. When set, the extracted credential (the upstream IdP token supplied by `McpAuthOptions.CredentialSource`) is handed to the store's `IMcpCredentialStore.ExchangeAsync` instead of `McpAuthOptions.ValidateBearerToken` — the store performs a token exchange and returns the candidate `Claims.ClaimsPrincipal`, which still flows through the identical `Server.IBifrostAuthContextFactory` projection. Like `Pgwire.IPgCredentialStore` it is OFF unless a deployment configures it: absent a store, the MCP front door attempts NO exchange and falls back to slice-A/B fail-closed behavior. A store that returns `null` (unknown/failed exchange) mints no identity — never an ambient/anonymous one. |
| `ToolPolicy` | `McpToolPolicyOptions` | (object) | Governs the exposed tool surface: the declared-tool-count budget guardrail and the optional per-identity role→tool allow-list. Defaults to the standard budget with no role gating (the full surface is visible). Applied by `BifrostMcpServerFactory.CreateServerOptions`. |
| `Endpoint` | `string?` | — | The registered GraphQL endpoint path whose cached model and connection the stdio `Mcp.BifrostMcpAdapter`'s tools run against; null selects the single registered endpoint. Checked when the host resolves the adapter: null on a multi-endpoint host, or a path no endpoint is registered under, aborts host startup. MCP over HTTP takes its endpoint as `BifrostMcpHttpExtensions.AddBifrostMcpHttp`'s `endpoint` argument and refuses an options object that sets this one. |
| `Profile` | `string?` | — | A registered profile every MCP tool call runs under: its metadata overlay (hidden tables and columns, read-only tables, row filters, policy) shapes what the schema tools describe and every read and write the tools run. MCP reads no client profile selection, so the caller cannot pick another one. A caller without the profile's `requireRole` is refused like a caller with no identity. Null (the default) runs the tools under the caller's projected context, which is the endpoint's base model unless the host's identity projection stamps a profile. |

### `McpToolBudgetOptions`

Namespace `BifrostQL.Mcp`. Guardrail thresholds on the size of the declared MCP tool surface. Both thresholds are options (never constants baked into the loader) so a deployment can tune them to its tolerance. The intent is to keep the tool surface small: a large, undifferentiated tool list degrades an agent's ability to pick the right tool, so the loader nudges toward consolidation (warn) and refuses an unbounded surface outright (hard cap).

| Property | Type | Default | Description |
|---|---|---|---|
| `WarnThreshold` | `int` | `12` | The declared-tool count above which the loader logs a consolidation warning. Default 12. A warning — not a failure: the surface still loads. |
| `HardCap` | `int` | `24` | The declared-tool count above which the loader FAILS to load (throws). Configurable; default 24. Must sit at or above `McpToolBudgetOptions.WarnThreshold` for the warn band to exist. |

### `McpToolPolicyOptions`

Namespace `BifrostQL.Mcp`. Governs the MCP tool surface: the `McpToolPolicyOptions.Budget` guardrail on how many tools may be declared, and the optional per-identity `McpToolPolicyOptions.RoleToolAllowList` that hides role-gated tools from callers who lack the role. Both are opt-in refinements — the default instance imposes the standard budget and gates nothing, so the full surface is visible.

| Property | Type | Default | Description |
|---|---|---|---|
| `Budget` | `McpToolBudgetOptions` | (object) | The declared-tool-count guardrail. Never null; defaults to the standard budget. |
| `RoleToolAllowList` | `IReadOnlyDictionary<string, IReadOnlyList<string>>` | empty | Optional per-identity tool filtering, keyed by role name → the tool names that role is allowed to see and call. A tool that appears in AT LEAST ONE role's list becomes role-gated : only identities holding one of the roles whose list names it may see or invoke it. A tool named by NO list stays ungated and visible to every authenticated identity (the guardrail never silently hides the default surface). Filtering is fail-closed: an identity with no matching role sees a list excluding every role-gated tool, and a direct call to a hidden tool is refused. Empty (the default) gates nothing. |

### `ODataOptions`

Namespace `BifrostQL.Server.OData`. Configuration for the opt-in OData v4 HTTP endpoint. Disabled by default; a host enables it explicitly via `BifrostSetupOptions.AddODataEndpoint` or `BifrostMultiDbOptions.AddODataEndpoint`, mirroring the opt-in posture of the other protocol adapters (S3, pgwire, RESP). Enabling it does not alter the existing GraphQL/binary routes — the adapter is mounted on its own branch at `ODataOptions.RoutePrefix`.

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Whether the OData endpoint is enabled. Default: false (opt-in). |
| `RoutePrefix` | `string` | `/odata` | Path prefix the endpoint listens under. Default: "/odata". |
| `Realm` | `string` | `BifrostQL` | The realm advertised in the `WWW-Authenticate` challenge emitted on a 401. Only a label for interactive Basic clients; carries no security weight. |
| `Endpoint` | `string?` | — | The registered GraphQL endpoint path (e.g. `/graphql`) whose cached model and connection every OData request runs against: the service and `$metadata` documents and every entity-set and `$expand` read. Null selects the single registered endpoint. Checked when the endpoint is mounted: null on a multi-endpoint host, or a path no endpoint is registered under, refuses to start. |
| `DefaultPageSize` | `int` | `100` | The page size applied to an entity-set read when the request supplies no `$top`. Every collection response is bounded so a caller can never pull an unbounded result set with a single request. Default: 100. |
| `MaxPageSize` | `int` | `1000` | The upper bound a requested `$top` is clamped to. A caller asking for more rows than this receives at most this many — the server-side ceiling on a single read. Default: 1000. |
| `ContinuationTokenSecret` | `string?` | — | The HMAC key the opaque server-driven-paging continuation token (`$skiptoken`) is signed with. A configured secret keeps continuation tokens valid across restarts and across a horizontally-scaled fleet; without one a per-instance random key is generated (a startup warning is logged) — tokens then resolve only within this process's lifetime. The token carries position only; the key is the tamper/replay guard, never the authorization boundary (tenant/policy scope is re-applied per request by the pipeline). |
| `ContinuationTokenTtl` | `TimeSpan` | `15 min` | How long a continuation token stays valid after it is minted. An expired token fails closed as a clean OData 400, exactly like a tampered one, so a stale nextLink can never silently serve a wrong page. Default: 15 minutes. |
| `PublicServiceRoot` | `string?` | — | The absolute service root advertised in `@odata.context` pointers and paging nextLinks (e.g. `https://api.example.com/odata`). When null (default) the root is derived from the request's own Scheme/Host/PathBase — which reflects the CLIENT-supplied Host header into every emitted URL. Behind a reverse proxy, or on any deployment that does not enforce host filtering, set this explicitly so a forged Host header cannot steer OData clients that follow the emitted links (host-header injection / link poisoning). Trailing slash is ignored. |
| `MaxExpandFanout` | `int` | `1000` | The upper bound on the number of related rows a single `$expand` navigation may return across the whole page. A request whose expansion would exceed this fails closed as a clean OData 400 rather than materializing an unbounded fan-out — the row-count ceiling on one level of expansion (.claude/rules/protocol-adapter-security.md invariant 6). Default: 1000. |
| `MaxBasicAuthAttemptsPerSource` | `int` | `100` | Basic credential attempts one client IP may make per `ODataOptions.BasicAuthAttemptWindow`, across all usernames. An attempt over the cap is refused with 429 before the credential store is asked or any password hashing runs. Default: 100. |
| `MaxBasicAuthAttemptsPerAccount` | `int` | `100` | Basic credential attempts one username may receive per `ODataOptions.BasicAuthAttemptWindow`, across all clients, bounding a distributed guess at one login. Default: 100. |
| `BasicAuthAttemptWindow` | `TimeSpan` | `1 min` | The window both Basic attempt caps count over. Default: 1 minute. |
| `AllowCleartextBasicAuth` | `bool` | `false` | Development-only override: accept `Basic` credentials on a cleartext (non-HTTPS) request. Off by default. While off, a Basic request whose `HttpRequest.IsHttps` is false is refused with 403 `HttpsRequired` before the header is decoded, the attempt limiter is charged or the credential store is asked, so the refusal never varies by account. Turning it on logs a startup warning. Bearer requests are unaffected. |
| `BasicFromApiTokens` | `bool` | `false` | Accept Basic credentials `<email>:<API token>`, checked against the `ApiTokens` table, so a client that only speaks Basic (Excel, Power BI) connects with a personal token. The username must be the token's person's email. Needs an `ApiTokens` section; the attempt caps and the HTTPS rule apply as to any Basic credential. Default: false. |

### `PgWireOptions`

Namespace `BifrostQL.Server.Pgwire`.

| Property | Type | Default | Description |
|---|---|---|---|
| `Port` | `int` | `5432` | TCP port the front door listens on. Default 5432 (the PostgreSQL port). |
| `BindAddress` | `IPAddress` | `127.0.0.1` | The IP address this listener binds to. Defaults to loopback (127.0.0.1) : the adapter is reachable only from the host until an operator deliberately widens it. |
| `AuthMethod` | `PgAuthMethod` | `ScramSha256` | Which authentication challenge to issue. SCRAM-SHA-256 by default. |
| `ScramIterations` | `int` | `4096` | The PBKDF2 iteration count of every verifier in the credential store. A login whose verifier has another count is refused with `invalid_password`, and the log names it. Set it when the store derives with a count of its own. Must be at least 1. Default 4096, the default of `PgScramVerifier.Derive`. In versions after NuGet `0.4.1326`. |
| `ScramSaltLength` | `int` | `16` | The salt length, in bytes, of every verifier in the credential store. A login whose salt has another length is refused with `invalid_password`, and the log names it. From 1 to 1024. Default 16, the default of `PgScramVerifier.Derive`. In versions after NuGet `0.4.1326`. |
| `DecoySaltSecret` | `string?` | — | Secret the SCRAM salt answered for an unknown login name is derived from. Set the same long random value on every instance: a name then gets the same salt from each of them and after a restart, as a stored login does. Unset, each instance derives it from a random key it makes at start, and a warning at start says so. Default null. In versions after NuGet `0.4.1326`. |
| `AllowCleartextPasswordWithoutTls` | `bool` | `false` | Development-only override that permits the `PgAuthMethod.Cleartext` password exchange over a NON-TLS connection. Default OFF: a cleartext password is only ever invited and read once the session is confidential (an SslStream); a client that skips SSLRequest is refused BEFORE the password challenge, with a transport-only message that does not vary by account existence. Enabling this sends passwords in the clear and logs a startup warning. SCRAM is unaffected — it never puts the password on the wire. Ignored unless AuthMethod is Cleartext. |
| `MaxConnections` | `int` | `100` | Maximum number of client connections allowed at one time, defaulting to `100` and counted as soon as a client connects before TLS or sign-in. Any connection over the limit is rejected with `53300 too_many_connections` and closed. Because rejection happens before TLS starts, clients using TLS may report it as an SSL or TLS error. |
| `MaxPreparedStatements` | `int` | `200` | Maximum number of live NAMED prepared statements a single session may hold. Every named statement a client Parses is retained for the life of the connection, so without a cap ONE peer grows server memory without bound by Parsing fresh names. Exceeding it is a clean `54000 program_limit_exceeded` on the offending Parse (skip-until-Sync; the session survives and its existing statements still work), never a silent eviction of a statement the client still holds a name for. The unnamed statement is exempt — it always REPLACES, so it cannot accumulate. Default 200: real drivers cache a few dozen statements per connection at most. |
| `MaxPortals` | `int` | `200` | Maximum number of live NAMED portals a single session may hold, capped for the same reason as `PgWireOptions.MaxPreparedStatements` — and more sharply, because a portal also caches its MATERIALIZED result rows for row-limited Execute resume, so an uncapped portal map is bounded by result-set size, not by statement text. The unnamed portal is exempt (it always replaces). Default 200. |
| `MaxSessionStatementBytes` | `long` | `8388608` | Total bytes the NAMED prepared statements of one session may hold: each statement's SQL text, its cached parse and its parameter-type OIDs, estimated conservatively, so a short SQL text with a large parse (a long `IN` list) is charged what it keeps. A Parse that would cross the budget is refused with `54000` and the session survives. The unnamed statement always replaces and is exempt. Default 8 MiB. |
| `MaxSessionPortalBytes` | `long` | `33554432` | Total bytes the open portals of one session may hold: each portal's received Bind parameter bytes and what the statement it pins holds (text, cached parse, OIDs), the translated plan a portal keeps once it is described or executed, the catalog rows a catalog-query portal keeps, and the encoded result rows suspended portals retain for row-limited Execute resume. Portals close at Sync (end of the implicit transaction) or Close('P'), so this bounds what one Sync batch can pin. A Bind that would cross it is refused with `54000`, as is a Describe or Execute whose plan, catalog rows or suspension would cross it (before any row is sent). Default 32 MiB. |
| `HandshakeTimeout` | `TimeSpan` | `30 s` | Deadline for a connection to get from accept to an authenticated, ready session. Applied to every read of the PRE-AUTH phase (SSLRequest/TLS handshake, StartupMessage, the password/SCRAM exchange), so an unauthenticated peer that opens a socket and then stalls — the cheapest possible slot-exhaustion attack, since the slot is reserved at accept — is dropped instead of holding its slot forever. Default 30 seconds. |
| `WriteTimeout` | `TimeSpan` | `1 min` | Deadline for each write of an AUTHENTICATED session to drain to the peer. Reads after ReadyForQuery have no deadline (an idle pooled connection is normal), but a peer that sends a query and then stops reading leaves the server's write blocked on a full receive window; without this bound it held its connection slot and result buffers forever. A write that does not complete in time closes the session and releases the slot. Must be positive. Default 60 seconds. |
| `MaxAuthAttemptsPerSource` | `int` | `100` | Failed authentication attempts (SCRAM or cleartext) admitted from one address (client IP) within `PgWireOptions.AuthRateLimitWindow`, over all login names, before further attempts from it are refused with `invalid_password`. A sign-in does not count, nor does an attempt the credential store gave no answer for; an attempt still in progress does until it ends, and so does one the client left before it sent a password. Default 100. Counted this way in versions after NuGet `0.4.1326`. |
| `MaxAuthAttemptsPerAccount` | `int` | `10` | Failed authentication attempts admitted from one address to one login name within `PgWireOptions.AuthRateLimitWindow` before that address's further attempts on that login are refused. Other addresses keep their own count. Login names that differ only in case share one count. A sign-in does not count. Default 10. Counted this way in versions after NuGet `0.4.1326`. |
| `MaxAuthAttemptsPerAccountAcrossSources` | `int` | `100` | Failed authentication attempts admitted to one login name from all addresses together within `PgWireOptions.AuthRateLimitWindow` before attempts on that login are refused. Login names that differ only in case share one count. An address that signed in to the login in the last 24 hours is not refused by this limit. That is remembered in memory, so after a restart an address has to sign in once more. Default 100. In versions after NuGet `0.4.1326`. |
| `AuthRateLimitWindow` | `TimeSpan` | `1 min` | The fixed window over which the three authentication limits are counted. Default 1 minute. |
| `ServerCertificate` | `X509Certificate2?` | — | The server certificate presented when a client issues SSLRequest. Required: the front door refuses to start without it rather than silently answering 'N' (no-TLS) to every client — credentials must never cross the wire in the clear by misconfiguration. TLS negotiation itself remains client-initiated per the protocol (a client that never sends SSLRequest is answered on the raw socket). |
| `Endpoint` | `string?` | — | Registered BifrostQL endpoint path (e.g. `/graphql`) whose model, schema and connection authenticated sessions execute against. Null selects the single registered endpoint. |

### `PrometheusCollectionOptions`

Namespace `BifrostQL.Server.Prometheus`. Bounds on a single Prometheus metric collection. `PrometheusCollectionOptions.QueryTimeout` caps how long the grouped-aggregate query may run before the collection is cancelled cleanly; the per-metric cardinality bound (maximum returned groups) comes from the metric's own slice-1 `metric-max-cardinality` contract, not from here.

| Property | Type | Default | Description |
|---|---|---|---|
| `QueryTimeout` | `TimeSpan` | `10 s` | Wall-clock cap on the aggregate query. A collection that exceeds it is cancelled and surfaces a `Prometheus.PrometheusCollectionTimeoutException` — never a partial or silently-dropped series. A non-positive value disables the timeout (caller-supplied cancellation still applies). |

### `PrometheusExpositionOptions`

Namespace `BifrostQL.Server.Prometheus`. Deployment bounds for the Prometheus `/metrics` exposition endpoint — the knobs that keep a scrape storm from hammering the database (protocol-adapter-security invariant 6). Distinct from `Prometheus.PrometheusScrapeSecurityOptions` (the credential gate + scoping authority) and `Prometheus.PrometheusCollectionOptions` (the per-query timeout).

| Property | Type | Default | Description |
|---|---|---|---|
| `RoutePath` | `string` | `/metrics` | The route the endpoint is mounted at. Prometheus convention is `/metrics`. |
| `Endpoint` | `string` | `/graphql` | The GraphQL endpoint path whose cached model backs the exported metrics. The exposition service resolves this model through `Resolvers.IQueryIntentExecutor`. |
| `CacheTtl` | `TimeSpan` | `10 s` | How long a successfully collected series stays fresh in the single-flight cache. Within the TTL, concurrent scrapes are served the cached series and collapse to ONE aggregate query per series (request coalescing) — a scrape storm cannot fan out to N queries. |
| `GlobalMaxCardinality` | `int?` | `1000` | The global backstop on the number of label-value series a single metric may emit, applied when the metric declares no per-metric `metric-max-cardinality`. Null disables the global backstop, which makes a labeled metric with no per-metric cap an UNBOUNDED configuration — rejected fail-fast (an operator-visible error self-metric, never an unbounded series set on the wire). |
| `MaxRequestBodyBytes` | `long` | `0` | Maximum request body the endpoint accepts. A Prometheus scrape is a body-less GET, so the default is 0 — any body over this cap is rejected (413) before collection, bounding an abusive-body request. |

### `PrometheusScrapeSecurityOptions`

Namespace `BifrostQL.Server.Prometheus`. The deployment SECURITY DECISION for the Prometheus business-metrics scrape surface. A Prometheus scrape carries no per-user identity, so exposing business metrics is made an EXPLICIT operator decision here rather than an ambient identity bypass: `PrometheusScrapeSecurityOptions.BusinessMetricsEnabled` defaults to `false` — nothing is exported until the operator opts in. `PrometheusScrapeSecurityOptions.ScrapeCredential` is the shared secret a scraper must present; enabling the surface requires BOTH the flag AND a configured credential (`PrometheusScrapeSecurityOptions.IsArmed`). `PrometheusScrapeSecurityOptions.ServiceIdentity` is the fixed service principal a tenant-scoped metric's aggregate runs under — projected through `Server.IBifrostAuthContextFactory`, the same identity seam every transport gate uses, so the tenant/soft-delete/policy transformers scope the aggregate to THAT identity. It is the scoping authority; there is no anonymous default.

| Property | Type | Default | Description |
|---|---|---|---|
| `BusinessMetricsEnabled` | `bool` | `false` | Master opt-in for the business-metrics surface. Defaults to `false`: business metrics are OFF by default and stay off until the operator both flips this AND configures a `PrometheusScrapeSecurityOptions.ScrapeCredential`. |
| `ScrapeCredential` | `string?` | — | The shared secret a scraper presents (compared in constant time by `Prometheus.PrometheusScrapeGate`). Null/empty means no credential is configured, which leaves the surface disarmed regardless of `PrometheusScrapeSecurityOptions.BusinessMetricsEnabled`. |
| `ServiceIdentity` | `ClaimsPrincipal?` | — | The fixed service principal a tenant-scoped metric's aggregate runs under. Projected through `Server.IBifrostAuthContextFactory` into the user context that scopes the aggregate. Null means no service identity is configured — a tenant-scoped metric then fails closed (excluded), never falling back to an anonymous/global aggregate. |

### `PrometheusServerOptions`

Namespace `BifrostQL.Server.Prometheus`. Aggregate configuration for the opt-in Prometheus `/metrics` front door, passed to `BifrostPrometheusExtensions.AddBifrostPrometheus`. It bundles the three existing slice option types so a host configures the whole surface in one place: `PrometheusServerOptions.Security` — the fail-closed credential gate + scoping authority (business metrics OFF by default; armed only when both enabled AND a credential are set). `PrometheusServerOptions.Exposition` — the route, backing GraphQL endpoint, single-flight cache TTL, cardinality backstop, and request bounds. `PrometheusServerOptions.Collection` — the per-metric aggregate query timeout.

| Property | Type | Default | Description |
|---|---|---|---|
| `Security` | `PrometheusScrapeSecurityOptions` | (object) | The scrape credential gate and the scope business metrics are read under. Off by default. |
| `Exposition` | `PrometheusExpositionOptions` | (object) | The route, backing GraphQL endpoint, response cache, series cap and request bounds. |
| `Collection` | `PrometheusCollectionOptions` | (object) | Per-metric aggregate query timeout. |

### `RespWireOptions`

Namespace `BifrostQL.Server.Resp`. Settings for the Redis front door, which requires sign-in before answering any command and uses `RespWireOptions.Endpoint` to pick the BifrostQL endpoint to run against. It answers `PING`, `HELLO`, `AUTH`, `SELECT`, and `INFO`, plus the read commands `GET`, `MGET`, `HGET`, `HMGET`, `HGETALL`, `EXISTS`, `TYPE`, and `SCAN`. When `RespWireOptions.EnableWrites` is enabled, it also answers `SET`, `MSET`, `HSET`, `HMSET`, and `DEL`.

| Property | Type | Default | Description |
|---|---|---|---|
| `Port` | `int` | `6379` | TCP port the front door listens on. Default 6379 (the Redis port). |
| `BindAddress` | `IPAddress` | `127.0.0.1` | The IP address this listener binds to. Defaults to loopback (127.0.0.1) : the adapter is reachable only from the host until an operator deliberately widens it. |
| `RequireAuthentication` | `bool` | `true` | When `true` (the default), a connection must complete `AUTH` (or inline `HELLO … AUTH`) before any command that needs an identity runs; until then those commands are refused with `NOAUTH`. There is no anonymous mode unless a deployment explicitly sets this `false` — the front door never establishes a session with a subject-less/anonymous identity while authentication is required. |
| `MaxBulkLength` | `int` | `1048576` | Hard cap on the byte length of any single bulk/verbatim string and on the length of any inline line, applied on the UNAUTHENTICATED path (DoS guard). A hostile length prefix beyond this is refused with a protocol error, never allocated — mirrors the pgwire `MaxMessageLength` guard. Default 1 MiB; per-command larger limits for data writes arrive with the data slices. |
| `MaxFrameLength` | `int` | `1048576` | Hard cap on the TOTAL byte length of one top-level frame — every byte the decoder consumes between the frame's first marker and its last terminator, elements of a nested aggregate included. Applied on the UNAUTHENTICATED path (DoS guard). |
| `MaxPreAuthFrameLength` | `int` | `4096` | Hard cap on the total byte length of one frame from a session that has not authenticated, on a front door that requires authentication. Before AUTH the only useful commands are AUTH, HELLO, PING, QUIT and RESET, so such a frame must also be a flat array of at most seven bulk strings (`HELLO 3 AUTH user pass SETNAME name`). Without this, any peer that can reach the port could make the server buffer a `RespWireOptions.MaxFrameLength`-sized frame per connection before proving who it is. |
| `MaxAggregateElements` | `int` | `1048576` | Hard cap on the declared element count of any array/set/push/map, applied on the UNAUTHENTICATED path (DoS guard) so a huge multibulk count cannot pre-allocate an unbounded array. Default 1,048,576. |
| `MaxNestingDepth` | `int` | `32` | Hard cap on how deeply aggregates (array/set/push/map) may nest, applied on the UNAUTHENTICATED path (DoS guard). The recursive decoder consumes one physical stack frame per nesting level, and because buffered socket bytes let the reads complete synchronously, an unauthenticated peer sending a few KB of repeated aggregate headers (e.g. `*1\r\n`×N) would otherwise grow the stack without bound until an uncatchable `StackOverflowException` tears down the whole host process. The decoder refuses to descend past this cap, raising a clean protocol error the connection loop handles instead. Default 32: real RESP3 traffic (push → array of maps, HELLO reply maps, nested command arrays) nests only a handful deep, so 32 is generous headroom while a chain that deep is unambiguously hostile. |
| `MaxConnections` | `int` | `100` | Maximum number of concurrent connections the front door admits. The slot is reserved at ACCEPT — before the codec reads a byte and before AUTH — so an unauthenticated peer can never force work outside the cap; the N+1th connection is refused with a clean `-ERR` and closed. Without this, an uncapped listener let any peer exhaust sockets, threads and memory with no credentials at all. Default 100, matching pgwire. |
| `AuthenticationTimeout` | `TimeSpan` | `30 s` | Deadline for a connection to complete AUTH. An unauthenticated peer that opens a socket and then stalls holds its admission slot indefinitely, which — now that the slot is taken at accept — is a complete denial of service needing no credentials and no bytes. Expiry closes the connection and releases the slot. Does NOT apply once authenticated: an idle AUTHENTICATED connection is a normal pooled client, and Redis clients pool aggressively. Default 30 seconds, matching pgwire's handshake deadline. |
| `PasswordHashIterations` | `int` | `100000` | The PBKDF2 iteration count of every password hash in the credential store. A login whose hash has another count is refused with `WRONGPASS`, and the log names it. Set it when the store hashes with a count of its own. Must be at least 1. Default 100000, the default of `Identity.PasswordHasher`. In versions after NuGet `0.4.1326`. |
| `PasswordHashAlgorithm` | `KeyDerivationPrf` | `HMACSHA512` | The PBKDF2 algorithm of every password hash in the credential store. A login whose hash has another is refused with `WRONGPASS`, and the log names it. Default `HMACSHA512`, the algorithm of `Identity.PasswordHasher` since .NET 7; earlier versions made `HMACSHA256` hashes with 10000 iterations. In versions after NuGet `0.4.1326`. |
| `MaxAuthAttemptsPerSource` | `int` | `100` | Failed authentication attempts admitted from one address within `RespWireOptions.AuthRateLimitWindow`, over all accounts, before further attempts from it are refused. A sign-in does not count, nor does an attempt the credential store gave no answer for; an attempt still being verified does until it ends. Default 100. Counted this way in versions after NuGet `0.4.1326`. |
| `MaxAuthAttemptsPerAccount` | `int` | `10` | Failed authentication attempts admitted from one address to one account name within `RespWireOptions.AuthRateLimitWindow` before that address's further attempts on that account are refused. Other addresses keep their own count. Login names that differ only in case share one count. A sign-in does not count. Default 10. Counted this way in versions after NuGet `0.4.1326`. |
| `MaxAuthAttemptsPerAccountAcrossSources` | `int` | `100` | Failed authentication attempts admitted to one account name from all addresses together within `RespWireOptions.AuthRateLimitWindow` before attempts on that account are refused. Login names that differ only in case share one count. An address that signed in to the account in the last 24 hours is not refused by this limit. That is remembered in memory, so after a restart an address has to sign in once more. Default 100. In versions after NuGet `0.4.1326`. |
| `AuthRateLimitWindow` | `TimeSpan` | `1 min` | The fixed window over which the three authentication limits are counted. Default 1 minute. |
| `IdleTimeout` | `TimeSpan` | `10 min` | Maximum time an AUTHENTICATED connection may sit with no command before it is closed. Bounds the resource an abandoned-but-open client holds; the client simply reconnects. Default 10 minutes — far above any real client's keepalive interval, so it reaps leaks rather than disturbing pooled connections. Set to `Timeout.InfiniteTimeSpan` to disable (deliberately possible, deliberately not the default). |
| `WriteTimeout` | `TimeSpan` | `1 min` | Longest a single reply write or flush may stall on a peer that is not reading. Without it a client could pipeline commands and never read the answers: the server's flush waits on a full transport window and holds the admission slot as long as the peer likes, past both `RespWireOptions.AuthenticationTimeout` and `RespWireOptions.IdleTimeout`. Before authentication the write is ALSO cut at the remaining pre-auth budget. A stall bound, not a reply budget: a reply that keeps draining keeps going. Must be positive and finite. Default 1 minute. |
| `ScanCursorSecret` | `string?` | — | Unused setting with no effect; remove it from your configuration. `SCAN` positions are stored on the server for each connection, so nothing needs to be signed. |
| `ScanCursorTtl` | `TimeSpan` | `10 min` | How long an issued SCAN cursor stays valid. An expired cursor is refused exactly like a forged one — the same outcome, so neither is distinguishable from the other. Default 10 minutes, comfortably above any real iteration. |
| `Endpoint` | `string?` | — | Registered BifrostQL endpoint path (e.g. `/graphql`) whose model, schema and connection authenticated sessions execute their data commands against. Null selects the single registered endpoint. Checked as the host resolves the adapter: null on a multi-endpoint host, or a path no endpoint is registered under, aborts host startup. |
| `EnableWrites` | `bool` | `false` | Master gate for the RESP WRITE surface (SET/MSET/HSET/HMSET/DEL). Off by default : until a deployment explicitly opts in by setting this `true`, every write command is refused with a clean `-ERR` and executes NOTHING — the front door exposes reads only. This is a fail-closed posture: a write path is the highest-risk surface, so it stays dark unless deliberately turned on. When enabled, writes route through `IMutationIntentExecutor` under the session identity, so the full mutation transformer chain (tenant scoping, audit actor, soft-delete, field-encryption-on-write, CDC/history hooks) applies and is unskippable. Enabling it is logged at startup as a notable posture change. |
| `ServerCertificate` | `X509Certificate2?` | — | The TLS certificate the listener presents. When set, Kestrel performs the TLS handshake on this listener BEFORE the connection handler sees any byte, and every connection is confidential: `AUTH` / `HELLO … AUTH` may read and compare the password. Null (the default) keeps the listener plain TCP. |
| `AllowCleartextAuth` | `bool` | `false` | Development-only override: accept `AUTH` credentials over a cleartext transport. Off by default — the credential-bearing handshake must never read, resolve or compare a password over plain TCP, so the transport gate refuses it (uniformly, never varying by account) unless TLS is configured via `RespWireOptions.ServerCertificate` or this override is explicitly set. Enabling it is logged as a warning at startup and is meant for loopback development behind a TLS-terminating proxy; it must be off for any real deployment. Never inferred from a missing certificate. |

### `S3Options`

Namespace `BifrostQL.Server.S3`. Configuration for the opt-in S3-compatible HTTP endpoint. Disabled by default; a host enables it explicitly via `BifrostSetupOptions.AddS3Endpoint` or `BifrostMultiDbOptions.AddS3Endpoint`, mirroring the opt-in posture of the other protocol adapters (pgwire, RESP).

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Whether the S3 endpoint is enabled. Default: false (opt-in). |
| `EnableWrites` | `bool` | `false` | Whether PutObject/DeleteObject are served. Default: false. A write surface over file objects is a dangerous opt-in capability, so it is fail-closed by construction: with this off every PUT/DELETE is a clean, authenticated 501 that builds no intent and cannot be probed for behaviour. Enabling it also enables the underlying `FileObjectSeamOptions.EnableWrites`, whose constructor logs the startup warning (see .claude/rules/protocol-adapter-security.md invariant 7). |
| `MaxMetadataBytes` | `int` | `2048` | Maximum total size, in bytes, of all `x-amz-meta-*` user metadata on a PutObject request (summed key + value lengths). S3's own limit is 2 KB. A request exceeding it is rejected before any storage write. |
| `PathPrefix` | `string` | `/s3` | Path prefix the endpoint listens under. Default: "/s3". |
| `Region` | `string` | `us-east-1` | The AWS region this deployment's SigV4 credential scope must match (e.g. "us-east-1"). Requests scoped to any other region are rejected. |
| `MaxClockSkew` | `TimeSpan` | `15 min` | Maximum allowed clock skew between a signed request's timestamp and server time, for both header (X-Amz-Date) and presigned (X-Amz-Date) authentication. AWS's own default window. |
| `MaxPresignedExpiry` | `TimeSpan` | `168 h` | Maximum expiry a presigned URL may declare via X-Amz-Expires. AWS's own cap is 7 days; requests declaring a longer expiry are rejected before the signature is even checked. |
| `MaxBodyBytes` | `long` | `67108864` | Maximum request body size accepted, enforced from Content-Length before any buffering. |
| `MaxHeaderBytes` | `int` | `16384` | Maximum total size of request headers, enforced before the body is read. |
| `MaxUrlLength` | `int` | `8192` | Maximum length of the raw request URL (path + query string). |
| `Endpoint` | `string?` | — | The registered GraphQL endpoint whose cached model/connection the list operations read against. Null selects the single registered endpoint. |
| `DefaultMaxKeys` | `int` | `1000` | Default number of keys returned per ListObjectsV2 page when the request omits max-keys. S3's own default. |
| `MaxKeysLimit` | `int` | `1000` | Hard cap on the per-page key count, applied to any client-requested max-keys. S3's own cap. |
| `MaxInMemoryListKeys` | `int` | `10000` | The most file rows a `ListObjectsV2` page may read into memory for a bucket whose key order the database cannot compute (float keys on SQL Server, MySQL `FLOAT`, SQLite REAL-affinity key columns, decimals with a scale above 28). Such a bucket is read whole on every page, sorted in .NET, and refused with `InvalidArgument` when it holds more file rows than this, never listed short. The model's `max-query-rows` narrows it further. Buckets with SQL-orderable keys are paged by keyset seek and never read whole. Must be at least 1. |
| `ContinuationTokenSecret` | `string?` | — | Optional HMAC secret binding and integrity-protecting continuation tokens. When set, tokens survive restarts and resolve across a scaled fleet; when unset, a per-instance random key is generated (tokens then live only for the process's lifetime — see `S3.S3Listing`). Must not be a value a client could learn: it is the only thing preventing a forged resume position. |
| `ContinuationTokenTtl` | `TimeSpan` | `15 min` | How long a `ListObjectsV2` continuation token stays valid after it was issued. The issue time is inside the token's MAC, so a client cannot extend it; an expired token is refused like a forged one. Must be positive. |
<!-- generated:end options-classes -->

## Fluent setup and configuration types

These public configuration types are passed to registration methods above, but use fluent methods
or do not end in `Options`, so the reflection generator does not include them.

### `BifrostSetupOptions`

Namespace `BifrostQL.Server`. Passed to `AddBifrostQL(Action<BifrostSetupOptions>)`.

| Method / Property | Parameters | Purpose |
|---|---|---|
| `BindStandardConfig` | `IConfiguration config` | Binds `BifrostQL`, `JwtSettings`, `ConnectionStrings:bifrost`, `BifrostQL:Provider`, and `BifrostQL:Profiles`. Throws `ArgumentOutOfRangeException` if the connection string is missing, or if auth is enabled (`DisableAuth` is `false`) and `JwtSettings` is absent; a missing `BifrostQL` section then throws `InvalidOperationException`. |
| `BindConfiguration` | `IConfigurationSection? section` | Binds the BifrostQL configuration section directly. |
| `BindConnectionString` | `string? connectionString, bool skip = false` | Sets the database connection string explicitly. |
| `BindProvider` | `string? provider, bool skip = false` | Sets the database provider (`sqlserver`, `postgresql`, `mysql`, `sqlite`). Auto-detected from the connection string when unset. |
| `BindJwtSettings` | `IConfigurationSection? section` | Binds the JWT/OIDC authentication section when it exists. |
| `BindProfiles` | `IConfigurationSection? section` | Loads named request profiles from configuration (e.g. `BifrostQL:Profiles`). |
| `AddProfile` | `BifrostProfile profile` | Adds a named configuration profile in code. |
| `AddMetadataSources` | `IReadOnlyList<IMetadataSource> sources` | Merges additional metadata sources in priority order over file-based metadata. |
| `AddFilterTransformer<T>` / `AddFilterTransformers` | generic `T : IFilterTransformer`, collection, or DI factory | Registers query-time filter transformers. The generic overload resolves `T` from DI and appends to collection/factory registrations. |
| `AddMutationTransformer<T>` / `AddMutationTransformers` | generic `T : IMutationTransformer`, collection, or DI factory | Registers mutation transformers. The generic overload is additive. |
| `AddQueryObserver<T>` / `AddQueryObservers` | generic `T : IQueryObserver`, collection, or DI factory | Registers query observers. The generic overload is additive. |
| `AddModuleApi<T>` | generic `T : IModuleApi, new()` | Registers a stateless custom module API surface (`new()`-activated). |
| `AddOperation<T>` | generic `T : IBifrostOperation, new()` | Registers a server operation exposed when listed in `:root { operations: ... }`. |
| `AddProtocolAdapter<T>` | generic `T : IProtocolAdapter` | Registers a protocol adapter from DI and wraps it in a hosted service. |
| `AddChatConnector<T>` | generic `T : IChatConnector` | Registers an additional chat connector alongside the built-in explore, aggregate, media, plan, and view connectors. |
| `AddS3Endpoint` | `Action<S3Options>? configure = null` | Enables the opt-in S3 endpoint (`Enabled = true`) and configures `S3Options`. Pair with `IS3AccessKeyStore` and `UseBifrostS3()`. |
| `AddODataEndpoint` | `Action<ODataOptions>? configure = null` | Enables the opt-in OData v4 endpoint (`Enabled = true`) and configures `ODataOptions`. Pair with `UseBifrostOData()`. |
| `ResetSchema` | `IServiceProvider services` | Clears the cached `PathCache<Inputs>` so the next request reloads the schema. |

Read-only properties: `IsUsingAuth` (default `true` when config is bound and `DisableAuth` is not
`true`), `EndpointPath` (default `"/graphql"`), `PlaygroundPath` (default `"/"`), and
`HasConnectionString`.

### `BifrostMultiDbOptions`

Namespace `BifrostQL.Server`. Passed to `AddBifrostEndpoints(Action<BifrostMultiDbOptions>)`.

| Method / Property | Parameters | Purpose |
|---|---|---|
| `AddEndpoint` | `Action<BifrostEndpointConfig> configure` | Adds a database endpoint. Throws `ArgumentException` when `ConnectionString` or `Path` is blank or when `Path` duplicates an existing endpoint. |
| `BindJwtSettings` | `IConfigurationSection? section` | Binds shared JWT/OIDC settings. Required if any endpoint has `DisableAuth = false` (otherwise startup throws `InvalidOperationException`). |
| `BindLogging` | `IConfigurationSection? section` | Binds shared logging settings (`BifrostQL:Logging`). |
| `BindQueryLimits` | `IConfigurationSection? section` | Binds `MaxQueryDepth` and `MaxQueryComplexity` across all endpoints. |
| `AddFilterTransformer<T>` / `AddFilterTransformers` | generic `T : IFilterTransformer`, collection, or DI factory | Registers shared filter transformers. |
| `AddMutationTransformer<T>` / `AddMutationTransformers` | generic `T : IMutationTransformer`, collection, or DI factory | Registers shared mutation transformers. |
| `AddQueryObserver<T>` / `AddQueryObservers` | generic `T : IQueryObserver`, collection, or DI factory | Registers shared query observers. |
| `AddProtocolAdapter<T>` | generic `T : IProtocolAdapter` | Registers a protocol adapter as a hosted service. |
| `AddChatConnector<T>` | generic `T : IChatConnector` | Registers an additional chat connector. |
| `AddS3Endpoint` | `Action<S3Options>? configure = null` | Enables the opt-in S3 endpoint (`Enabled = true`). |
| `AddODataEndpoint` | `Action<ODataOptions>? configure = null` | Enables the opt-in OData v4 endpoint (`Enabled = true`). |
| `AddProfile` / `BindProfiles` | `BifrostProfile` or `IConfigurationSection?` | Registers named request profiles across endpoints. |

Read-only properties: `Endpoints` (`IReadOnlyList<BifrostEndpointConfig>`) and `IsUsingAuth`
(`true` if any endpoint has `DisableAuth = false`).

### `BifrostEndpointConfig`

Namespace `BifrostQL.Server`. Passed to `BifrostMultiDbOptions.AddEndpoint`.

| Property | Type | Default | Description |
|---|---|---|---|
| `ConnectionString` | `string` | `—` (required) | Database connection string for this endpoint. |
| `Path` | `string` | `"/graphql"` | GraphQL endpoint path (for example `"/graphql/sales"`). |
| `PlaygroundPath` | `string` | `"/"` | GraphiQL playground path. |
| `Metadata` | `IReadOnlyCollection<string>` | empty | Metadata rules for this endpoint's database. |
| `DisableAuth` | `bool` | `false` | Set `true` to serve this endpoint anonymously. Defaults to `false` (auth required). |
| `Provider` | `string?` | `—` | Database provider (`sqlserver`, `postgresql`, `mysql`, `sqlite`). Auto-detected when `null`. |
| `MetadataSources` | `IReadOnlyList<IMetadataSource>` | empty | Additional metadata sources merged in priority order over `Metadata`. |

### `BifrostLoggingConfiguration`

Namespace `BifrostQL.Server.Logging`. Passed to `AddBifrostLogging` and `AddBifrostErrorLogging`,
and bound from `BifrostQL:Logging` by `AddBifrostQL` / `BifrostMultiDbOptions.BindLogging`.

| Property | Type | Default | Description |
|---|---|---|---|
| `EnableQueryLogging` | `bool` | `true` | Registers `QueryLoggingObserver` to emit query lifecycle and slow-query logs. |
| `SlowQueryThresholdMs` | `int` | `1000` | Threshold in milliseconds above which `QueryLoggingObserver` logs a `Warning`. |
| `LogSql` | `bool` | `false` | Includes generated SQL text in `Debug` and slow-query `Warning` logs. |

### `OidcClaimMapperBuilder`

Namespace `BifrostQL.Server.Auth`. Passed to `AddBifrostOidcClaimMappers(Action<OidcClaimMapperBuilder>)`.

| Method | Parameters | Purpose |
|---|---|---|
| `Add` | `string issuer, IOidcClaimMapper mapper` | Registers a custom mapper for principals whose `iss` claim matches `issuer`. |
| `AddMicrosoft365` | `string issuer, OidcClaimMapping? mapping = null` | Registers `Microsoft365ClaimMapper` (defaults: tenant claim `tid`, groups claim `groups`). |
| `AddGoogle` | `string issuer, OidcClaimMapping? mapping = null` | Registers `GoogleClaimMapper` (defaults: no tenant or groups claim mapped; pass `OidcClaimMapping` to map e.g. `hd`). |
| `AddNamed` | `string issuer, string mapperName` | Registers the built-in mapper named `google` or `microsoft365` (case-insensitive), as `JwtSettings:Mapper` does. Any other name throws `ArgumentException`. |

The pairs compose with the mapper `JwtSettings:Mapper` registers and with earlier `AddBifrostOidcClaimMappers` calls; an issuer registered twice throws `ArgumentException` at startup.

## Option enums

### `BifrostAuthGateScope`

Namespace `BifrostQL.Server`. Passed to `UseBifrostQL(BifrostAuthGateScope)`.

| Value | Behavior |
|---|---|
| `AllRoutes` | Default. `UseUiAuth()` gates every request that reaches `UseBifrostQL` in the pipeline, including host routes. |
| `BifrostRoutes` | Gates only the GraphQL endpoint and the playground. Every other host route must declare its own authorization. |

### `McpAuthMode`

Namespace `BifrostQL.Mcp`. Used by `McpAuthOptions.Mode`.

| Value | Behavior |
|---|---|
| `FailClosed` | Default (`0`). Refuses every request because no identity source is configured. |
| `AnonymousDev` | Deliberate opt-in for local development; runs with an empty user context and logs a startup warning. |
| `Bearer` | Validates a bearer token via `ValidateBearerToken` or `CredentialStore` and projects the principal through `IBifrostAuthContextFactory`. Absent or invalid tokens fail closed. |

### `PgAuthMethod`

Namespace `BifrostQL.Server.Pgwire`. Used by `PgWireOptions.AuthMethod`.

| Value | Behavior |
|---|---|
| `ScramSha256` | Default. SCRAM-SHA-256 (RFC 7677); the shared secret never crosses the wire. |
| `Cleartext` | `AuthenticationCleartextPassword` over TLS (refused without TLS unless `AllowCleartextPasswordWithoutTls` is enabled). |

### `LocalTotpAlgorithm`

Namespace `BifrostQL.Server.Auth`. Used by `LocalAuthOptions.MfaTotpAlgorithm`.

| Value | Behavior |
|---|---|
| `Sha1` | Default. HMAC-SHA-1 (RFC 6238 default, supported by all authenticator apps). |
| `Sha256` | HMAC-SHA-256. |
| `Sha512` | HMAC-SHA-512. |

## Related

- [Installation & Setup](/BifrostQL/getting-started/)
- [Configuration Reference](/BifrostQL/reference/configuration/)
- [Authentication](/BifrostQL/guides/authentication/)
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/)
- [PostgreSQL Wire Protocol (pgwire)](/BifrostQL/guides/pgwire/)
- [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/)
- [LDAP Directory Endpoint](/BifrostQL/guides/ldap/)
- [gRPC Endpoint](/BifrostQL/guides/grpc/)
- [OData v4 Endpoint](/BifrostQL/guides/odata/)
- [S3-Compatible Object Endpoint](/BifrostQL/guides/s3/)
- [Prometheus Metrics Endpoint](/BifrostQL/guides/prometheus/)
- [Syndication Feeds (RSS & Atom)](/BifrostQL/guides/feeds/)
- [MCP Server (Agent Tools)](/BifrostQL/guides/mcp-server/)
- [Binary Transport](/BifrostQL/guides/binary-transport/)
- [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/)
- [App Metadata Overlay](/BifrostQL/concepts/app-metadata-overlay/)
- [Saved Objects](/BifrostQL/concepts/saved-objects/)
- [Hosted SPA / API Mode](/BifrostQL/guides/hosted-spa/)
