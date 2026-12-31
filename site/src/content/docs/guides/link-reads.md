---
title: "Link Reads: A Row Read by a Link, Without Sign-In"
description: "Let someone with no account open one record from an emailed link: link-read on a view keyed by a secret token, link-paths for the page, exact constant-time matching, rate limiting and the security notes."
---

A link read lets a person with no account and no sign-in open one record from a link you sent them, such as an invoice from an invoice email. They see what one view exposes for one secret value, and nothing else of the database.

Two metadata keys turn it on:

| Key | Where | What it does |
|---|---|---|
| `link-read: <column>` | a table or view | A caller with no sign-in may read the object's rows whose `<column>` equals the value the request presents, exactly. |
| `link-paths: /i/, /e/` | `:root` | With auth on, the login gate lets a `GET` or `HEAD` under these path prefixes through without sign-in, so a hosted single-page app can serve its page there. |

Both are in the [metadata key reference](/BifrostQL/reference/metadata-keys/).

## Worked example: an invoice link

Store a random token with each invoice, and make a view that holds only what the client should see:

```sql
ALTER TABLE invoices ADD link_token varchar(64) NOT NULL DEFAULT encode(gen_random_bytes(32), 'hex');
CREATE UNIQUE INDEX invoices_link_token ON invoices (link_token);

CREATE VIEW invoice_link AS
  SELECT i.id, i.number, i.issued_on, i.total, c.name AS client_name, i.link_token AS token
  FROM invoices i JOIN clients c ON c.id = i.client_id
  WHERE i.status IN ('sent', 'paid');            -- a draft's or a void's token reads nothing

CREATE VIEW invoice_link_files AS
  SELECT f.id, i.link_token AS token, f.attachment
  FROM invoice_files f JOIN invoices i ON i.id = f.invoice_id
  WHERE i.status IN ('sent', 'paid');
```

Mark the views, and open `/i/` for the page:

```
:root { link-paths: /i/ }
public.invoice_link { link-read: token }
public.invoice_link_files { link-read: token }
public.invoice_link_files.attachment { storage: `provider:s3;bucket:invoice-files` }
```

The email links to `https://app.example.com/i/#<token>`. With `UseBifrostSpa`, `/i/` serves your app's shell to a browser with no session. Put the token in the fragment (after `#`): a browser never sends the fragment to the server, so it stays out of request logs, proxy logs and APM traces. `/i/<token>` works too, but then every log that records request paths holds the token. The page reads the token from its URL and asks:

```graphql
query Invoice($token: String!) {
  invoice_link(filter: { token: { _eq: $token } }) {
    data { number issued_on total client_name }
  }
  invoice_link_files(filter: { token: { _eq: $token } }) {
    data { id }
  }
}
```

and downloads a file by the same token and the file row's `id`:

```graphql
query File($token: String!, $id: String!) {
  _fileDownload(table: "invoice_link_files", column: "attachment", link: $token, id: $id) {
    originalName contentType accessUrl
  }
}
```

`id` names the row when the token alone names more than one (here, an invoice with several files). It is the object's single key column, or else its column named `id`, since a view has no key. When the token names one row, leave `id` out.

## What a link caller may do

A caller with no sign-in is a *link caller*. Its GraphQL request is answered only when it is a link read:

- **One query.** No mutation or subscription, and no introspection.
- **Root fields are link objects.** Each root field is a `link-read` object's list field, or `_fileDownload`, at most four of them (`BifrostLinkOptions.MaxRootFields`). Aggregates (`<table>Aggregate`), pivots, history and every other root field are refused.
- **The object's own columns.** A link read takes `filter`, `limit` and `sort`, and selects `data { … }` columns, `total`, `offset` and `limit` only. `offset`, `_primaryKey`, joins, `_agg`, `_can` and computed fields are refused.
- **An exact value.** The `filter` has exactly one predicate on the link column: an `_eq` with a string of at least 32 characters. It may be ANDed with plain predicates on the object's other columns. `_neq`, `_in`, `_contains`, `_like`, an `or` anywhere, a relationship filter, `_search`, `_primaryKey` and a second predicate on the link column are refused. The rule is checked after variables are bound, so a value passed as a variable is held to it too.

Anything else answers **401** with one constant message, `This request is not permitted without sign-in.`, whatever refused it. A value that matches nothing is not refused: it answers an empty list (or `null` from `_fileDownload`), so a wrong token and a right one take the same path.

