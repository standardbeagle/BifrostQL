---
title: "OData v4 Endpoint for SQL Tables (Excel & Power BI)"
description: "Expose SQL tables as a read-only OData v4 feed for Excel and Power BI with $metadata, $filter, $expand, Basic or Bearer auth, and signed nextLink paging."
---

Your bookkeeper lives in Excel and gets the shop's orders by email every Monday. BifrostQL's **OData v4** (Open Data Protocol) endpoint serves your SQL tables as a read-only feed, so Excel can load them from an address instead of from Monday's email.

OData uses the same [protocol adapter](/BifrostQL/concepts/protocol-adapters/) pipeline as GraphQL, so the same rules apply: each caller sees only their own region's rows, deleted rows stay hidden, and columns you've closed stay closed. It only reads, so `POST`, `PATCH`, and `DELETE` aren't supported. It doesn't have `$batch`, functions, actions, delta links, or OData v2/v3. For SQL tools, use [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/).

## Enabling the endpoint by configuration

Start from a BifrostQL host on the [shop database](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql) (`customers`, `products`, `orders`, and `order_items`, where orders belong to region `west` or `east`). Follow the [Quickstart](/BifrostQL/getting-started/) first so `ConnectionStrings:bifrost` is already set.

Add the metadata rule and `OData` section to `appsettings.json`:

```json
{
  "BifrostQL": { "DisableAuth": true, "Metadata": ["dbo.orders { tenant-filter: region }"] },
  "OData": { "Enabled": true, "AllowCleartextBasicAuth": true }
}
```

In `dbo.orders { tenant-filter: region }`, the table name comes first and the rule in braces matches the caller's tenant claim to `region`; see [Metadata Key Reference](/BifrostQL/reference/metadata-keys/). `DisableAuth` turns off GraphQL sign-in only, so OData still requires a login; keep both `DisableAuth` and `AllowCleartextBasicAuth` to this local try only. Keys under `OData` bind to `ODataOptions`: an unknown key stops startup, and omitting `"Enabled": true` keeps OData off (`404`).

Next, add a Basic login store. If your host already signs callers in with Bearer tokens, leave out `ShopLogins.cs`, its `AddSingleton` line, and `DisableAuth`; the calls below then use the `Authorization: Bearer <token>` header. If you're using personal API tokens over Basic, see [Basic sign-in with API tokens](#basic-sign-in-with-api-tokens).

Add `ShopLogins.cs` for `west` and `east` (each credential holds a `PasswordHasher<string>` hash; in production, hash passwords once and store only the hashes):

```csharp
using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.OData;
using Microsoft.AspNetCore.Identity;

/// <summary>Two logins, west and east, with their passwords in user secrets.</summary>
public sealed class ShopLogins(IConfiguration config) : IODataBasicCredentialStore
{
    private readonly Dictionary<string, ODataBasicCredential> _logins =
        new[] { "west", "east" }.ToDictionary(name => name, name => Login(name, config[$"ShopLogins:{name}"]
            ?? throw new InvalidOperationException($"Set ShopLogins:{name} first.")));

    public Task<ODataBasicCredential?> FindAsync(string username, CancellationToken cancellationToken)
        => Task.FromResult(_logins.GetValueOrDefault(username));

    private static ODataBasicCredential Login(string region, string password)
    {
        var who = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, region),
            new Claim(LocalAuthClaims.Tenant, region), // what tenant-filter compares with the region column
        ], authenticationType: "odata"));
        var hash = new PasswordHasher<string>().HashPassword(region, password);
        return new ODataBasicCredential(region, hash, who, Enabled: true);
    }
}
```

Register `ShopLogins` in `Program.cs`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.OData;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddSingleton<IODataBasicCredentialStore, ShopLogins>();

