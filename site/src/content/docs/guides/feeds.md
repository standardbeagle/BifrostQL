---
title: "Publish SQL Tables as RSS 2.0 and Atom 1.0 Feeds"
description: "Publish SQL tables as RSS 2.0 and Atom 1.0 feeds in BifrostQL with feed metadata, scoped tokens or Bearer JWTs, ETag caching, and tenant isolation."
---

Suppose Mia runs the shop and adds products every few days, while customers, partners, and a news page want updates. Writing an RSS or Atom endpoint by hand means maintaining another route that can forget who may see which rows. BifrostQL publishes an opted-in SQL table as an authenticated RSS 2.0 and Atom 1.0 feed with the same row rules as GraphQL. You add one metadata line on the table and a few lines in `Program.cs`. Readers sign in with a scoped token or your JWT login.

Feeds are read-only, pull-only (no WebSub or PubSubHubbub), and map one table per feed with no cross-table aggregation. Use GraphQL for multi-table reads or writes ([Queries](/BifrostQL/guides/queries/) and [Mutations](/BifrostQL/guides/mutations/)), or see [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/) to build a custom endpoint.

## Publish a table as a feed

You need a BifrostQL host connected to the [shop SQL Server database](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), where `products` holds Mia's catalog and a feed reader fetches it as a signed-in caller. Follow the [Quickstart](/BifrostQL/getting-started/) if you don't have the host running yet. The examples below listen on `http://127.0.0.1:5440`.

The shop's `products` table has neither `description` nor `published_at`, so run this script on `shop` first. Another table with a text column and a date/time column needs no such change.

```sql
ALTER TABLE products
  ADD description NVARCHAR(400) NOT NULL DEFAULT '',
      published_at DATETIME2 NOT NULL DEFAULT '2026-12-01T09:00:00';
GO

UPDATE products SET description = 'Two-person tent, 2.1 kg', published_at = '2026-12-01T09:00:00' WHERE name = 'Trail tent';
UPDATE products SET description = 'Compact folding burner', published_at = '2026-12-02T09:00:00' WHERE name = 'Camp stove';
UPDATE products SET description = '300 lumens, USB charging', published_at = '2026-12-04T09:00:00' WHERE name = 'Headlamp';
```

### 1. Opt `products` in

BifrostQL only publishes tables you opt in, so add one rule to `BifrostQL:Metadata` in `appsettings.json` (see [Metadata rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax)). The rule names the table first, then lists [metadata keys](/BifrostQL/reference/metadata-keys/) inside braces:

```text
dbo.products { feed-timestamp: published_at; feed-title: name; feed-body: description; feed-link: https://shop.example/products/{id} }
```

If a feed rule is invalid, the host still starts, but this database's whole API refuses requests until you fix it: GraphQL returns HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.`, and the log names the table, key, and reason.

### 2. Add a token store

Skip this step if your host signs callers in with JWTs and they send `Authorization: Bearer`; call `app.UseAuthentication()` before `app.UseBifrostFeeds()` in step 3 instead. A reader that only takes a URL, like Miniflux in step 5, needs the token store.

BifrostQL ships no built-in token store, so add a reader entry to `appsettings.json` without its secret and save `FeedTokens.cs`:

```json
"FeedTokens": [
  { "Reader": "miniflux", "Tables": "products" }
]
```

```csharp
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Server.Feeds;

/// <summary>
/// One token per reader (FeedTokens: Reader, Tables, Token), of which only the
/// hash is kept. A token reaches the host through its environment
/// (FeedTokens__0__Token), never a file.
/// </summary>
public sealed class FeedTokens : IFeedCredentialStore
{
    private readonly List<(byte[] Hash, FeedCredential Credential)> _tokens = [];

    public FeedTokens(IConfigurationSection tokens)
    {
        foreach (var entry in tokens.GetChildren())
        {
            var reader = entry["Reader"] ?? throw new InvalidOperationException("FeedTokens entry without a Reader.");
            var token = entry["Token"] ?? throw new InvalidOperationException($"Reader '{reader}' has no Token.");
            var tables = entry["Tables"] ?? throw new InvalidOperationException($"Reader '{reader}' has no Tables.");
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, reader)], authenticationType: "feed"));
            _tokens.Add((SHA256.HashData(Encoding.UTF8.GetBytes(token)),
                new FeedCredential(principal, tables.Split(','), Enabled: true)));
        }
    }

    public Task<FeedCredential?> ResolveAsync(string token, CancellationToken cancellationToken)
    {
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        FeedCredential? found = null;
        foreach (var (hash, credential) in _tokens)
        {
            if (CryptographicOperations.FixedTimeEquals(presented, hash))
                found = credential;
        }
        return Task.FromResult(found);
    }
}
```

