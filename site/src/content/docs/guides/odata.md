---
title: "OData v4 Endpoint for SQL Tables (Excel & Power BI)"
description: "Expose SQL tables as a read-only OData v4 feed for Excel and Power BI with $metadata, $filter, $expand, Basic or Bearer auth, and signed nextLink paging."
---

BifrostQL can expose your tables through an **OData v4** HTTP endpoint, so any
tool that speaks OData — Excel, Power BI, a Tableau OData connector, an SDK — can
browse your entity sets, read `$metadata`, and run bounded queries against them.
It is a [protocol adapter](/BifrostQL/concepts/protocol-adapters/): the wire is
OData, but every read still executes through the same transformer pipeline as
GraphQL, so tenant isolation, soft-delete invisibility, and policy read guards are
enforced on the wire — including on `$count` and on `$expand`ed children.

The endpoint is read-only and serves a bounded subset of OData v4 queries,
rejecting anything outside that surface with a `400` or `405` error. There
are no mutations (`POST`/`PATCH`/`DELETE`), no `$batch`, no functions or actions,
no delta links, and no OData v2/v3 compatibility.

## Enabling the endpoint

Register the endpoint with `AddODataEndpoint` on your BifrostQL setup, then mount
the middleware with `UseBifrostOData`. `ODataOptions.Enabled` defaults to `false`,
mirroring the pgwire, RESP, and S3 adapters; calling `AddODataEndpoint` sets
`Enabled = true` automatically. Enabling the endpoint logs a startup warning and
leaves your existing GraphQL/binary routes untouched — the adapter mounts on its
own branch at `RoutePrefix`.

```csharp
builder.Services.AddBifrostQL(o => o
    // ... your database + module setup ...
    .AddODataEndpoint(odata =>
    {
        odata.Enabled = true;              // opt-in; default false
        odata.RoutePrefix = "/odata";      // where the endpoint listens; default "/odata"
        odata.Realm = "BifrostQL";         // realm label in the 401 WWW-Authenticate challenge
        // odata.DefaultPageSize = 100;    // page size when a request omits $top
        // odata.MaxPageSize = 1000;       // hard ceiling on one page; a larger $top pages via nextLink
        // odata.ContinuationTokenSecret = "…"; // stable HMAC secret so nextLink tokens survive restarts / a scaled fleet
    }));

var app = builder.Build();

// Bearer identity comes from HttpContext.User, so the host's authentication
// middleware must run BEFORE UseBifrostOData.
app.UseAuthentication();

app.UseBifrostOData();   // no-op when the endpoint was not enabled, so it is safe to call unconditionally
```

`AddODataEndpoint` is available on both the single-database (`AddBifrostQL`) and
multi-database option builders, and coexists with the other endpoint wiring —
enabling OData touches no GraphQL or binary service.

After starting the host, verify the endpoint by requesting the service document
with either a Bearer token or Basic credentials over HTTPS:

```bash
curl -H "Authorization: Bearer <token>" https://api.example.com/odata
# or with a registered IODataBasicCredentialStore:
curl -u analyst:secret https://api.example.com/odata
```

A `200 OK` response returns the OData JSON service document listing the entity
sets that identity may read.

### Enabling the endpoint by configuration

A host configured without code turns the endpoint on with a root `OData` section. `UseBifrostQL`
then mounts it (ahead of the login gate, since OData answers its own 401 and reads Basic
credentials), so no `UseBifrostOData` call is needed; calling it as well does nothing.

```json
"OData": {
  "Enabled": true,
  "RoutePrefix": "/odata",
  "BasicFromApiTokens": true
}
```

Every key binds to the `ODataOptions` property of the same name (below), and an unknown key stops
startup. A section without `"Enabled": true` leaves the endpoint off. Options set in code with
`AddODataEndpoint` win over the section.