var app = builder.Build();
app.UseBifrostQL();
app.Run();
```

Set passwords in user secrets and run on port `5000`:

```bash
dotnet user-secrets init
dotnet user-secrets set ShopLogins:west "<password>"
dotnet user-secrets set ShopLogins:east "<password>"
dotnet run --urls http://localhost:5000
```

Query `orders` as `west` and `east` (`-u` without a password makes `curl` prompt for it; Bearer clients send `-H "Authorization: Bearer <token>"`):

```bash
curl -u west 'http://localhost:5000/odata/orders'
curl -u east 'http://localhost:5000/odata/orders'
```

`west` gets its three orders, and `east` gets its two:

```json
{
  "@odata.context": "http://localhost:5000/odata/$metadata#orders",
  "value": [
    { "id": 1, "customer_id": 1, "region": "west", "status": "open" },
    { "id": 3, "customer_id": 3, "region": "west", "status": "shipped" },
    { "id": 4, "customer_id": 1, "region": "west", "status": "open" }
  ]
}
```

```json
{
  "@odata.context": "http://localhost:5000/odata/$metadata#orders",
  "value": [
    { "id": 2, "customer_id": 2, "region": "east", "status": "shipped" },
    { "id": 5, "customer_id": 2, "region": "east", "status": "open" }
  ]
}
```

If that call fails:

- **`401 Unauthorized`**: Credentials were missing or wrong, or no Basic store or API-token sign-in was configured.
- **`403 HttpsRequired`**: `AllowCleartextBasicAuth` isn't set on a plain HTTP request.
- **`404`**: OData is off, or the table is absent or hidden from this caller.
- **The host stops with `Set ShopLogins:west first.`**: The user secret is missing. User secrets load only in the `Development` environment.
- **Invalid metadata rule**: The host still starts, yet the model fails to load: GraphQL requests get HTTP `200` with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.`, and the log names the table, key, and what's wrong.

### Registering in code

You can also register OData in code on single-database (`AddBifrostQL`) or multi-database builders. `AddODataEndpoint` turns `Enabled` on, wins over `appsettings.json`, and logs a startup warning; `UseBifrostOData` mounts it at `RoutePrefix` and does nothing when disabled. Call `app.UseAuthentication()` before `app.UseBifrostOData()` only on hosts with Bearer auth; on a Basic-only host with `DisableAuth: true`, startup fails with a missing authentication scheme provider.

```csharp
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddODataEndpoint(odata =>
    {
        odata.RoutePrefix = "/odata";
        odata.Realm = "BifrostQL";
    }));

var app = builder.Build();
app.UseBifrostOData();
app.UseBifrostQL();
app.Run();
```

## Connect Excel and Power BI

BifrostQL accepts **Basic** and **Bearer** only, with no OAuth sign-in or consent screen. Microsoft's OData connector lists Anonymous, Windows, Basic, Web API, and Organizational Account; Anonymous always gets `401`, and Organizational Account needs OAuth, which the feed doesn't offer. Always serve over HTTPS because credentials ride in headers.

These steps follow Microsoft's dialogs; we checked the feed with Microsoft's own OData library. In Microsoft's connector, **Basic** names two things: the **Basic** address form, for a single URL rather than **Advanced**, and the **Basic** sign-in type, for a username and password.

- **Excel**: Open **Data** > **Get Data** > **From Other Sources** > **From OData Feed**, keep the **Basic** address form selected, and enter `https://bifrost.example.com/odata/`. On the sign-in prompt, pick the **Basic** sign-in type, enter your credentials, choose `orders`, and select **Load** or **Transform Data**.
- **Power BI**: Open **Home** > **Get Data** > **OData feed**, keep the **Basic** address form selected, and enter `https://bifrost.example.com/odata/`. On the sign-in prompt, pick the **Basic** sign-in type at the feed root URL, choose entity sets in Navigator, and select **Load** or **Transform Data**.

## Routes and discovery

Routes sit under `RoutePrefix` (default `/odata`). Each **entity set** exposes a readable table by its GraphQL name; see [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) for `schema-prefix`.