### 3. Mount the endpoint and run

Register `FeedTokens` (omit that line if you skipped step 2), call `AddBifrostFeeds`, and mount `UseBifrostFeeds` before `UseBifrostQL` in `Program.cs`. Feed options live in code with no `appsettings.json` section, and `UseBifrostFeeds` does nothing unless `AddBifrostFeeds` ran.

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Feeds;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));

builder.Services.AddSingleton<IFeedCredentialStore>(new FeedTokens(config.GetSection("FeedTokens")));
builder.Services.AddBifrostFeeds(new FeedOptions
{
    Title = "Shop products",
    Link = "https://shop.example/",
    Author = "Shop",
    Description = "New in the shop",
});

var app = builder.Build();
app.UseBifrostFeeds();
app.UseBifrostQL();
await app.RunAsync();
```

Make a long random `<token>` with `openssl rand -hex 32`, pass it through the environment, and start the host:

```bash
FeedTokens__0__Token='<token>' dotnet run --urls http://127.0.0.1:5440
```

To take a reader's access away in this sample, remove or change its entry and restart the host.

At startup, `UseBifrostFeeds()` logs a `Warning` under `BifrostQL.Server.Feeds`:

```text
Syndication feed HTTP endpoint is ENABLED at prefix '/feeds'. This exposes an authenticated data front door; ensure Bearer auth and/or the feed credential store are trusted. Query-string ?token= credentials leak into access logs.
```

### 4. Verify with `curl`

Check that anonymous requests fail closed. Without a credential, the feed returns a bare `401` with `WWW-Authenticate: Bearer`, `Content-Length: 0`, and no body:

```bash
curl -i http://127.0.0.1:5440/feeds/products.atom
```

Now send the token in `Authorization: Bearer`:

```bash
curl -i -H 'Authorization: Bearer <token>' http://127.0.0.1:5440/feeds/products.atom
```

You get an Atom 1.0 feed starting with Headlamp:

```text
HTTP/1.1 200 OK
Content-Type: application/atom+xml; charset=utf-8
Cache-Control: private, no-cache
ETag: "..."
Last-Modified: Fri, 04 Dec 2026 09:00:00 GMT

<?xml version="1.0" encoding="utf-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <id>urn:uuid:...</id>
  <title>Shop products</title>
  <updated>2026-12-04T09:00:00Z</updated>
  <author>
    <name>Shop</name>
  </author>
  <link rel="self" href="https://shop.example/feeds/products.atom" />
  <link rel="alternate" href="https://shop.example/" />
  <entry>
    <id>urn:uuid:a7ca2d1e-f0ae-5c0d-9d0c-09a59533abb5</id>
    <title>Headlamp</title>
    <updated>2026-12-04T09:00:00Z</updated>
    <link rel="alternate" href="https://shop.example/products/3" />
    <content type="html">300 lumens, USB charging</content>
  </entry>
  <!-- Camp stove, Trail tent -->
</feed>
```

### 5. Subscribe in Miniflux and add a product

Readers like Miniflux subscribe with a URL, so point it at `http://127.0.0.1:5440/feeds/products.atom?token=<token>` (see the `?token=` caution in [How readers get in](#how-readers-get-in)). The run command in step 3 listens on `127.0.0.1` only, so a reader in a container can't reach it. To let a remote or containerized reader poll the feed, the host must listen on an address the reader reaches, behind HTTPS, which opens it to that network.

When Miniflux refreshes and sends back the `ETag` in `If-None-Match`, an unchanged feed returns `304 Not Modified`. Now Mia adds a product to `shop`:

