---
title: "Admin Portal with a Role-Gated Raw SQL Console"
description: "Build one admin portal with two surfaces: a curated GraphQL admin for support staff and a role-gated, read-only, row-capped raw SQL console for on-call."
---

:::note[Simulated case study]
Brightline Bookings is fictional; the configuration, roles, and queries are real. This walkthrough pairs a curated admin with a raw SQL console in one deployment, the two ends of the BifrostQL spectrum: the **shaped application API** and the **raw SQL escape hatch** — and why you'd want both, fenced differently.
:::

## The situation

Brightline Bookings runs scheduling software for tour operators. One SQL Server database, one BifrostQL endpoint, one React admin portal. But two very different audiences use "admin":

- **Support staff (about a dozen people).** They fix customer bookings all day: reschedule, refund, merge duplicate customers. They should only ever see the world through the application's rules — soft-deleted rows stay hidden, cancelled bookings can't be un-cancelled by editing a status string, and every change is attributed.
- **On-call engineers (two people).** At 2 a.m., when a support ticket says "the totals on invoice 8841 don't add up," they need to *investigate* — join across tables in ways no one anticipated, check for orphaned rows, compare against the audit trail. They need SQL, and they need it read-only.

Historically the engineers used SSMS against production with a shared password. Nobody was happy about that: no attribution, no row limits, no timeouts, and a copy of the production credentials on every laptop.

**Constraints:**

1. One portal, one login system. Which sections you see depends on your roles.
2. Support staff can never reach raw SQL: the server refuses the call.
3. The SQL console is SELECT-only, capped, time-boxed, and authenticated per user.
4. Support-side mutations must respect soft delete and audit columns even when a support agent edits "directly."

## The plan

| Constraint | BifrostQL feature |
|------------|-------------------|
| One login, role-based sections | [Local auth](/BifrostQL/guides/authentication/) `roles` column → `AppIdentity.Roles` |
| Curated admin | Shaped GraphQL API + [embeddable editor](/BifrostQL/guides/embedded-editor/) |
| Soft delete & audit enforced server-side | `soft-delete`, `populate:` [metadata rules](/BifrostQL/reference/configuration/) |
| Raw SQL, fenced | `_rawQuery` with `raw-sql-role`, `raw-sql-timeout`, `raw-sql-max-rows` |

The curated admin and the SQL console are separate surfaces, and the server decides who gets which. The raw SQL field rejects callers without the role, so the support build of the UI has nothing to hide.

## Walkthrough

### 1. One server, both surfaces

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=db;Database=Brightline;User Id=brightline_api;Password=xxx"
  },
  "Bifrost": {
    "RootKey": "<base64-encoded-32-byte-key>"
  },
  "BifrostQL": {
    "Path": "/graphql",
    "DisableAuth": true,
    "Playground": "/graphiql",
    "Provider": "sqlserver",
    "Metadata": [
      ":root { user-audit-key: user_id; }",
      "dbo.app_users { visibility: hidden; }",
      "dbo.bookings  { soft-delete: deleted_at; soft-delete-by: deleted_by; }",
      "dbo.customers { soft-delete: deleted_at; soft-delete-by: deleted_by; }",

      "dbo.*.created_on { populate: created-on; }",
      "dbo.*.created_by { populate: created-by; }",
      "dbo.*.updated_on { populate: updated-on; }",
      "dbo.*.updated_by { populate: updated-by; }",

      "dbo.customers { label: full_name; }",
      "dbo.tours     { label: title; }",

      ":root { raw-sql: enabled; raw-sql-role: oncall-engineer; raw-sql-timeout: 30; raw-sql-max-rows: 5000; generic-table: disabled; max-query-rows: 500; }"
    ]
  }
}
```

The connection to `db` is encrypted and its certificate validated — the defaults.
If that server's certificate is internally issued and this host cannot verify it,
fix the trust store rather than reaching for
[`TrustServerCertificate`](/BifrostQL/reference/configuration/#trustservercertificate),
which would leave the connection interceptable by anyone on the path.

`DisableAuth: true` is what a local-auth-only host sets: `BindStandardConfig` refuses to start without either it or a `JwtSettings` section, and this host has no OIDC provider to put in `JwtSettings`. It turns off BifrostQL's built-in login gate, so `Program.cs` below gates `/graphql` itself. `Bifrost:RootKey` is the base64-encoded 32-byte key that seals the MFA secrets.

BifrostQL serves every table unless a metadata rule says otherwise, so `dbo.app_users { visibility: hidden; }` takes the sign-in table out of the GraphQL schema; no role can query or mutate its email addresses, password hashes, or roles. Signing in still works because it reads `dbo.app_users` directly and doesn't go through GraphQL, which means you manage accounts and roles outside this API in a migration, a script, or your own administration tool. Keep in mind that `_rawQuery` isn't covered by `visibility: hidden` because raw SQL reads whatever the database login can read, so the on-call role can read `dbo.app_users` too and should go only to people you trust with it.

The last rule configures raw SQL and query caps:

- `raw-sql: enabled` exposes a single extra query field, `_rawQuery(sql: String!, params: JSON, timeout: Int): [JSON]!`.
- `raw-sql-role: oncall-engineer` — callers without that role get an authorization error, regardless of what UI they're using. (If you don't set it, the default required role is `bifrost-raw-sql`.)
- `raw-sql-timeout: 30` (default `30` seconds) and `raw-sql-max-rows: 5000` (default `1000` rows) bound the blast radius of any query. `raw-sql-timeout` is an upper bound: a caller's per-query `timeout` argument can request a shorter limit (like `20`), but any value above `raw-sql-timeout` is clamped to it, and `0` or a negative value falls back to the 30-second default. No more accidental table-scan-at-2-a.m. holding locks for ten minutes. A query that matches more than `raw-sql-max-rows` rows fails with an error instead of returning a page that looks complete; add a `LIMIT`/`TOP` to page through it.
- `max-query-rows: 500` caps rows returned by normal GraphQL queries (default `10000`; an omitted `limit` returns `100` rows).
- Raw SQL is **SELECT-only**. The server rejects text that is not a single `SELECT` (on SQL Server it parses the T-SQL to check), then runs it inside a transaction that is always rolled back. On PostgreSQL and MySQL that transaction is `READ ONLY`, and SQLite runs it with `PRAGMA query_only`, so the database itself refuses a write the text check cannot see, such as a `SELECT` calling a function that deletes rows. The engineers investigate through SQL; they *fix* through the application API like everyone else, which keeps every write inside the audit and soft-delete rules.

Wire local authentication and BifrostQL in `Program.cs`:

```csharp
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<IRootKeyProvider>(
    ConfigRootKeyProvider.FromBase64(builder.Configuration["Bifrost:RootKey"]!));