- `GET /odata` (`application/json`): Lists readable entity sets.
- `GET /odata/$metadata` (`application/xml`): Returns the CSDL/EDMX 4.0 schema under `BifrostQL`.
- `GET /odata/{EntitySet}` (`application/json`): Returns one bounded page of rows.

`HEAD` runs without a body; other methods return `405` before auth.

Both `/odata` and `$metadata` enforce read policies. To hide a column on a readable table, include `policy-actions: read`, such as `dbo.customers { policy-actions: read; policy-read-deny: email }`. Without `policy-actions: read`, `policy-read-deny` hides the whole table from non-admins (`404`). With both, `$metadata` and rows omit `email`, and `$select` or `$filter` naming it returns `400`.

Key and path URLs (`/odata/orders(1)`, `/odata/orders/customers`, `/odata/orders/$count`) return `400` before table lookup. Filter by key instead:

```bash
curl -u west 'http://localhost:5000/odata/orders?$filter=id%20eq%201'
```

Filtering for `east` order `2` (`id%20eq%202`) as `west` returns `"value": []`.

Requesting `/odata` as `west` lists the four shop entity sets:

```bash
curl -u west 'http://localhost:5000/odata'
```

```json
{
  "@odata.context": "http://localhost:5000/odata/$metadata",
  "value": [
    { "name": "customers", "kind": "EntitySet", "url": "customers" },
    { "name": "order_items", "kind": "EntitySet", "url": "order_items" },
    { "name": "orders", "kind": "EntitySet", "url": "orders" },
    { "name": "products", "kind": "EntitySet", "url": "products" }
  ]
}
```

`/odata/$metadata` lists `orders`'s key, columns, and relationships:

```xml
<EntityType Name="orders">
  <Key>
    <PropertyRef Name="id" />
  </Key>
  <Property Name="id" Type="Edm.Int32" Nullable="false" />
  <Property Name="customer_id" Type="Edm.Int32" Nullable="false" />
  <Property Name="region" Type="Edm.String" Nullable="false" />
  <Property Name="status" Type="Edm.String" Nullable="false" />
  <NavigationProperty Name="customers" Type="BifrostQL.customers" />
  <NavigationProperty Name="order_items" Type="Collection(BifrostQL.order_items)" />
</EntityType>
```

<details>
<summary>SQL-to-EDM type mapping</summary>

Columns map from SQL to a GraphQL scalar and then to an EDM primitive: `Int` to `Edm.Int32`, `Short` to `Edm.Int16`, `Byte` to `Edm.Byte`, `BigInt` to `Edm.Int64` (or `Edm.Decimal` for MySQL `BIGINT UNSIGNED`), `Decimal` to `Edm.Decimal`, `Float` to `Edm.Double`, `Boolean` to `Edm.Boolean`, date and time types to `Edm.DateTimeOffset`, and JSON or any other type to `Edm.String`.

</details>

## Query options

Collection reads accept the options below plus `$filter` and `$expand`. Unsupported `$` options (`$search`, `$format`, `$apply`) return `400` with `Unsupported system query option '<key>'.`; duplicates return `400` with `The '$top' query option is specified more than once.`; non-`$` options are ignored.

| Option | Behavior |
|---|---|
| `$select` | Projects the named columns. Unknown or read-denied columns return `400`. |
| `$orderby` | Sorts by `<property> [asc\|desc]` (default ascending), breaking ties by primary key for a fixed page order. |
| `$top` | Caps total rows across all pages. Non-integer or negative values return `400`. |
| `$skip` | Skips that many rows. Can't be combined with `$skiptoken` (`400`). |
| `$count` | Accepts `true` or `false` (`400` otherwise). Adds the filtered total in `@odata.count` when `true`. |
| `$skiptoken` | Resumes a server-issued page. Client-crafted or invalid tokens return `400`. |