```sql
INSERT INTO products (name, price, description, published_at)
VALUES ('Trekking poles', 45.00, 'Carbon, pair', SYSUTCDATETIME());
```

On its next poll, Miniflux gets `200 OK` and shows Trekking poles.

## How readers get in

Empty or multi-segment paths (`/feeds/`, `/feeds/a/b`) return `404` before sign-in, and methods besides `GET` or `HEAD` return `405` with `Allow: GET, HEAD`. Every other request checks credentials before looking up a table or running a query.

For token and unauthenticated callers, an unknown table, an uncovered table, and a wrong token all get the same bare `401` across `GET`, `HEAD`, and both formats; a caller signed in with a JWT gets `404` for an unknown table. A table is covered when it's on the token's list, so token callers can't probe tables outside their list.

- **Signed-in Bearer JWT (preferred)**: Configure host auth ([Authentication](/BifrostQL/guides/authentication/)) and call `app.UseAuthentication()` before `app.UseBifrostFeeds()`; calling it with auth disabled stops startup. BifrostQL reads the user ID, tenant, and roles from `HttpContext.User`; no token list applies, and table rules decide access.
- **Scoped token (`IFeedCredentialStore`)**: When `HttpContext.User` isn't signed in, BifrostQL looks up a token in your store. An `Authorization: Bearer` header wins; when it's present, `?token=` isn't tried. Without a store, scoped-token requests return `401`.

:::caution[A query-string token leaks into access logs]
Intermediaries, browser history, access logs, and ASP.NET `Information` request logs record `?token=` URLs. Prefer `Authorization: Bearer` when your client supports it. BifrostQL's feed code never logs raw tokens in failure messages or ETags.
:::

<details>
<summary>IFeedCredentialStore contract and token rules</summary>

Your store implements `IFeedCredentialStore` and returns a `FeedCredential` or `null`:

```csharp
public interface IFeedCredentialStore
{
    Task<FeedCredential?> ResolveAsync(string token, CancellationToken cancellationToken);
}

public sealed record FeedCredential(
    ClaimsPrincipal Principal,
    IReadOnlyCollection<string> AllowedTables,
    bool Enabled,
    DateTimeOffset? ExpiresAt = null);
```

A `Principal` with no usable identity claims, empty `AllowedTables`, `Enabled = false`, or `ExpiresAt <= DateTimeOffset.UtcNow` returns `401`, just like `null`. Your store owns token comparison (`FeedTokens` hashes each token with SHA-256 and checks every entry with `CryptographicOperations.FixedTimeEquals`).

</details>

## Entries, edits, and feed identity

Items sort newest-first by `feed-timestamp`, with the full primary key ascending as a tiebreak across single and composite keys. Each item gets a deterministic RFC-4122 v5 UUID from its full primary key and `feed-timestamp`.

- **Same-timestamp edit**: Changing a title, body, or link keeps the entry ID and changes the `ETag`, so revalidating readers get `200 OK`. Whether a reader redraws an entry it already saved depends on that reader.
- **Timestamp change**: Moving `feed-timestamp` creates a new entry ID. In Miniflux, the edited item then stands beside the old one; other readers decide for themselves. Treat `feed-timestamp` as a publish date to avoid duplicates.

Each table gets its own Atom `<id>` (`urn:uuid:...`), `<link rel="self">` on `FeedOptions.Link`'s scheme and host, and `<link rel="alternate">` pointing to `FeedOptions.Link`, while every table shares `FeedOptions.Title`. Put your base URL in `feed-link`, because BifrostQL never builds a host from the incoming request. Templates expand matching `{column}` placeholders in one pass, so a `{other_column}` value in a row stays literal text.

Both writers escape XML characters in titles and bodies so row values can't break the feed markup. Even so, BifrostQL passes HTML in `feed-body` on to the reader unchanged in meaning. Some readers clean it, but don't count on that; clean the column before storing it if other people can write to it.

<details>
<summary>Edge cases: NULL values, relative links, and reverse proxies</summary>

