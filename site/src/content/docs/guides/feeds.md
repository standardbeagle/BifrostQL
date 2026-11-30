---
title: "Publish SQL Tables as RSS 2.0 and Atom 1.0 Feeds"
description: "Expose SQL tables as opt-in RSS 2.0 and Atom 1.0 feeds in BifrostQL with required feed metadata keys, scoped tokens, ETag caching, and tenant isolation."
---

BifrostQL can publish any table as an RSS 2.0 or Atom 1.0 syndication feed—such as a changelog, a blog, or an audit stream—over an opt-in HTTP endpoint mounted on its own branch (default `/feeds`). Reads execute through `IQueryIntentExecutor`, so tenant isolation, soft-delete, and policy scope apply unskippably, and identity is projected through the shared `IBifrostAuthContextFactory`.

The feed endpoint is off until the host calls `AddBifrostFeeds`. A host that never calls `AddBifrostFeeds` registers nothing and `UseBifrostFeeds` is a no-op. Enabling it logs a startup warning under the `BifrostQL.Server.Feeds` category.

## Opt a table into feed publication

A table becomes a feed by declaring `feed-*` schema metadata in `BifrostQL:Metadata` (for example in `appsettings.json`; see [Metadata rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax)). Declaring `feed-timestamp` opts the table into feed publication, and model load requires non-empty `feed-timestamp`, `feed-title`, and `feed-body` keys on every opted-in table. Only `feed-link` is optional.

```text
main.posts { feed-timestamp: published_at; feed-title: title; feed-body: body; feed-link: https://feeds.example.test/posts/{slug} }
```

| Metadata key | Required | Purpose |
|---|---|---|
| `feed-timestamp` | yes | The date/time column that dates each item and orders the feed newest-first. Declaring it opts the table into feed publication. It must hold a point in time: `date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamp`, `timestamptz`, or Postgres's `timestamp with time zone` / `timestamp without time zone`. A `time` column (time of day only) is refused. |
| `feed-title` | yes | A title column on the table, or a `{column}` template (e.g. `Post: {title}`). A bare name with no `{…}` is treated as a column name. |
| `feed-body` | yes | The column whose value becomes the RSS `<description>` or Atom `<content type="html">`. |
| `feed-link` | no | A per-item link, usually an absolute-URL template such as `https://feeds.example.test/posts/{slug}`. A value with no `{…}` is literal text. |

Additional load-time validation rules:

- **Primary key required.** A feed table must define at least one primary-key column (single or composite) so item GUIDs and stable tiebreak ordering can identify rows.
- **No field-encrypted columns.** Columns referenced by `feed-title`, `feed-body`, or `feed-link` cannot carry `encrypt` metadata; model load rejects field-encrypted columns on a feed.
- **Null row values.** A `NULL` `feed-title` column renders an empty `<title>` element (or substitutes an empty string for that placeholder in a template). A `NULL` `feed-body` column omits the RSS `<description>` or Atom `<content>` element for that item. A `NULL` placeholder in `feed-link` substitutes an empty string, and omitting `feed-link` omits the item `<link>`. A `NULL` `feed-timestamp` or primary-key value fails closed for the request (logged server-side and returned as `404`).

Templates expand only `{column}` placeholders that match columns on the table, in a single pass. A row value that itself contains `{another_column}` stays literal text and is not re-expanded.

**Absolute links / base URL.** Feed readers dereference `<link>`/`<id>` out of band, so item links should be absolute. Put the site's base URL directly in the `feed-link` template (`https://feeds.example.test/posts/{slug}`); the feed itself does not synthesize a host from the request. The feed-level `<link>`/`<id>` come from `FeedOptions.Link` (below), also an absolute URL you supply.

## Register and mount

`AddBifrostFeeds` takes a `FeedOptions` (presentation and bounds) and a mounting callback; `UseBifrostFeeds` mounts the branch.

```csharp
using BifrostQL.Server;
using BifrostQL.Server.Feeds;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostFeeds(
    new FeedOptions
    {
        Title = "Example Feed",
        Link = "https://feeds.example.test/",
        Author = "Example Operator",
        Description = "Latest posts",
        MaxItems = 50,
        DefaultItems = 20,
    },
    o =>
    {
        o.RoutePrefix = "/feeds";
        o.Endpoint = "/graphql";
    });

var app = builder.Build();

// If the host accepts Bearer tokens, run authentication BEFORE UseBifrostFeeds.
app.UseAuthentication();
app.UseBifrostFeeds();
app.UseBifrostQL();

await app.RunAsync();
```

### `FeedOptions`