Sort `west`'s orders with the highest `id` first, skip one, take two, and include the total:

```bash
curl -u west 'http://localhost:5000/odata/orders?$orderby=id%20desc&$top=2&$skip=1&$count=true'
```

```json
{
  "@odata.context": "http://localhost:5000/odata/$metadata#orders",
  "@odata.count": 3,
  "value": [
    { "id": 3, "customer_id": 3, "region": "west", "status": "shipped" },
    { "id": 1, "customer_id": 1, "region": "west", "status": "open" }
  ]
}
```

### `$filter`

Filter `orders` to open rows and return `id` and `status`:

```bash
curl -u west 'http://localhost:5000/odata/orders?$filter=status%20eq%20%27open%27&$select=id,status'
```

```json
{
  "@odata.context": "http://localhost:5000/odata/$metadata#orders(id,status)",
  "value": [
    { "id": 1, "status": "open" },
    { "id": 4, "status": "open" }
  ]
}
```

`$filter` supports `eq`, `ne`, `lt`, `le`, `gt`, `ge`, `and`, `or`, and `not` with parentheses, `contains(property, 'value')`, `property in ('a', 'b', 'c')`, and `eq null` or `ne null`. Arithmetic, `any`/`all` lambdas, geo functions, `startswith`, `endswith`, `substringof`, other functions, and malformed or out-of-range literals return `400`. Parser limits: nesting depth `32`, `500` tokens, and `200` `in`-list items.

### `$expand`

`$expand` loads one level of a visible relationship under the same tenant, soft-delete, and read rules. To-one returns an object or `null`, to-many returns an array (`[]` when empty), and omitted join keys are fetched internally without appearing in JSON:

```bash
curl -u west 'http://localhost:5000/odata/orders?$select=id,status&$expand=customers&$top=1'
```

```json
{
  "@odata.context": "http://localhost:5000/odata/$metadata#orders(id,status)",
  "value": [
    {
      "id": 1,
      "status": "open",
      "customers": { "id": 1, "name": "Ada Park", "email": "ada@example.com" }
    }
  ]
}
```

`GET /odata/customers?$expand=orders` as `west` returns `"orders": []` for Ben Ortiz because Ben's orders are `east`. An `$expand` can load up to 1,000 related rows (`MaxExpandFanout`), or fewer if the table's `max-query-rows` is lower. One more and the request answers `400`; rows are never cut off silently.

<details>
<summary>Rejected $expand shapes (400)</summary>

- Nested options such as `nav($select=...)`, `nav($expand=...)`, or `nav($filter=...)` (`$expand does not support nested options on '...'.`).
- Multi-level paths such as `a/b`.
- Unknown, duplicate, or self-referential navigations.
- Navigations whose foreign-key column the caller can't read.
- Composite-key relationships (`$expand does not support the composite-key navigation '<name>'.`).

</details>

## Server-driven paging

Pages return at most `MaxPageSize` rows, or `DefaultPageSize` without `$top`. When `max-query-rows` is lower, a page narrows to one below `max-query-rows` so the server can detect remaining rows.

Add `DefaultPageSize` and `MaxPageSize` to your `OData` section in `appsettings.json` and restart:

```json
"OData": {
  "Enabled": true,
  "AllowCleartextBasicAuth": true,
  "DefaultPageSize": 2,
  "MaxPageSize": 2
}
```

With `DefaultPageSize` and `MaxPageSize` at `2`, `west`'s three orders return two rows and a signed `@odata.nextLink`:

```bash
curl -u west 'http://localhost:5000/odata/orders'
```

```json
{
  "@odata.context": "http://localhost:5000/odata/$metadata#orders",
  "value": [
    { "id": 1, "customer_id": 1, "region": "west", "status": "open" },
    { "id": 3, "customer_id": 3, "region": "west", "status": "shipped" }
  ],
  "@odata.nextLink": "http://localhost:5000/odata/orders?$skiptoken=Mnx8MTc5ODc2NTMxMA.Y_4rgRblZIK7LxHsUnt7HaOnZh7eUexg-igVJqmRIoY"
}
```