- A `NULL` `feed-title` renders an empty `<title>` or empty placeholder.
- A `NULL` `feed-body` omits RSS `<description>` and Atom `<content>`.
- A `NULL` `feed-timestamp` or primary key returns `404`, and the server log says why.
- A non-absolute `FeedOptions.Link` makes Atom `<link rel="self">` relative.
- A proxy that strips a path prefix causes Atom `<link rel="self">` to omit that prefix.

</details>

## Caching and conditional GET

Every `200` and `304` response sends a strong `ETag` and `Last-Modified`. The `ETag` hashes the served feed text and the caller's claims (never the raw token); edits outside the returned page leave it unchanged.

Revalidate with `If-None-Match`:

```bash
curl -i -H 'Authorization: Bearer <token>' \
  -H 'If-None-Match: "<etag>"' \
  http://127.0.0.1:5440/feeds/products.atom
```

Only `If-None-Match` returns `304 Not Modified`, with the same headers and no body. `If-Modified-Since` alone always returns `200 OK`, because edits don't have to move `feed-timestamp`.

Two tenants never share an `ETag` even on identical bytes, while two tokens for the same principal share one. Empty feeds send `Last-Modified: Thu, 01 Jan 1970 00:00:00 GMT` and a stable `ETag`, so unchanged empty feeds return `304`.

BifrostQL sets `Cache-Control` before sign-in, so `401` responses carry the same header:

| Request | `Cache-Control` |
|---|---|
| Without `?token=` | `private, no-cache` (clients may cache a copy, but must revalidate) |
| With `?token=` | `private, no-store` (clients and shared caches must not store it) |

## Who sees which rows

Feed reads enforce GraphQL's row rules: tenant isolation keeps tenants separate, soft-delete filters hide deleted rows, and policies enforce table, row, and column access ([Authorization Policies](/BifrostQL/guides/authorization/)).

In `shop`, `orders` splits across the `west` and `east` regions, though it has no date/time column yet. To publish a tenant-filtered table like `orders`, add a date/time column for `feed-timestamp` alongside the tenant filter, and attach `LocalAuthClaims.Tenant` (`"bifrost:tenant"`) with `"west"` or `"east"` to the `ClaimsPrincipal` in `FeedCredential`. A `west` token then sees only `west` orders and gets a distinct `ETag` from `east`.

If a policy denies reads on a column used by `feed-title` or `feed-body` (`policy-actions: read`), the whole feed returns `404` for both Bearer and scoped-token callers, and the server log says why.

## Reference

### Metadata keys

Every feed table needs a single or composite primary key, and columns used by `feed-title`, `feed-body`, or `feed-link` can't carry `encrypt` metadata.