builder.Services.AddSingleton<IDataEncryptionKeyStore>(
    new FileDataEncryptionKeyStore("/var/lib/bifrost/keys"));

builder.Services.AddBifrostLocalAuth(
    builder.Configuration.GetConnectionString("bifrost")!,
    options => options.MfaKeyRef = "config:mfa");

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseAuthentication();
app.UseBifrostLocalAuth();

// DisableAuth is true, so UseBifrostQL() installs no login gate; gate /graphql here.
app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/graphql"),
    branch => branch.Use(async (ctx, next) =>
    {
        if (ctx.User.Identity?.IsAuthenticated != true)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        await next();
    }));

app.UseBifrostQL();
await app.RunAsync();
```

Dialect packages don't register themselves, so the `DbConnFactoryResolver.Register` line comes before anything that opens the database; see [Connect a database](/BifrostQL/getting-started/connect-a-database/). `app_users.roles` holds a delimited list (e.g. `support` or `support,oncall-engineer`), which local auth parses into `AppIdentity.Roles`. `AddBifrostLocalAuth` defaults to the `app_users` table and `roles` column, requires a TOTP second factor by default (set `options.RequireMfa = false` to opt out), and expects `UseAuthentication()` before `UseBifrostLocalAuth()` and `UseBifrostQL()`; see [Authentication](/BifrostQL/guides/authentication/) for column overrides and session options.

### 2. The support admin: application API only

The support section is the [embeddable editor](/BifrostQL/guides/embedded-editor/) plus a handful of bespoke screens. The server applies these rules to every support request:

- **"Delete" is soft.** When a support agent deletes a duplicate customer, the server sets `deleted_at`/`deleted_by` instead of removing the row — and every subsequent query silently excludes it. The agent doesn't know or care.
- **Attribution can't be skipped.** `created_by`/`updated_by` are populated from the session identity by the `populate` rules: an insert or update overwrites any client-supplied value, and an update drops a client-supplied `created_*` value, so no request payload can spoof them.
- **The status quo is queryable.** A bespoke "today's refunds" screen is just a filtered query against the same endpoint:

```graphql
{
  bookings(
    filter: { status: { _eq: "refunded" }, updated_on: { _gt: "2026-07-06" } }
    sort: [updated_on_desc]
    limit: 50
  ) {
    data {
      booking_id
      status
      total
      updated_by
      customers { full_name }
    }
  }
}
```

The response nests the joined `customers` object under each row in `data`:

```json
{
  "data": {
    "bookings": {
      "data": [
        {
          "booking_id": 4102,
          "status": "refunded",
          "total": 240.0,
          "updated_by": "support-14",
          "customers": { "full_name": "Elena Park" }
        }
      ]
    }
  }
}
```

Support users *can* open the GraphQL endpoint directly with their own session — and that's fine. The API **is** the security boundary. Anything they can do with cURL is exactly what they can do in the UI, because the rules live in the metadata, not the front end.

### 3. The ops console: `_rawQuery` behind a role

The ops section is one page: a textarea, a run button, and a results grid. The GraphQL call:

```graphql
query Investigate($sql: String!, $params: JSON) {
  _rawQuery(sql: $sql, params: $params, timeout: 20)
}
```

```json
{
  "sql": "SELECT b.booking_id, b.total, SUM(bl.qty * bl.unit_price) AS line_total FROM dbo.bookings b JOIN dbo.booking_lines bl ON bl.booking_id = b.booking_id WHERE b.invoice_no = @invoice GROUP BY b.booking_id, b.total HAVING b.total <> SUM(bl.qty * bl.unit_price)",
  "params": { "invoice": "8841" }
}
```

`_rawQuery` returns a list of name-keyed JSON rows, so the console renders whatever comes back without knowing the shape in advance. Parameters go through `params` — the console never string-interpolates user input into SQL. `RawSqlExecutor` prefixes each parameter name with `@` when missing, so SQL Server, PostgreSQL, MySQL, and SQLite all use `@name` placeholders in the SQL text and bare keys (such as `"invoice"`) in `params`.

The React side is deliberately boring — a fetch with credentials and a table:

```tsx
async function runSql(sql: string, params: Record<string, unknown>) {
  const res = await fetch('/graphql', {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      query: 'query($sql: String!, $params: JSON) { _rawQuery(sql: $sql, params: $params, timeout: 20) }',
      variables: { sql, params },
    }),
  });
  const { data, errors } = await res.json();
  if (errors) throw new Error(errors[0].message);
  return data._rawQuery as Record<string, unknown>[];
}
```

What happens when a support agent somehow reaches this page (bookmark, mistyped role check, malice)? The server rejects the call because the `oncall-engineer` role check runs in the resolver. Hiding the nav item in React only simplifies navigation.

The console needs to surface two server errors from `errors[0].message` — a missing role (an unauthenticated request instead returns `"Authentication required to execute raw SQL queries."`) and a query that exceeds `raw-sql-max-rows`:

```json
{
  "errors": [
    {
      "message": "User does not have the required role 'oncall-engineer' to execute raw SQL queries."
    }
  ]
}
```

```json
{
  "errors": [
    {
      "message": "The query returned more than 5000 rows (raw-sql-max-rows). Narrow it, or add a LIMIT/TOP."
    }
  ]
}
```

### 4. Routing the two sections

```tsx
import { Editor } from '@standardbeagle/edit-db';
import '@standardbeagle/edit-db/style.css';