`BasicFromApiTokens: true` lets a client that only speaks Basic (Excel, Power BI) sign in with a
personal [API token](/BifrostQL/guides/authentication/#api-tokens-from-a-table): the username is
the person's email and the password is the token. The token is checked exactly as a bearer token
is (digest lookup, revocation, expiry, the person still admitted by the `user-context-function`),
and its person's email must match the username (case-insensitive). The Basic attempt caps and the
HTTPS-only rule apply as to any Basic credential. It needs an `ApiTokens` section; without one,
startup stops. A Basic password without the token prefix still goes to a registered
`IODataBasicCredentialStore`.

```bash
curl -u ann@example.com:acme_pat_3f9aQ… https://api.example.com/odata/orders
```

### `ODataOptions`

| Option | Type | Default | Meaning |
|--------|------|---------|---------|
| `Enabled` | `bool` | `false` | Master gate. Off by default on a new `ODataOptions` instance (`AddODataEndpoint` sets it to `true`). |
| `RoutePrefix` | `string` | `/odata` | Path prefix the endpoint listens under. The adapter mounts on its own branch here; existing routes are untouched. |
| `Realm` | `string` | `BifrostQL` | Label advertised in the `WWW-Authenticate` challenge on a 401. Only a hint for interactive Basic clients; carries no security weight. |
| `Endpoint` | `string?` | `null` | Which registered BifrostQL endpoint's cached model/connection to read against; `null` selects the single registered endpoint. Unset with several endpoints registered, or a path none is registered under, refuses to start. |
| `DefaultPageSize` | `int` | `100` | Page size applied to a collection read when the request supplies no `$top`. Every collection response is bounded — a caller can never pull an unbounded result set in one request. |
| `MaxPageSize` | `int` | `1000` | Hard ceiling on one page. A `$top` above it is served in pages of at most this many rows, linked by `nextLink`, until `$top` rows have been returned. |
| `ContinuationTokenSecret` | `string?` | `null` | HMAC secret the opaque `$skiptoken` continuation token is signed with. When set, `nextLink` tokens survive restarts and resolve across a scaled fleet; when unset, a per-instance random key is used (a startup warning is logged) and tokens live only for the process's lifetime. The token carries position only — it is never the authorization boundary. |
| `ContinuationTokenTtl` | `TimeSpan` | `15 min` | How long a minted continuation token stays valid. An expired token fails closed with `400`, identical to a tampered one. |
| `PublicServiceRoot` | `string?` | `null` | Absolute service root used to build `@odata.context` pointers and paging `nextLink`s (e.g. `https://api.example.com/odata`). When unset they are derived from the request's own scheme/Host/PathBase — the Host header is client-supplied, so behind a reverse proxy (or any host without host filtering) set this explicitly to keep a forged `Host` out of the emitted links. |
| `MaxExpandFanout` | `int` | `1000` | Upper bound on the number of related rows a single `$expand` navigation may return across the whole page. Exceeding it fails closed with `400` rather than materializing an unbounded fan-out. |
| `MaxBasicAuthAttemptsPerSource` | `int` | `100` | Failed Basic credential attempts one client IP may make per `BasicAuthAttemptWindow`, across all usernames. A verified login is refunded and does not count. |
| `MaxBasicAuthAttemptsPerAccount` | `int` | `100` | Failed Basic credential attempts one username may receive per `BasicAuthAttemptWindow`, across all clients. A verified login is refunded and does not count. |
| `BasicAuthAttemptWindow` | `TimeSpan` | `1 min` | The window both Basic attempt caps count over. |
| `AllowCleartextBasicAuth` | `bool` | `false` | Development-only. Accept Basic credentials on a non-HTTPS request. Off: such a request gets `403 HttpsRequired` before the credential is read. On: a startup warning is logged. Behind a TLS-terminating proxy, configure forwarded headers instead (see [Basic over HTTPS only](#basic-over-https-only)). |

## Authentication

The endpoint authenticates every supported `GET`/`HEAD` request before any
operation is dispatched; other methods return `405` before authentication. It
projects the resolved identity through the shared
[`IBifrostAuthContextFactory`](/BifrostQL/concepts/protocol-adapters/) — the same
fail-closed identity seam every other transport gate uses. Two credential shapes
are accepted:

- **Bearer** (or any scheme your host's authentication middleware validates
  upstream). The principal is read from `HttpContext.User`, so you must call
  `UseAuthentication()` before `UseBifrostOData()`. An unauthenticated request
  fails closed with `401`.
- **Basic**. Optional. Register an `IODataBasicCredentialStore` to resolve a
  username to its credential and candidate identity; the presented password is
  verified against the credential's one-way `PasswordHasher<string>` hash
  (`ODataBasicCredential.PasswordHash`), so the store never holds a
  plaintext-equivalent. A deployment that only accepts Bearer registers no
  store, and a Basic request then fails closed with `401`.

```csharp
// OPTIONAL — only if you want to accept Basic credentials (e.g. from Excel/Power BI).
// A Bearer-only deployment omits this entirely.
builder.Services.AddSingleton<IODataBasicCredentialStore, MyODataBasicCredentialStore>();
```

`IODataBasicCredentialStore` has one method,
`Task<ODataBasicCredential?> FindAsync(string username, CancellationToken cancellationToken)`,
returning `ODataBasicCredential(string Username, string PasswordHash, ClaimsPrincipal Principal, bool Enabled)`
or `null` when the username does not exist. Provision `PasswordHash` with
`PasswordHasher<string>` and discard the plaintext:

```csharp
using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.OData;
using Microsoft.AspNetCore.Identity;

// Provision once at credential-creation time and store only passwordHash:
var passwordHash = new PasswordHasher<string>().HashPassword("analyst", "secret");

public sealed class MyODataBasicCredentialStore : IODataBasicCredentialStore
{
    private readonly IReadOnlyDictionary<string, ODataBasicCredential> _credentials;

    public MyODataBasicCredentialStore(string analystPasswordHash)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "analyst"),
            new Claim(LocalAuthClaims.Tenant, "tenant-1"),
            new Claim(ClaimTypes.Role, "reporting"),
        }, authenticationType: "odata"));

        _credentials = new Dictionary<string, ODataBasicCredential>(StringComparer.Ordinal)
        {
            ["analyst"] = new ODataBasicCredential("analyst", analystPasswordHash, principal, Enabled: true),
        };
    }

    public Task<ODataBasicCredential?> FindAsync(string username, CancellationToken cancellationToken)
        => Task.FromResult(_credentials.TryGetValue(username, out var credential) ? credential : null);
}
```

Basic and Bearer authentication enforce the following safeguards:

- **Anti-enumeration:** an unknown or disabled username is verified against a
  fixed dummy hash so it spends the same PBKDF2 work as a known one, keeping
  "no such user" and "wrong password" indistinguishable by timing and response.
- **Per-source and per-account rate limiting:** Basic attempts are capped per
  client IP (`MaxBasicAuthAttemptsPerSource`) and per username
  (`MaxBasicAuthAttemptsPerAccount`). An attempt over either cap is refused with
  `429` before the credential store is asked or any hashing runs, with the same
  answer whether or not the account exists.
- **Slot refund on verified logins:** every attempt takes a slot, and a login
  whose password verifies gives its slot back on both axes, so the caps count
  only failures. Because Basic sends the password on every request, a client
  paging through a feed (Power BI, Excel) is never refused for its own good
  logins. Failures are still counted between good logins, so an attacker's
  guesses can still fill one account's window.
- **HTTPS requirement for Basic:** Basic on plain HTTP is refused with `403`
  unless `AllowCleartextBasicAuth` is set (see
  [Basic over HTTPS only](#basic-over-https-only)).
- **Fail-closed identity projection:** a subject-less principal, an unmapped OIDC
  issuer, or a projection that yields an empty user context all fail closed with
  `403` — never a degraded or anonymous context. No projection detail ever
  reaches the wire; it is logged server-side only.

> **Upgrading from before v0.4.19:** `ODataBasicCredential.Secret` was replaced
> by `PasswordHash`. Provision `PasswordHash` with
> `new PasswordHasher<string>().HashPassword(username, password)` at
> credential-creation time and discard the plaintext. See the
> [Changelog](/BifrostQL/reference/changelog/).

### Basic over HTTPS only

A Basic request on plain HTTP is refused with `403` and code `HttpsRequired`
("Basic credentials are accepted only over HTTPS.") before the header is
decoded, the attempt caps are charged, or the credential store is asked. The
answer is the same for every username and password. Bearer requests are not
affected by this check.

The endpoint decides "HTTPS" from `HttpRequest.IsHttps` and nothing else. It
never reads a raw `X-Forwarded-Proto` header, because any client can send one.
Behind a TLS-terminating reverse proxy, `IsHttps` describes the proxy-to-app hop
until you tell ASP.NET Core to trust the proxy:

```csharp
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownProxies.Add(IPAddress.Parse("10.0.0.5")); // your proxy
});

app.UseForwardedHeaders(); // before UseBifrostOData()
app.UseBifrostOData();
```

For local development without TLS, set `AllowCleartextBasicAuth = true`. It is
off by default and logs a warning at startup when on. Never enable it on a
deployment that real clients reach.

> **Upgrading from before v0.4.29:** Basic on plain HTTP returns
> `403 HttpsRequired` unless the request arrives over HTTPS (directly or through
> a trusted forwarded-headers proxy) or `AllowCleartextBasicAuth` is set. See the
> [Changelog](/BifrostQL/reference/changelog/).

### Credential caveats for BI tools

The endpoint accepts **Bearer** and **Basic** credentials only. It requires no
interactive or browser credential flow of its own — there is no built-in OAuth
authorization-code login, no consent screen, and no cookie session. For Excel and
Power BI:

- **Basic**: Excel and Power BI both offer a native username/password (Basic)
  option. Register an `IODataBasicCredentialStore`, provision a credential, and
  enter it in the tool.
- **Bearer**: works with any client that can attach a static
  `Authorization: Bearer <token>` header (or reach the endpoint through a gateway
  that does). Excel and Power BI do not expose a raw bearer-header field in their
  built-in OData connector, so for those tools prefer Basic, or place a
  header-injecting gateway in front.

Always serve the endpoint over TLS: Basic credentials and bearer tokens both ride
in request headers.

## Routes

All paths are relative to `RoutePrefix` (default `/odata`).

| Route | Returns | Content type |
|-------|---------|--------------|
| `GET /odata` | The OData v4 **service document** — the list of entity sets the caller may read. | `application/json` |
| `GET /odata/$metadata` | The **CSDL/EDMX** schema document (XML), filtered to the caller's visible tables/columns/navigations. | `application/xml` |
| `GET /odata/{EntitySet}` | A bounded **collection read** of one entity set. | `application/json` |

`HEAD` is also accepted on these routes. It runs the same authentication,
routing, and query path as `GET` so it returns the same status code and response
headers, while ASP.NET Core suppresses the response body on the wire. Any method
other than `GET` or `HEAD` returns `405 MethodNotAllowed` with `Allow: GET, HEAD`
before authentication.

An entity set is named by its table's GraphQL name (matched case-insensitively).
In multi-schema databases, enabling `:root { schema-prefix: enabled }` prefixes
tables outside `schema-prefix-default` (default `dbo`) with their schema name
(`{schema}_{name}` or camelCase, per `schema-prefix-format`). Even with schema
prefixing off, colliding table names across schemas are disambiguated at model
load: the first table keeps its bare name and later collisions receive
`{schema}_{name}` (with `_2`, `_3`, … if needed). If two visible entity sets
still match a requested path case-insensitively, the endpoint returns `400
BadRequest`.

Both the service document and `$metadata` are filtered to only the tables,
columns, and navigations the authenticated caller may READ, using the same policy
gate the query path enforces.

Single-entity key reads are not supported. A key predicate (`/odata/Orders(1)`,
`/odata/Orders(id=1)`), a navigation segment (`/odata/Orders/Customer`), and any
other addressing shape return `400 BadRequest` with the fixed message `Only
entity-set collection reads are supported; address one entity with $filter, e.g.
Orders?$filter=id eq 1.` The shape is checked before the entity set is resolved,
so the answer is the same for a set that does not exist. To read one entity,
filter the collection on its key:

```http
GET /odata/Orders?$filter=id eq 1 HTTP/1.1
```

### Sample discovery responses

`GET /odata` returns the service document:

```json
{
  "@odata.context": "https://api.example.com/odata/$metadata",
  "value": [
    { "name": "customers", "kind": "EntitySet", "url": "customers" },
    { "name": "orders", "kind": "EntitySet", "url": "orders" }
  ]
}
```

`GET /odata/$metadata` returns a CSDL/EDMX 4.0 document under the `BifrostQL`
namespace. This sample is abridged to the `orders` entity; the full document
carries an `EntityType` and an `EntitySet` for every visible table, `customers`
included:

```xml
<?xml version="1.0" encoding="utf-8"?>
<edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx">
  <edmx:DataServices>
    <Schema Namespace="BifrostQL" xmlns="http://docs.oasis-open.org/odata/ns/edm">
      <EntityType Name="orders">
        <Key>
          <PropertyRef Name="id" />
        </Key>
        <Property Name="id" Type="Edm.Int32" Nullable="false" />
        <Property Name="customer_id" Type="Edm.Int32" Nullable="false" />
        <Property Name="status" Type="Edm.String" Nullable="false" />
        <Property Name="total" Type="Edm.Double" Nullable="false" />
        <NavigationProperty Name="customers" Type="BifrostQL.customers" />
      </EntityType>
      <EntityContainer Name="Container">
        <EntitySet Name="orders" EntityType="BifrostQL.orders" />
      </EntityContainer>
    </Schema>
  </edmx:DataServices>
</edmx:Edmx>
```

### SQL-to-EDM type mapping

Each column's database type is normalized through the model's `ITypeMapper` to
its GraphQL scalar name and then mapped to its OData v4 EDM primitive:

| GraphQL scalar type | EDM type |
|---------------------|----------|
| `Int` | `Edm.Int32` |
| `Short` | `Edm.Int16` |
| `Byte` | `Edm.Byte` |
| `BigInt` | `Edm.Int64` (`Edm.Decimal` for MySQL `BIGINT UNSIGNED`, whose range passes `Int64`) |
| `Decimal` | `Edm.Decimal` |
| `Float` | `Edm.Double` |
| `Boolean` | `Edm.Boolean` |
| `DateTime`, `DateTimeOffset` | `Edm.DateTimeOffset` |
| Any other type (strings, JSON, UUIDs, date/time strings) | `Edm.String` |

## Supported query options

| Option | Supported | Notes |
|--------|-----------|-------|
| `$select` | ✅ | Comma-separated property list; validated against visible columns, de-duplicated, order preserved. An unknown or read-denied property returns `400`. |
| `$orderby` | ✅ | `<property> [asc\|desc]`, default ascending. The full primary key is appended ascending as a tiebreak, so a page boundary never splits rows that compare equal on the requested keys. Composite keys are emitted in full. |
| `$top` | ✅ | Caps the total rows returned across all pages. Each page returns at most `MaxPageSize` rows; a `$top` above `MaxPageSize` is served in pages linked by `@odata.nextLink` until `$top` rows have been returned. A non-integer, negative, or overflowing value returns `400`. |
| `$skip` | ✅ | Non-negative integer offset. Cannot be combined with `$skiptoken` (the token is the authoritative offset) — doing so returns `400`. |
| `$count` | ✅ | `true`/`false` only (any other literal returns `400`). `true` includes the pipeline-filtered total in `@odata.count`, computed through the same intent (a `COUNT` with the same tenant, soft-delete, and `$filter` predicate). |
| `$filter` | ✅ (bounded subset) | See below. |
| `$expand` | ✅ (one level) | See below. |
| `$skiptoken` | ✅ | Server-issued opaque continuation token; see [Server-driven paging](#server-driven-paging). Client-minted values fail closed. |
| Any other `$…` option | ❌ | Every unsupported `$`-prefixed option (`$search`, `$compute`, `$apply`, `$format`, `$levels`, …) returns `400 BadRequest` (`Unsupported system query option '<key>'.`). |
| Custom (non-`$`) options | ignored | Per the OData spec, non-`$`-prefixed query options are ignored. |

Duplicated system query options (for example, `?$top=1&$top=2`) return
`400 BadRequest`.

### Sample collection read

A collection request omitting `$top` returns up to `DefaultPageSize` rows per
page and emits `@odata.nextLink` when more rows match:

```http
GET /odata/orders?$select=id,status,total&$filter=total%20gt%20100&$orderby=total%20desc&$count=true HTTP/1.1
Host: api.example.com
Authorization: Bearer <token>
```

```json
{
  "@odata.context": "https://api.example.com/odata/$metadata#orders(id,status,total)",
  "@odata.count": 240,
  "value": [
    { "id": 18, "status": "paid", "total": 450.0 },
    { "id": 12, "status": "shipped", "total": 310.5 }
  ],
  "@odata.nextLink": "https://api.example.com/odata/orders?$filter=total%20gt%20100&$select=id%2Cstatus%2Ctotal&$orderby=total%20desc&$count=true&$skiptoken=..."
}
```

The `value` array is shortened here; the page holds 100 rows. When `$select` is
present, `@odata.context` includes the projected property list.
`@odata.count` appears only when `$count=true` is requested, and `@odata.nextLink`
appears only when additional rows remain past the current page.

### `$filter` subset

The `$filter` parser accepts a bounded grammar; every other OData construct
returns `400`.

**Supported:**

- Comparison operators: `eq`, `ne`, `lt`, `le`, `gt`, `ge`
- Boolean logic: `and`, `or`, `not`, with correct precedence and parentheses
- `contains(property, 'value')`
- `property in ('a', 'b', 'c')`
- `property eq null` / `property ne null`

**Not supported (each a `400`):** arithmetic operators, `any`/`all` lambdas, geo
functions, `startswith`/`endswith`/`substringof`, and any other function.

Literal values (numeric, boolean, string, null) are bound as SQL parameters
against the target column type — never interpolated into text. An out-of-range or
malformed literal returns `400`.

**Resource bounds** (a malicious `$filter` cannot exhaust the server):

| Cap | Value | Guards against |
|-----|-------|----------------|
| Max nesting depth | `32` | Pathologically nested parentheses / `not` (checked *before* each descent, so it can never reach a stack overflow). |
| Max tokens | `500` | A huge flat `a and a and …` expression. |
| Max `in`-list size | `200` | An oversized `in (…)` list. |

### `$expand`

`$expand` supports one level of expansion of a declared schema relationship, and
only navigations the caller may read. The following shapes return `400`:

- a nested option — the parenthesised form `nav($select=…)` / `nav($expand=…)` /
  `nav($filter=…)`;
- a multi-level path (`a/b`);
- an unknown navigation (not a visible relationship on the entity);
- a self-referential (cyclic) navigation;
- a composite-key relationship — a multi-column foreign key `$expand` returns `400`
  (`$expand does not support the composite-key navigation '<name>'.`);
- a navigation whose binding key column the caller may not read;
- a navigation named more than once.

Each expansion is executed as its own independent, fully-scoped read intent — so
the expanded child entity gets its own tenant/soft-delete/policy pass. A single
`$expand` navigation that would return more than `MaxExpandFanout` (default
`1000`) related rows across the page fails closed with a `400`, rather than
materializing an unbounded fan-out. When the endpoint's `max-query-rows` ceiling
is at or below `MaxExpandFanout`, the bound is one below that ceiling, and a navigation over it also
fails with a `400`. An expanded collection is never returned short.

A to-one navigation renders as a nested object (or `null` when unmatched), and a
to-many navigation renders as a JSON array (empty `[]` when unmatched). If
`$select` omits the binding key column, the server still fetches it internally to
correlate rows without adding it to the response:

```http
GET /odata/orders?$select=id,total&$expand=customers&$top=1 HTTP/1.1
Host: api.example.com
Authorization: Bearer <token>
```

```json
{
  "@odata.context": "https://api.example.com/odata/$metadata#orders(id,total)",
  "value": [
    {
      "id": 18,
      "total": 450.0,
      "customers": {
        "id": 4,
        "name": "Contoso",
        "email": "billing@contoso.example",
        "created_at": "2026-01-15T00:00:00Z"
      }
    }
  ]
}
```

## Server-driven paging

Every collection response is bounded to at most `MaxPageSize` rows. When more rows
match than fit on the page, the response includes an `@odata.nextLink` carrying an
opaque, server-signed `$skiptoken`. Follow the link to fetch the next page; a
client never constructs the token itself.

The endpoint's `max-query-rows` ceiling can narrow a page further. A page is then
at most one row below the ceiling, and the response still carries a `nextLink`
when more rows remain, so following every link returns every row. `$top=0`
returns an empty page and never carries a `nextLink`. Use it with `$count=true`
to get only the total.

`$top` caps the total across every page, as OData v4 specifies, not the page size.
`$top=10` on a set of thousands returns 10 rows and no `nextLink`. A `$top` larger
than the page is split into pages, and the last page is cut to the rows `$top`
still allows, so following every link returns exactly `$top` rows (after `$skip`).

The token is HMAC-signed and binds the entity set, the query shape
(`$filter`/`$select`/`$orderby`), the effective page size, and a fingerprint of
the caller's identity. It also carries the end of a `$top`-bounded walk inside the
signed payload, so editing `$top` on a continuation request cannot extend it. A
tampered, expired (past `ContinuationTokenTtl`), or cross-context token — one
replayed against a different query, page size, or identity — fails the integrity
check and returns `400 BadRequest` instead of serving a misaligned page. Set
`ContinuationTokenSecret` to a stable secret if you run more than one instance or
want tokens to survive a restart; the token carries position only and is never the
authorization boundary (tenant/policy scope is re-applied per request by the
pipeline).

## Error contract

Every error is an OData v4 JSON error envelope:

```json
{ "error": { "code": "BadRequest", "message": "..." } }
```

For example, sending an unsupported system query option over Basic auth:

```bash
curl -i -u analyst:secret 'https://api.example.com/odata/orders?$search=paid'
```

```http
HTTP/1.1 400 Bad Request
Content-Type: application/json; charset=utf-8

{"error":{"code":"BadRequest","message":"Unsupported system query option '$search'."}}
```

| Status | `code` | When |
|--------|--------|------|
| `400` | `BadRequest` | A malformed request the caller can correct — an unknown/ambiguous property or entity set, a non-integer or out-of-range `$top`/`$skip`, a duplicated or unsupported query option, a `$filter` that exceeds a resource bound, a rejected `$expand` shape, a bad continuation token, a key predicate or navigation path, or a `$filter`/`$orderby` on a column the caller may select but not filter or sort on (a masked `deny-mode: null` column or an encrypted one: `A $filter or $orderby term uses a property this identity may not filter or sort on.`, naming no column). |
| `401` | `Unauthorized` | Absent, malformed, or invalid credentials. The response carries a `WWW-Authenticate: Basic realm="…", Bearer` challenge. |
| `403` | `HttpsRequired` | A Basic credential arrived on plain HTTP and `AllowCleartextBasicAuth` is off. Refused before the credential is read. |
| `403` | `Forbidden` | Authenticated, but the identity is unacceptable — subject-less, unmapped issuer, or an empty projection. |
| `404` | `NotFound` | The addressed entity set does not exist **or is not visible to this identity** — deliberately indistinguishable, so the endpoint is never an existence oracle for tables the caller may not read. |
| `405` | `MethodNotAllowed` | Any HTTP method other than `GET` or `HEAD`. Returned before authentication with `Allow: GET, HEAD` (`Only GET and HEAD are supported by the OData endpoint.`). |
| `429` | `TooManyRequests` | Basic authentication attempt cap exceeded for the client IP (`MaxBasicAuthAttemptsPerSource`) or username (`MaxBasicAuthAttemptsPerAccount`) within `BasicAuthAttemptWindow`, returned before the credential store or hashing runs (`Too many authentication attempts; retry later.`). |
| `503` | `SchemaReloaded` | A schema reload replaced the model while the read ran. The message is "The schema was reloaded while this request ran; send the request again."; sending the request again runs it on the new model. The response carries `Retry-After: 1`. |
| `500` | `InternalError` | An unexpected internal error. The message is a generic sanitized string; full detail is logged server-side only — a Bifrost-internal exception message is never forwarded onto the wire. |

## Security guarantees

The endpoint owns only the OData wire and codec: identity is projected through
`IBifrostAuthContextFactory` and reads execute through `IQueryIntentExecutor`, so
tenant isolation, soft-delete, and policy row/column guards apply to every
collection read, `$count`, and `$expand`. See
[Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) for how those seams
work.

## Connecting Excel

Excel's built-in OData Feed connector reads the service document and lets you pick
an entity set as a table.

1. **Data** → **Get Data** → **From Other Sources** → **From OData Feed**.
2. Enter the endpoint root URL, e.g. `https://bifrost.example.com/odata/`.
3. When prompted for credentials, choose **Basic** and enter the username and
   password you provisioned in your `IODataBasicCredentialStore`. (Excel's OData
   connector has no raw bearer-header field; use Basic here, or reach the endpoint
   through a header-injecting gateway.)
4. Excel loads the service document; pick an entity set (for example `Customers`)
   and **Load** or **Transform Data**.

Because the endpoint is read-only, refreshing the query re-reads the current rows;
there is no write-back. Each refresh re-authenticates and re-applies the caller's
tenant/policy scope, so the workbook only ever sees rows that identity may read.

## Connecting Power BI

Power BI Desktop uses the same OData feed mechanism.

1. **Home** → **Get Data** → **OData feed**.
2. Leave the URL mode on **Basic** and enter the endpoint root URL, e.g.
   `https://bifrost.example.com/odata/`.
3. On the credentials prompt, select **Basic** and supply the provisioned
   username/password. Choose the URL level to apply the credential to (the feed
   root is fine).
4. In the Navigator, select the entity sets you want and **Load** or
   **Transform Data**.

For large tables, Power BI follows the endpoint's `@odata.nextLink` automatically
to page through results; the per-page size is bounded by `MaxPageSize`. Use
`$select` in a custom query (or Power Query column selection) to fetch only the
columns you need, and rely on the server's tenant/policy scope rather than
client-side filtering for anything security-relevant.

## Related

- [Authentication](/BifrostQL/guides/authentication/) — configuring JWT Bearer, OIDC, and shared `AppIdentity` projection.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — controlling which tables, rows, and columns appear in `$metadata` and query results.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) — how `IBifrostAuthContextFactory` and `IQueryIntentExecutor` enforce security across front doors.
- [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) — read-only SQL front door for `psql`, JDBC, Grafana, and Metabase.
- [Host Options Reference](/BifrostQL/reference/host-options/) — every registration method and `ODataOptions` property default.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — model and table keys including `max-query-rows` and `schema-prefix`.
- [Configuration Reference](/BifrostQL/reference/configuration/) — `appsettings.json` and metadata rule syntax.