| Key | Required | Purpose |
|---|---|---|
| `feed-timestamp` | yes | Opt-in date/time column that dates and orders items. Valid types are `date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamptz`, Postgres `timestamp with/without time zone`, and `timestamp` (not on SQL Server, where it's a row version); `time` is refused. |
| `feed-title` | yes | Title column name or `{column}` template (`Product: {name}`); a bare name refers to a column. |
| `feed-body` | yes | Column rendered as RSS `<description>` or Atom `<content type="html">`. |
| `feed-link` | no | Per-item link template, or literal text without `{...}`. |

### Options

Pass a second callback to `AddBifrostFeeds` to change the route prefix or pick a target GraphQL endpoint; on multi-endpoint hosts, omitting `Endpoint` stops startup with an error:

```csharp
builder.Services.AddBifrostFeeds(feedOptions, endpoint =>
{
    endpoint.RoutePrefix = "/feeds";
    endpoint.Endpoint = "/graphql";
});
```

| Option | Type | Default | Effect |
|---|---|---|---|
| `FeedOptions.Title` | `string` | required | Sets the RSS and Atom `<title>`. |
| `FeedOptions.Link` | `string` | required | Sets RSS `<link>`, Atom `<link rel="alternate">`, and the Atom self-link host. |
| `FeedOptions.Author` | `string` | required | Sets Atom `<author><name>` (RFC 4287 §4.1.1). |
| `FeedOptions.Description` | `string?` | `null` | Sets optional RSS `<description>`. |
| `FeedOptions.MaxItems` | `int` | `50` | Caps items per request; requested `limit` clamps here. |
| `FeedOptions.DefaultItems` | `int` | `20` | Sets default page size when `limit` is omitted, clamped to `MaxItems`. |
| `FeedEndpointOptions.RoutePrefix` | `string` | `"/feeds"` | Sets the feed route prefix. |
| `FeedEndpointOptions.Endpoint` | `string?` | `null` | Selects the target GraphQL endpoint on multi-endpoint hosts. |

### Routes and query parameters

| Route | Format and table |
|---|---|
| `/feeds/products` | Negotiated from `Accept`, defaulting to RSS 2.0. |
| `/feeds/products.rss` | RSS 2.0 for `products`. |
| `/feeds/products.atom` | Atom 1.0 for `products`. |
| `/feeds/dbo.products.rss` | RSS 2.0 for `products` in `dbo`. |

Table names are case-insensitive. When two schemas share a name, qualify it as `schema.table` in both URLs and `AllowedTables`, because a bare shared name matches neither table. Explicit `.rss` or `.atom` wins; otherwise `Accept: application/atom+xml` selects Atom, and anything else returns RSS 2.0 (never `406`). `HEAD` returns the same status and headers as `GET` with no body.

| Parameter | Meaning |
|---|---|
| `since` | Lower-bound date and time (use ISO-8601, such as `2026-12-04T00:00:00Z`), normalized to UTC; strictly older items drop. |
| `limit` | Non-negative page size (such as `1`), clamped to `MaxItems`. |

Malformed or overflowing `since` or `limit` values (such as negative numbers) return `400` for Bearer callers and covered scoped tokens.

<details>
<summary>RSS 2.0 and Atom 1.0 element mapping</summary>

| Element | RSS 2.0 (`application/rss+xml; charset=utf-8`) | Atom 1.0 (`application/atom+xml; charset=utf-8`) |
|---|---|---|
| Feed title | `<channel><title>` | `<feed><title>` |
| Feed id | none | `<id>urn:uuid:...</id>` |
| Feed link | `<channel><link>` | `<link rel="self">`, `<link rel="alternate">` |
| Feed description / author | `<channel><description>` | `<feed><author><name>` |
| Feed updated | `<lastBuildDate>` (RFC 1123 UTC) | `<updated>` (RFC 3339 UTC; `1970-01-01T00:00:00Z` if empty) |
| Item id | `<guid isPermaLink="false">` | `<id>urn:uuid:<guid></id>` |
| Item title | `<title>` | `<title>` |
| Item timestamp | `<pubDate>` (RFC 1123 UTC) | `<updated>` (RFC 3339 UTC) |
| Item link | `<link>` | `<link rel="alternate">` |
| Item body | `<description>` | `<content type="html">` |

</details>

### Status codes

| Caller | Valid feed request | Unknown, non-feed, or ambiguous table | Policy-denied or read error | Bad `since` or `limit` |
|---|---|---|---|---|
| Unauthenticated or invalid token | `401` | `401` | `401` | `401` |
| Scoped token (table not on its list) | `401` | `401` | `401` | `401` |
| Scoped token (table on its list) | `200` | `401` | `404` | `400` |
| Signed-in Bearer (`HttpContext.User`) | `200` | `404` | `404` | `400` |

### Invalid feed rules

When a feed rule is invalid, the server log names the table, key, and reason:

- A missing `feed-timestamp` logs `feed-* metadata requires a non-empty feed-timestamp column to opt the table into publication`.
- A column of type `time` logs `feed timestamps must be date/time-typed`.
- A missing `feed-body` logs `a feed requires a non-empty body column`.

## Related

- [Authentication](/BifrostQL/guides/authentication/): JWT Bearer, OIDC, and local auth for `HttpContext.User`.
- [Authorization Policies](/BifrostQL/guides/authorization/): table, row, column, and tenant policies on feeds.
- [Metadata Key Reference: Feed](/BifrostQL/reference/metadata-keys/#feed): all `feed-*` metadata keys.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): how non-GraphQL endpoints share row rules and auth.
- [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/): building a custom protocol endpoint.