| Property | Type | Default | Required | Effect |
|---|---|---|---|---|
| `Title` | `string` | — | yes | Channel/feed `<title>` in RSS and Atom. |
| `Link` | `string` | — | yes | Absolute feed self/site URL emitted as RSS `<link>`, Atom `<id>`, and Atom `<link rel="self">`. |
| `Author` | `string` | — | yes | Feed-level author name emitted as Atom `<author><name>` (required by RFC 4287 §4.1.1). |
| `Description` | `string?` | `null` | no | RSS `<description>`. When `null`, RSS falls back to `Title`. Atom has no equivalent element. |
| `MaxItems` | `int` | `50` | no | Server-side ceiling on items returned per request. A requested `limit` is clamped to this bound. |
| `DefaultItems` | `int` | `20` | no | Page size used when the caller sends no `limit`. Clamped to `MaxItems`. |

### `FeedEndpointOptions`

| Property | Type | Default | Required | Effect |
|---|---|---|---|---|
| `Enabled` | `bool` | `false` (`true` via `AddBifrostFeeds`) | no | Controls whether `UseBifrostFeeds` mounts the feed branch. |
| `RoutePrefix` | `string` | `"/feeds"` | no | Path prefix where the feed endpoint listens. |
| `Endpoint` | `string?` | `null` | multi-endpoint hosts | Registered GraphQL endpoint path whose cached model and connection feed reads resolve against. `null` selects the single registered endpoint. |

`FeedOptions.Title`, `Link`, `Description`, and `Author` are operator-supplied channel metadata rather than row data, and the writers still XML-escape them. `MaxItems` and `DefaultItems` are the only bounds: a caller's requested `limit` is clamped under `MaxItems`, so no request can widen the page.

With multiple registered endpoints, set `Endpoint` explicitly. `UseBifrostFeeds()` refuses to start (`InvalidOperationException`) when it is unset with several endpoints registered, or names a path no endpoint is registered under, rather than start and fail every request.

When `UseBifrostFeeds()` mounts an enabled endpoint, it emits a startup `Warning` under logger category `BifrostQL.Server.Feeds`:

```text
Syndication feed HTTP endpoint is ENABLED at prefix '/feeds'. This exposes an authenticated data front door; ensure Bearer auth and/or the feed credential store are trusted. Query-string ?token= credentials leak into access logs.
```

## URL, query, and format behavior

A feed is served at `<prefix>/<table>`, with an optional format suffix:

| Route | Result |
|---|---|
| `/feeds/posts` | Format-negotiated (see below), default RSS 2.0. |
| `/feeds/posts.rss` | RSS 2.0 explicitly. |
| `/feeds/posts.atom` | Atom 1.0 explicitly. |
| `/feeds/public.posts.rss` | The `posts` table of schema `public`. |

`<table>` is the table's DB name or GraphQL name, case-insensitive. Qualify it as `schema.name` when two schemas define a table with that name: a bare name two schemas share names neither table and is a not-found.

**Format negotiation** is deterministic: an explicit `.rss`/`.atom` suffix wins; otherwise an `Accept` header naming `application/atom+xml` selects Atom; otherwise RSS 2.0 is the default. An unrecognized `Accept` header falls through to RSS rather than returning `406`.

### Elements emitted per format

| Element | RSS 2.0 (`application/rss+xml; charset=utf-8`) | Atom 1.0 (`application/atom+xml; charset=utf-8`) |
|---|---|---|
| Feed title | `<channel><title>` from `FeedOptions.Title` | `<feed><title>` from `FeedOptions.Title` |
| Feed link / id | `<channel><link>` from `FeedOptions.Link` | `<feed><id>` and `<link rel="self" href="...">` from `FeedOptions.Link` |
| Feed description / author | `<channel><description>` from `FeedOptions.Description` (falls back to `Title`) | `<feed><author><name>` from `FeedOptions.Author` |
| Feed updated | `<channel><lastBuildDate>` (RFC 1123 UTC of newest item; omitted when empty) | `<feed><updated>` (RFC 3339 UTC of newest item, or `1970-01-01T00:00:00Z` when empty) |
| Item id | `<guid isPermaLink="false">` (RFC-4122 v5 UUID) | `<id>urn:uuid:<guid></id>` |
| Item title | `<title>` from expanded `feed-title` | `<title>` from expanded `feed-title` |
| Item timestamp | `<pubDate>` (RFC 1123 UTC) | `<updated>` (RFC 3339 UTC) |
| Item link | `<link>` from expanded `feed-link` (omitted if unset) | `<link rel="alternate" href="...">` (omitted if unset) |
| Item body | `<description>` from `feed-body` (omitted if `NULL`) | `<content type="html">` from `feed-body` (XML-escaped; omitted if `NULL`) |

**Query parameters** (both optional, both bounded):