The link is signed and runs out after 15 minutes, so use the `@odata.nextLink` from your own answer; following it returns order `4` with no link. A `$top` larger than one page splits across links and trims the last page to at most `$top` rows after `$skip`; `$top=0` returns an empty page with no `nextLink` (pair with `$count=true` for only the total).

A `$skiptoken` carries its position, the end set by `$top`, and the time it was issued, all signed. It's tied to the entity set, the query (`$filter`, `$select`, `$orderby`), the page size, and the caller. It carries no rows, keys, or permissions, so every page is read under the caller's rules again. The same caller may use the same link again until `ContinuationTokenTtl` expires; another caller, a changed query, an expired token, or an altered token gets `400`: `The continuation token ($skiptoken) provided is not valid.` Set `ContinuationTokenSecret` when the host runs more than once or links must outlive a restart, or BifrostQL uses a random per-instance key and logs a startup warning.

## Authentication and security

Every `GET` and `HEAD` authenticates through [`IBifrostAuthContextFactory`](/BifrostQL/concepts/protocol-adapters/) before any read runs. Bearer reads `HttpContext.User`; Basic requires an `IODataBasicCredentialStore` or `BasicFromApiTokens`, returning `401` without either.

- **Uniform failures**: A wrong username and a wrong password answer the same (`401 Invalid credentials.`).
- **Rate limits**: Failed Basic attempts cap per client IP via `MaxBasicAuthAttemptsPerSource` and per username via `MaxBasicAuthAttemptsPerAccount` over `BasicAuthAttemptWindow`, returning `429` before checking the store. Verified logins refund their slot, yet failed guesses can fill an account's window and lock out the owner until it passes; a higher cap or a shorter window helps.
- **Rejected identities**: A subject-less principal, unmapped OIDC issuer, or empty user context returns `403`, with details logged server-side only.

### Basic sign-in with API tokens