No tenant filter, auto-filter or policy applies to a link read: the caller has no tenant, claims or roles. That is why model load refuses `link-read` on an object that carries `tenant-filter` or `auto-filter`, and on a column that is not a string. Every other row filter still applies, and the request's own module arguments (`_includeDeleted`, `_onlyDeleted`) are ignored: a `soft-delete` object's deleted rows read nothing through their link, and neither does a row your own filter transformer hides (a transformer that needs the caller's identity refuses the read). The view decides what the link shows.

A **signed-in** caller (including one whose identity projects to an empty context) reads a `link-read` object only through a `policy-actions` line of the object's own that lists `read` (see [Authorization Policies](/BifrostQL/guides/authorization/)), and then only with a grant that line names. An object with no policy lines, or with lines that list no actions (column denies only), is refused to every signed-in caller with `ACCESS_DENIED`, so staff do not read every client's link rows through it by accident. Read the underlying tables instead.

That refusal holds for the `policy-admin-role` too, and under `:root { policy-default: deny }`: a link object never takes the empty-actions admin bypass that other tables keep, because its rows are every account's links. It holds on writes as well, and on every surface that asks the policy (GraphQL reads, aggregates, `_fileDownload`, history, the schema listings), whatever filter modules a profile composes. To let staff read a link view, open it to them by name:

```
main.invoice_link { link-read: token; policy-actions: read[support] }
```

The admin role then reads it as well, since the admin bypass covers a listed action's grants.

## How the value is matched

The database finds the rows with `column = @value`, a bound parameter. BifrostQL then compares each row's stored value with the presented one, exactly and in constant time: both are hashed with SHA-256 and the digests compared with `CryptographicOperations.FixedTimeEquals`. If any row's value is not byte-for-byte the presented one, or no row comes back, the read answers no rows and a `total` of 0. This catches what a collation lets `=` match: a value that differs only in case (SQL Server's default collations, MySQL, a `NOCASE` column) or in trailing spaces.

The database's own lookup is an index search, and its time is not constant. The defences against guessing are the value's size (at least 32 characters, which should be random: 32 random bytes as hex is 64), and the rate limit below.

## Rate limiting

With auth on, a GraphQL request the login gate lets through without sign-in counts against a per-address limit: 60 a minute by default. The next one answers **429** with `Retry-After`. Each request holds at most four lookups, so one address can try at most 240 values a minute. Signed-in requests and link-page `GET`s do not count. Tune it by registering your own options before `AddBifrostQL`:

```csharp
builder.Services.AddSingleton(new BifrostLinkOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), MaxRootFields = 2 });
```

The address is `HttpContext.Connection.RemoteIpAddress`: an IPv4 address, or an IPv6 address's /64, since one host commonly holds a whole /64. A site that is given a /48 or /56 still has many /64 budgets, so the value's randomness remains the real defence. Behind a reverse proxy, run `UseForwardedHeaders` first, or every client shares the proxy's budget. `PermitLimit = 0` turns the limit off; then rely on your host's or proxy's rate limiting. With auth off there is no login gate, so this limit does not run, and you rely on the host's.

## Link pages and the login gate

`link-paths` prefixes start and end with `/` (`/i/`). Model load refuses `/` alone, an empty or dot segment, `\`, `%`, `?`, `#` and a space. Only `GET` and `HEAD` pass. The GraphQL endpoint and the playground are never covered, even under a prefix. Any other route under a prefix (yours, or a BifrostQL mount such as OData or MCP) does pass without sign-in for `GET`, so choose a prefix only your link pages use. The GraphQL endpoint lets an anonymous `POST` through only as a possible link read, and only when the model has a `link-read` object.

Every response to a link page, and to a link caller's GraphQL request, carries `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. The page's URL holds the token, so it must not be cached or sent on to a site the page links to.

Link reads are served by the single-database host (`AddBifrostQL` / `UseBifrostQL`), with either login gate scope. With `BifrostAuthGateScope.BifrostRoutes` the host's own routes are not gated anyway, and `link-paths` only adds the headers.

## Security notes

- **The token is the only secret.** Anyone who has the link reads what the view shows, until the token changes. Treat it like a password: random, at least 32 bytes, unique per record.
- **Rotate a token by updating the column.** The old link reads nothing from the next request on. There is no cache to clear.
- **Put only what the link should show in the view.** The view is the whole boundary: a column it selects is readable by whoever holds the link. Filter the view to the states a link may see (a draft's or a void's token reads nothing).
- **Never mark a table that has the tenant column.** Model load refuses it. Mark a view over it that leaves the tenant column out.
- **BifrostQL never logs the value.** It is a bound parameter, never SQL text. A link request's GraphQL errors are logged by code and path only, since a validation error can quote the literal it rejected. With auth off, if any object on the host is marked `link-read`, every anonymous error is logged by code and path only. Your host's request log is yours: ASP.NET Core's request logging, proxies and APM tools record paths. Keep the token in the URL's fragment (`/i/#<token>`), which is never sent; if it must be in the path, keep `Microsoft.AspNetCore.Hosting.Diagnostics` above `Information` and filter `/i/` out of every other log.
- **Revoke a link by changing its token, or by deleting the row.** A soft-deleted row reads nothing through its link.
- **A link read is not a write.** Every write by a link caller is refused (401).