| Param | Meaning |
|---|---|
| `since` | ISO-8601 lower bound; items strictly older are dropped. Normalized to UTC regardless of the offset. |
| `limit` | Requested page size (non-negative integer), clamped under `MaxItems`. |

A malformed or overflowing `since` or `limit` (such as a negative value or a 29-digit `limit`) returns `400`. Only `GET` and `HEAD` are served; any other method is `405` with an `Allow: GET, HEAD` header. `HEAD` returns the identical status, content-type, length, and validators with no body.

Items are ordered newest-first by `feed-timestamp`, with the full primary key appended ascending as a deterministic tiebreak, so rows sharing a timestamp (including composite-key tables) order stably across requests. Each item id is a deterministic RFC-4122 v5 GUID derived from the complete primary key plus the timestamp, stable across processes and providers; a null key or timestamp fails closed rather than emitting an item with an ambiguous identity.

### Verify the endpoint

Request an Atom feed with a Bearer token:

```bash
curl -i -H "Authorization: Bearer $TOKEN" \
  "https://feeds.example.test/feeds/posts.atom?limit=2"
```

```text
HTTP/1.1 200 OK
Content-Type: application/atom+xml; charset=utf-8
Cache-Control: private
ETag: "9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08"
Last-Modified: Mon, 01 Jun 2026 12:00:00 GMT

<?xml version="1.0" encoding="utf-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <id>https://feeds.example.test/</id>
  <title>Example Feed</title>
  <updated>2026-06-01T12:00:00Z</updated>
  <author>
    <name>Example Operator</name>
  </author>
  <link rel="self" href="https://feeds.example.test/" />
  <entry>
    <id>urn:uuid:7b9e6c1a-4f3d-5a8b-9c2e-1d0b9a7c6e50</id>
    <title>Hello Feeds</title>
    <updated>2026-06-01T12:00:00Z</updated>
    <link rel="alternate" href="https://feeds.example.test/posts/hello-feeds" />
    <content type="html">First post body</content>
  </entry>
</feed>
```

Re-request with the returned `ETag` to verify conditional GET:

```bash
curl -i -H "Authorization: Bearer $TOKEN" \
  -H 'If-None-Match: "9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08"' \
  "https://feeds.example.test/feeds/posts.atom?limit=2"
```

```text
HTTP/1.1 304 Not Modified
Cache-Control: private
ETag: "9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08"
Last-Modified: Mon, 01 Jun 2026 12:00:00 GMT
```

## Identity: Bearer vs a host-owned revocable token

The feed authenticates before any model lookup, planning, cache evaluation, or rendering, so an unauthenticated request gets the identical `401` for every single-segment table name and existence is never leaked before the gate. Two identity paths are accepted:

- **Bearer (preferred).** Identity is read from `HttpContext.User` and projected by the shared `IBifrostAuthContextFactory` (subject → user id, tenant claim → tenant id, roles → roles). Run `UseAuthentication` before `UseBifrostFeeds`.
- **`?token=` query credential (or unvalidated Bearer token).** For readers that cannot send a host-validated JWT. BifrostQL ships no built-in token store. The host mints, revokes, expires, and rotates tokens behind `IFeedCredentialStore`. A deployment that only accepts host-validated Bearer tokens registers no store, and every scoped-token request then fails closed. The store owns the constant-time, anti-enumeration token comparison; the feed never logs or retains raw secret material. An unknown, revoked, disabled, expired, or empty-allow-list token fails closed with the same `401`.

:::caution[A query-string token leaks into access logs]
A `?token=` value is recorded by intermediaries and access logs. Prefer `Authorization: Bearer`, which takes precedence when both are present. Every response to a query-token request is served `Cache-Control: private, no-store` so a shared cache never retains it; Bearer responses are `Cache-Control: private`.
:::

### Implementing `IFeedCredentialStore`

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

`Principal` is a candidate identity that `FeedAuthenticator` projects through `IBifrostAuthContextFactory`; a principal that projects to an empty user context fails closed with `401`. `AllowedTables` lists the feed tables the token may read (an empty collection fails closed). Setting `Enabled` to `false` or setting `ExpiresAt` to a time at or before `DateTimeOffset.UtcNow` produces the same `401` as returning `null`.

```csharp
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Server.Feeds;

public sealed class HashFeedCredentialStore : IFeedCredentialStore
{
    private readonly IReadOnlyList<(byte[] TokenHash, FeedCredential Credential)> _entries;

    public HashFeedCredentialStore(IReadOnlyList<(byte[] TokenHash, FeedCredential Credential)> entries)
        => _entries = entries;

    public Task<FeedCredential?> ResolveAsync(string token, CancellationToken cancellationToken)
    {
        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        FeedCredential? matched = null;

        // Scan every entry in constant time so unknown and known tokens do not differ by timing.
        foreach (var (expectedHash, credential) in _entries)
        {
            if (CryptographicOperations.FixedTimeEquals(presentedHash, expectedHash))
                matched = credential;
        }

        return Task.FromResult(matched);
    }
}
```