Set `"BasicFromApiTokens": true` with an [`ApiTokens` section](/BifrostQL/guides/authentication/#api-tokens-from-a-table) so Basic clients sign in with email and a personal API token, under the same Basic rate limits and HTTPS-only check. Missing `ApiTokens` stops startup with `OData:BasicFromApiTokens is true but no ApiTokens section is configured.`

```json
"OData": {
  "Enabled": true,
  "BasicFromApiTokens": true
}
```

Paste the token at the password prompt:

```bash
curl -u ann@example.com 'https://bifrost.example.com/odata/orders'
```

### Basic over HTTPS only

Basic over HTTP returns `403 HttpsRequired` (`Basic credentials are accepted only over HTTPS.`) before reading credentials, charging rate limits, or calling the store; Bearer isn't affected.

BifrostQL checks `HttpRequest.IsHttps` only. Behind a TLS proxy, configure `ForwardedHeadersOptions` and call `app.UseForwardedHeaders()` before OData mounts; see Microsoft's [proxy and load balancer guide](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer). Locally without TLS, set `AllowCleartextBasicAuth` to `true`, which logs a startup warning and shouldn't be enabled where real clients reach the host.

## `ODataOptions`

| Option | Type | Default | Meaning |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Master switch. `AddODataEndpoint` sets it to `true`. |
| `RoutePrefix` | `string` | `/odata` | Path prefix the endpoint mounts under. |
| `Realm` | `string` | `BifrostQL` | Label in the `401` `WWW-Authenticate` header. |
| `Endpoint` | `string?` | `null` | Which GraphQL path to serve when the host has several. With one, leave it out. Leaving it out with several endpoints, or naming an unknown path, stops startup. |
| `DefaultPageSize` | `int` | `100` | Rows per page when `$top` is omitted. |
| `MaxPageSize` | `int` | `1000` | Maximum rows per page. |
| `ContinuationTokenSecret` | `string?` | `null` | Secret signing `$skiptoken` across restarts or instances. |
| `ContinuationTokenTtl` | `TimeSpan` | `15 min` | How long a `$skiptoken` stays valid. |
| `PublicServiceRoot` | `string?` | `null` | Base URL for `@odata.context` and `nextLink`, keeping forged `Host` headers out behind proxies. |
| `MaxExpandFanout` | `int` | `1000` | Max related rows per `$expand` per page; more returns `400`. |
| `MaxBasicAuthAttemptsPerSource` | `int` | `100` | Failed Basic attempts per IP per window; more returns `429`. |
| `MaxBasicAuthAttemptsPerAccount` | `int` | `100` | Failed Basic attempts per username per window; more returns `429`. |
| `BasicAuthAttemptWindow` | `TimeSpan` | `1 min` | Window for both Basic limits. |
| `AllowCleartextBasicAuth` | `bool` | `false` | Accepts Basic over HTTP when `true`; off returns `403`. |
| `BasicFromApiTokens` | `bool` | `false` | Accepts email and personal API tokens over Basic when `true`. |

## Error contract

Errors return an OData v4 JSON envelope (`{"error":{"code":"...","message":"..."}}`). An unsupported query option returns `400`:

```bash
curl -i -u west 'http://localhost:5000/odata/orders?$search=paid'
```

```http
HTTP/1.1 400 Bad Request
Content-Type: application/json; charset=utf-8

{"error":{"code":"BadRequest","message":"Unsupported system query option '$search'."}}
```

| Status | `code` | When it happens |
|---|---|---|
| `400` | `BadRequest` | Address or option: a key or path URL, an unknown or denied column, or an unsupported or duplicate option. |
| `400` | `BadRequest` | `$filter` or `$orderby`: a `$filter` cap or unsupported function, or filtering/sorting a masked (`deny-mode: null`, read as `null`) or encrypted column: `A $filter or $orderby term uses a property this identity may not filter or sort on.` |
| `400` | `BadRequest` | `$expand` or `$skiptoken`: a rejected `$expand`, an invalid `$skiptoken`, or `$skip` with `$skiptoken`. |
| `401` | `Unauthorized` | Missing credentials: `Authentication is required.` Invalid credentials: `Invalid credentials.` Includes `WWW-Authenticate: Basic realm="...", Bearer`. |
| `403` | `HttpsRequired` | Basic over HTTP with `AllowCleartextBasicAuth` off: `Basic credentials are accepted only over HTTPS.` |
| `403` | `Forbidden` | Principal lacks a subject, has an unmapped issuer, or resolves to an empty user context. |
| `404` | `NotFound` | Entity set doesn't exist or is hidden from this caller: `The requested entity set was not found.` |
| `405` | `MethodNotAllowed` | Method other than `GET` or `HEAD`, refused before auth; includes `Allow: GET, HEAD`. |
| `429` | `TooManyRequests` | Basic IP or username cap exceeded: `Too many authentication attempts; retry later.` |
| `503` | `SchemaReloaded` | Schema reloaded mid-read; includes `Retry-After`: `The schema was reloaded while this request ran; send the request again.` |
| `500` | `InternalError` | Unexpected server fault; details log server-side only. |

## Related

- [Authentication](/BifrostQL/guides/authentication/): JWT Bearer, OIDC, API tokens, and `AppIdentity` projection.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/): Table, row, and column read rules.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): Shared authentication and query pipeline across front doors.
- [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/): Read-only SQL front door for BI tools.
- [Host Options Reference](/BifrostQL/reference/host-options/): Registration methods and `ODataOptions` defaults.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): `max-query-rows`, `schema-prefix`, and policy keys.
- [Configuration Reference](/BifrostQL/reference/configuration/): `appsettings.json` and metadata rule syntax.