export default function AdminPortal({ user }: { user: Session }) {
  return (
    <Routes>
      <Route path="/admin/*" element={<Editor uri="/graphql" uiPath="/" />} />
      {user.roles.includes('oncall-engineer') && (
        <Route path="/ops" element={<SqlConsole />} />
      )}
    </Routes>
  );
}
```

`uiPath` is the editor's own starting route (`/` or `/<table>`), not the host's mount prefix: passing `/admin` would open a table named `admin`. To deep-link `/admin/orders`, strip the prefix first, as [Router integration](/BifrostQL/guides/embedded-editor/#router-integration) shows. Both sections share the same session cookie and `/graphql` endpoint. The difference between the rooms is a role the server checks.

### 5. What replaced SSMS-with-a-shared-password

| Before | After |
|--------|-------|
| Shared production credentials on laptops | Individual logins; DB credentials only on the server |
| No per-user tracking | Every request authenticated as an `AppIdentity`; mutations stamp `*_by` columns (log `_rawQuery` at the host layer if you need a raw SQL query log) |
| Unbounded queries | 30 s timeout, 5,000-row cap |
| Accidental writes possible | SELECT-only validation |
| All-or-nothing access | Role on the user row |

The engineers stopped resenting the guardrails, because investigation queries are 99% of what they did in SSMS anyway. For the 1% (an actual data fix), the shaped API's mutations — with audit trail — are the *better* tool.

## What we didn't have to build

- A second "admin API" for support (the shaped GraphQL API is it)
- A query-runner service with its own auth and limits
- Client-side enforcement of soft delete / audit rules (server metadata owns them)
- A role system (one delimited column on `app_users`)

## Where to go deeper

- [Configuration reference](/BifrostQL/reference/configuration/) — all `raw-sql-*` and soft-delete properties
- [Authorization policies](/BifrostQL/guides/authorization/#worked-example-seven-application-guards-as-metadata) — moving finer role checks into metadata (HostedSpa shows `_dbSchema`, `_grants`, and `_can` driving UI controls while server-side policy remains the enforcement boundary)
- [Mutations](/BifrostQL/guides/mutations/) — the write path support staff use
- [Module System](/BifrostQL/guides/modules/) — how the soft-delete and audit transformers compose
- Next case study: [Multi-tenant field-service SaaS](/BifrostQL/case-studies/multi-tenant-saas/)