Register your store in DI. `FeedAuthenticator` resolves it when it is first constructed, so the order relative to `AddBifrostFeeds` does not matter:

```csharp
// entries: your (SHA-256 token hash, FeedCredential) pairs, loaded from wherever you keep them.
builder.Services.AddSingleton<IFeedCredentialStore>(new HashFeedCredentialStore(entries));
builder.Services.AddBifrostFeeds(feedOptions, o => o.RoutePrefix = "/feeds");
```

A scoped token's allow-list entries use the same names as the route, and they are checked against the table the route resolves to, not the route text. An entry naming a bare name two schemas share covers neither table, and a token for `public.posts` reaches `public.posts` by any spelling of it but never `internal.posts`.

### Status codes by caller class

| Caller | Unknown / non-feed / ambiguous table | Uncovered feed table | Policy-denied read or internal read error | Malformed `since` or `limit` |
|---|---|---|---|---|
| Unauthenticated (no credential, or invalid/revoked/expired token) | `401` | `401` | `401` | `401` |
| Scoped token (`IFeedCredentialStore`) | `401` | `401` | `404` (on a covered table) | `401` on uncovered routes; `400` on a covered table |
| Bearer (`HttpContext.User`) | `404` | n/a (unscoped) | `404` | `400` |

Every `401` response is byte-identical on the wire: a bare `401` with `WWW-Authenticate: Bearer`, `Content-Length: 0`, and no body across `GET`, `HEAD`, and both formats. Unauthenticated and scoped-token callers therefore cannot probe which tables exist outside their allow-list. An authenticated Bearer caller receives `404` for an unknown, non-feed, or ambiguous table, so table existence is visible to authenticated Bearer principals; a read denied by policy or any Bifrost-internal read error maps to that same sanitized `404`, with full detail logged server-side only. Non-`GET`/`HEAD` requests return `405` before authentication, and empty or multi-segment paths (such as `/feeds/` or `/feeds/a/b`) return `404` before authentication.

## Caching semantics (conditional GET)

Each response carries a strong `ETag` and a `Last-Modified` derived only from the authorized, transformer-filtered result set plus the request representation (format + a token-free identity partition). A matching `If-None-Match` (or `If-Modified-Since` when `If-None-Match` is absent) yields `304 Not Modified` with the validator still present and no body.

- **Cross-tenant non-reuse.** The validator folds an identity partition, so two different principals never share an `ETag` even on byte-identical content: tenant A's validator cannot let tenant B revalidate, and a shared cache cannot serve A's representation to B.
- **Token-free.** The partition is derived from projected claims rather than the raw feed token, so two different tokens mapping to the same principal produce the same `ETag` (cache-shareable), while different principals never collide.

An empty authorized result set uses a fixed deterministic `Last-Modified` (Unix epoch) and a stable `ETag`, so polling an unchanged empty feed gets a deterministic `304` rather than a wall-clock value that defeats conditional GET.

## Safety: hostile content stays inert

Both writers serialize values through `XmlWriter`, which escapes `< > & "` unconditionally, with no CDATA and no string-spliced markup anywhere. A hostile row value — a title containing `</item></channel><script>…`, a body containing `]]>` — is emitted as inert escaped text and can never break out of its element. This holds for both the RSS and Atom writers and is asserted end-to-end by parsing the output with the .NET XML APIs and confirming the document structure is unchanged.

## Non-goals

The feed surface is deliberately minimal. It does not:

- implement **WebSub**/PubSubHubbub or any push/subscription protocol — it is a pull surface only;
- **aggregate** across tables or endpoints — one feed maps to one table;
- **sanitize** row HTML — values are escaped, not scrubbed; a body is emitted verbatim as escaped text (Atom `content type="html"`), and it is the publisher's responsibility that stored content is appropriate;
- expose any **write** path — feeds are read-only; there is no feed mutation, and reads still cross the full transformer pipeline.

## Related

- [Authentication](/BifrostQL/guides/authentication/) — configuring JWT Bearer, OIDC, and local authentication that feed `HttpContext.User`.
- [Authorization Policies](/BifrostQL/guides/authorization/) — table, row, and column policies enforced on feed reads.
- [Metadata Key Reference: Feed](/BifrostQL/reference/metadata-keys/#feed) — generated reference for all `feed-*` metadata keys.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) — how non-GraphQL front doors share the query pipeline and identity seam.
- [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/) — building custom front doors over `IQueryIntentExecutor` and `IBifrostAuthContextFactory`.
