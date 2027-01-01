---
title: "Admin Portal with a Role-Gated Raw SQL Console"
description: "Serve a curated GraphQL admin for support staff and a role-gated, SELECT-only raw SQL console for on-call engineers from one BifrostQL host."
---

At Brightline Bookings, **Sue** works support on bookings and customers, while **Omar** investigates production mismatches on call at 2 a.m. Both sign in to one BifrostQL host and work through a **shaped GraphQL API** (generated queries and mutations over named tables whose rules BifrostQL checks). Omar also gets `_rawQuery`, a role-gated `SELECT`-only field for ad-hoc SQL joins.

This walkthrough builds that BifrostQL host and the React portal's API calls and routes. Serving the built React files, managing session state, and building the SQL input box belong to your React app (the `HostedSpa` sample in [Example Projects](/BifrostQL/getting-started/examples/) shows how to serve a SPA from the same host). If you also need tenant isolation across shared tables, see [Multi-tenant field-service SaaS](/BifrostQL/case-studies/multi-tenant-saas/).

:::note[Simulated case study]
Brightline Bookings is fictional, while the configuration, roles, queries, and server responses are real.
:::

## The two tiers and their boundaries

Brightline's support team (about a dozen people) needs soft delete (stamping a row deleted instead of removing it) and server-side audit stamps on configured tables. The two on-call engineers previously used SSMS (SQL Server Management Studio) with a shared production password, which left credentials on laptops with no per-user attribution, timeouts, or row caps.

Moving both groups onto one BifrostQL host gives everyone an individual login, stamps GraphQL mutations with `*_by` columns, and puts raw SQL behind a role, a timeout, and a row cap. Engineers investigate through SQL and make data fixes through shaped GraphQL mutations. In this schema, `dbo.bookings` and `dbo.customers` carry the soft-delete and audit rules, while `dbo.booking_lines` has neither. BifrostQL doesn't write a per-user raw SQL query log out of the box, so log `_rawQuery` requests at the host layer if you need a record of which engineer ran which query.

Keep three boundaries in mind before wiring the host:

1. **Sign-in gates `/graphql`**: The `support` role isn't checked anywhere, so every signed-in person can write every table that the API serves unless a policy narrows it. To restrict tables or mutations by role, or to stop support staff from un-canceling a canceled booking, add `policy-actions` or `policy-write-when: status <> 'cancelled'` from [Authorization policies](/BifrostQL/guides/authorization/#worked-example-seven-application-guards-as-metadata) (or enforce transitions in a state machine).
2. **A server role gates `_rawQuery`**: The resolver checks the `oncall-engineer` role claim on every request. Hiding `/ops` in React tidies navigation and adds no protection.
3. **Metadata rules cover configured GraphQL writes**: `soft-delete` and `populate` apply to GraphQL writes only on tables with those rules and matching columns, and they don't cover SQL run outside BifrostQL.

## Before you start

Install `BifrostQL.Server` and `BifrostQL.SqlServer` in your ASP.NET Core project ([Connect a database](/BifrostQL/getting-started/connect-a-database/) covers PostgreSQL, MySQL, and SQLite). Create a host-writable folder at `/var/lib/bifrost/keys` for `FileDataEncryptionKeyStore` and generate a 32-byte base64 key for `Bifrost:RootKey`.

The walkthrough uses five SQL Server tables in the `Brightline` database:

```sql
CREATE TABLE dbo.app_users (
  id            INT IDENTITY PRIMARY KEY,
  email         NVARCHAR(256) NOT NULL UNIQUE,
  password_hash NVARCHAR(512) NOT NULL,
  display_name  NVARCHAR(200) NOT NULL,
  tenant_id     NVARCHAR(100) NULL,
  roles         NVARCHAR(200) NOT NULL
);

CREATE TABLE dbo.customers (
  customer_id INT IDENTITY PRIMARY KEY,
  full_name   NVARCHAR(200) NOT NULL,
  deleted_at  DATETIME2 NULL,
  deleted_by  NVARCHAR(100) NULL,
  created_on  DATETIME2 NULL,
  created_by  NVARCHAR(100) NULL,
  updated_on  DATETIME2 NULL,
  updated_by  NVARCHAR(100) NULL
);

CREATE TABLE dbo.tours (
  tour_id INT IDENTITY PRIMARY KEY,
  title   NVARCHAR(200) NOT NULL
);

CREATE TABLE dbo.bookings (
  booking_id  INT IDENTITY(4101,1) PRIMARY KEY,
  customer_id INT NOT NULL REFERENCES dbo.customers(customer_id),
  tour_id     INT NOT NULL REFERENCES dbo.tours(tour_id),
  invoice_no  NVARCHAR(50) NOT NULL,
  status      NVARCHAR(50) NOT NULL,
  total       DECIMAL(10, 2) NOT NULL,
  deleted_at  DATETIME2 NULL,
  deleted_by  NVARCHAR(100) NULL,
  created_on  DATETIME2 NULL,
  created_by  NVARCHAR(100) NULL,
  updated_on  DATETIME2 NULL,
  updated_by  NVARCHAR(100) NULL
);

CREATE TABLE dbo.booking_lines (
  booking_line_id INT IDENTITY PRIMARY KEY,
  booking_id      INT NOT NULL REFERENCES dbo.bookings(booking_id),
  qty             INT NOT NULL,
  unit_price      DECIMAL(10, 2) NOT NULL
);
```

Seed two users in `dbo.app_users`: Sue with `roles = 'support'` and Omar with `roles = 'support,oncall-engineer'` (see [Authentication](/BifrostQL/guides/authentication/) for password hashing and enrollment). Seed the sample rows so the responses below match (with `IDENTITY(4101,1)`, the second booking gets `booking_id = 4102`):

```sql
INSERT INTO customers (full_name) VALUES ('Elena Park'), ('Elena Parc');
INSERT INTO tours (title) VALUES ('Harbour walk');
INSERT INTO bookings (customer_id, tour_id, invoice_no, status, total, updated_on, created_by)
VALUES (1, 1, '8840', 'confirmed', 120, '2026-07-01', 'seed'),
       (1, 1, '8841', 'confirmed', 240, '2026-07-07', 'seed');
INSERT INTO booking_lines (booking_id, qty, unit_price) VALUES (4101, 2, 60), (4102, 2, 110);
```

### Split the database logins before configuring BifrostQL

`_rawQuery` doesn't pass through `visibility: hidden`, table policies, tenant filters, or soft-delete filters. It reads whatever SQL Server login BifrostQL connects with.

:::caution[Separate the API login from the sign-in login]
If you use one database login for both BifrostQL and local auth, every `oncall-engineer` can run `SELECT` against `dbo.app_users` (including password hashes) and the `_bifrost_auth_*` tables. `visibility: hidden` hides a table from shaped GraphQL and doesn't stop `_rawQuery`. Give BifrostQL a login that can access only the application tables (`brightline_api`), give local auth its own login (`brightline_signin`), and keep `dbo.app_users { visibility: hidden; }` as a second lock.
:::

Have a database administrator grant `brightline_api` its table rights and give `brightline_signin` the wider rights SQL Server needs for the first start:

```sql
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.bookings TO brightline_api;
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.customers TO brightline_api;
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.booking_lines TO brightline_api;
GRANT SELECT ON dbo.tours TO brightline_api;

GRANT SELECT, UPDATE ON dbo.app_users TO brightline_signin;
GRANT CREATE TABLE TO brightline_signin;
GRANT ALTER, SELECT, INSERT, UPDATE, DELETE ON SCHEMA::dbo TO brightline_signin;
```

Those initial `brightline_signin` grants aren't minimum rights. `ALTER` and the other rights on `SCHEMA::dbo` let `brightline_signin` change the business tables too, and SQL Server needs them so the host can create its `_bifrost_auth_*` tables for sessions, MFA (multi-factor authentication), lockouts, and audit records.

After the first start creates those tables, stop the host and narrow `brightline_signin` (`SELECT` and `UPDATE` on `dbo.app_users` stay):

```sql
REVOKE ALTER, SELECT, INSERT, UPDATE, DELETE ON SCHEMA::dbo FROM brightline_signin;
REVOKE CREATE TABLE FROM brightline_signin;

-- Run the GRANT statements this query prints:
SELECT 'GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.' + QUOTENAME(name) + ' TO brightline_signin;'
FROM sys.tables
WHERE name LIKE '[_]bifrost[_]auth[_]%';
```

Start the host again and sign-in works with the narrowed login. A later BifrostQL update that adds a sign-in table or column needs the wider rights once more for that start.

## Configure and wire the host

BifrostQL reads CSS-like metadata rules from `appsettings.json` to decide which tables, columns, and root fields exist. Put both connection strings and the metadata rules in `appsettings.json`:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=db;Database=Brightline;User Id=brightline_api;Password=xxx",
    "signin": "Server=db;Database=Brightline;User Id=brightline_signin;Password=xxx"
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

`"DisableAuth": true` doesn't leave `/graphql` open here. `BindStandardConfig` refuses to start without either `DisableAuth` or a `JwtSettings` section for OIDC (OpenID Connect), and a local-auth-only host has no OIDC provider, so `Program.cs` closes `/graphql` itself.

Keep `Bifrost:RootKey`, `/var/lib/bifrost/keys`, and both database passwords out of source control by supplying them through environment variables or a secret store. Back up both the root key and the key folder because losing either locks out everyone enrolled in MFA. Connections to `db` are encrypted and certificate-validated by default; if `db` uses an internal certificate, fix the trust store instead of setting [`TrustServerCertificate`](/BifrostQL/reference/configuration/#trustservercertificate), which leaves the connection open to interception.

A few settings shape how the portal and API behave:

- `"Playground": "/graphiql"` moves GraphiQL (the browser query page) off `/` so your React portal can own `/`.
- `dbo.app_users { visibility: hidden; }` removes the sign-in table from GraphQL as a second lock beside the separate database logins. Local auth reads `dbo.app_users` directly outside GraphQL, so you manage accounts and roles in migrations, scripts, or your own admin tool.
- `user-audit-key: user_id` tells BifrostQL to copy local auth's `user_id` claim (`app_users.id`) into `populate` and `soft-delete-by` columns.
- `label` picks each row's display column (`full_name`, `title`) in the [embeddable editor](/BifrostQL/guides/embedded-editor/), the React data-grid component that builds tables and forms from your GraphQL schema.
- `generic-table: disabled` turns off the generic table query field so callers query named tables only.

Now wire local authentication, the `/graphql` gate, and BifrostQL in `Program.cs`:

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
    builder.Configuration.GetConnectionString("signin")!,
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

Dialect packages don't register themselves, so `DbConnFactoryResolver.Register` must run before anything opens the database. `IRootKeyProvider` wraps the data encryption keys stored in `FileDataEncryptionKeyStore`, and `options.MfaKeyRef = "config:mfa"` names the key inside that store that encrypts TOTP (time-based one-time password) secrets.

`AddBifrostLocalAuth` uses the `signin` connection string, defaults to the `app_users` table and `roles` column, parses the delimited `roles` string into `AppIdentity.Roles`, and requires TOTP by default (set `options.RequireMfa = false` to opt out; see [Authentication](/BifrostQL/guides/authentication/) for column overrides and session options). Keep the middleware in the order shown above, and keep the `/graphql` path matching `BifrostQL:Path`. Changing a user's `roles` in `dbo.app_users` ends that user's existing sessions.

## Run and verify both tiers

Start the host:

```bash
dotnet run
```

Send an unauthenticated `POST` to `/graphql` first. The host gate rejects it with HTTP `401` and an empty body.

Next, sign in as Sue and as Omar using the local auth login, MFA enrollment, and TOTP confirmation endpoints in [Authentication](/BifrostQL/guides/authentication/). Use two browser profiles, or two cookie files with `curl`, because tabs in one profile share the session cookie. On first sign-in with MFA enabled, login answers HTTP `200` with `{"status":"mfa-enrollment-required","challenge":null,"expiresAt":null}`, and `/graphql` keeps returning `401` until you enroll and confirm the TOTP code.

With both sessions active, `POST` the same GraphQL request body to `/graphql` as each user to confirm the role split:

```json
{
  "query": "query CheckCount($sql: String!) { _rawQuery(sql: $sql) }",
  "variables": {
    "sql": "SELECT COUNT(*) AS n FROM dbo.bookings"
  }
}
```

- **As Sue (`support`)**, the server refuses the query for lacking the `oncall-engineer` role (the exact error payload is in the console section below).
- **As Omar (`support,oncall-engineer`)**, the server answers `{"data":{"_rawQuery":[{"n":2}]}}`.

Now test the database login boundary as Omar with count queries that return no sensitive data if the guard fails: run `SELECT COUNT(*) AS n FROM dbo.app_users` and `SELECT COUNT(*) AS n FROM dbo._bifrost_auth_mfa` through `_rawQuery`. Because BifrostQL runs as `brightline_api`, SQL Server refuses both and BifrostQL answers `"Permission denied: the database login this connection uses is not allowed to do this."` with `extensions.code` set to `PERMISSION_DENIED`.

## Support surface: shaped queries, soft delete, and audit stamps

Support staff work in the embeddable editor and custom screens over `/graphql`. Because the rules live in server metadata rather than the browser, a support agent who calls `/graphql` directly with their own session hits the exact same guardrails.

First, have Sue refund booking `4102`:

```graphql
mutation {
  bookings(update: { booking_id: 4102, status: "refunded" })
}
```

That update stamps `updated_on` from the server clock and stamps `updated_by` with Sue's `app_users.id` (`"1"`).

To build a screen listing bookings refunded and updated since a given time, query `bookings` with a filter and nested `customers`. Because `updated_on` is a date-and-time column, pass an ISO 8601 timestamp with a time component (a bare date like `"2026-07-06"` fails with `Expected type 'DateTime', found "2026-07-06"`):

```graphql
{
  bookings(
    filter: { status: { _eq: "refunded" }, updated_on: { _gt: "2026-07-06T00:00:00Z" } }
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

The response nests `customers` under each row:

```json
{
  "data": {
    "bookings": {
      "data": [
        {
          "booking_id": 4102,
          "status": "refunded",
          "total": "240.00",
          "updated_by": "1",
          "customers": { "full_name": "Elena Park" }
        }
      ]
    }
  }
}
```

In this shaped query, the decimal `total` arrives as a string (`"240.00"`), and `updated_by` holds the `app_users.id` of whoever changed the row last (Sue, `"1"`), regardless of who reads it.

When Sue deletes a duplicate customer, the `soft-delete` and `soft-delete-by` rules turn the delete into an update that stamps `deleted_at` and `deleted_by`:

```graphql
mutation {
  customers(delete: { customer_id: 2 })
}
```

The server answers `{"data":{"customers":1}}` (the affected row count) and keeps the row in SQL Server. Normal queries omit soft-deleted rows by default, though any caller who can query the table can pass `_includeDeleted: true` or `_onlyDeleted: true` to read them.

On tables with `created_*` or `updated_*` columns, GraphQL inserts and updates overwrite client-supplied values from the server clock or session identity, and updates drop any client-supplied `created_*` value. Those stamps record who created a row and who changed it last, rather than keeping a row-by-row edit history.

## On-call console: `_rawQuery` behind a role

`raw-sql: enabled` adds one root field: `_rawQuery(sql: String!, params: JSON, timeout: Int): [JSON]!`, where `timeout` is in seconds. When Omar investigates invoice 8841, he sends the SQL and variables to `/graphql`:

```graphql
query Investigate($sql: String!, $params: JSON) {
  _rawQuery(sql: $sql, params: $params, timeout: 20)
}
```

Variables:

```json
{
  "sql": "SELECT b.booking_id, b.total, SUM(bl.qty * bl.unit_price) AS line_total FROM dbo.bookings b JOIN dbo.booking_lines bl ON bl.booking_id = b.booking_id WHERE b.invoice_no = @invoice GROUP BY b.booking_id, b.total HAVING b.total <> SUM(bl.qty * bl.unit_price)",
  "params": { "invoice": "8841" }
}
```

The server returns a list of column-keyed JSON objects:

```json
{
  "data": {
    "_rawQuery": [
      {
        "booking_id": 4102,
        "total": 240,
        "line_total": 220
      }
    ]
  }
}
```

In this example, `_rawQuery` returns `total` and `line_total` as JSON numbers (`240`, `220`), while the shaped GraphQL query earlier returned `total` as `"240.00"`. Always pass user input through `params` as a GraphQL variable instead of interpolating strings into SQL. Writing an object literal inline in the query text is refused with `"Argument 'params' has invalid value. Expected type 'JSON'"`. BifrostQL adds a leading `@` when missing, so SQL Server, PostgreSQL, MySQL, and SQLite all use `@name` placeholders in SQL and bare keys like `"invoice"` in `params`.

In React, post with `credentials: 'include'` so the browser sends the session cookie, and check HTTP `401` before calling `res.json()` because the host login gate returns an empty body:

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
  if (res.status === 401) throw new Error('Sign in required.');
  const { data, errors } = await res.json();
  if (errors) throw new Error(errors[0].message);
  return data._rawQuery as Record<string, unknown>[];
}
```

### Read-only guard, limits, and errors

- **Single `SELECT` and rollback**: On SQL Server, BifrostQL parses the text as T-SQL to allow only a single `SELECT`, then runs it inside a transaction that always rolls back. Because SQL Server has no read-only transaction mode, the rollback undoes what the statement changed in the database rather than refusing it beforehand, and it can't undo effects outside the database; the database login's rights are the real limit. On other engines, PostgreSQL and MySQL run `_rawQuery` inside a `READ ONLY` transaction, and SQLite runs it with `PRAGMA query_only`.
- **Role claims only**: `_rawQuery` checks `AppIdentity.Roles` only. Permissions added by a custom grant resolver don't unlock `_rawQuery`, and holding `oncall-engineer` opens no extra tables in shaped GraphQL.
- **Clamped timeouts**: `raw-sql-timeout` caps the per-query `timeout` argument in seconds. A caller can ask for a shorter timeout (like `20`), while a value above `raw-sql-timeout`, `0`, or a negative value uses the configured limit.
- **Hard row cap**: A query that matches more rows than `raw-sql-max-rows` (such as 5,001 rows against a 5,000-row cap) fails with an error instead of returning a partial page, so narrow the query or add `TOP`/`LIMIT`.
- **Error shape**: Both missing-role and over-cap refusals carry `extensions.code` as `BIFROST_EXECUTION_ERROR` rather than a dedicated authorization code. Show `errors[0].message` to the user, and don't build application branching on the message text.

Missing role:

```json
{
  "errors": [
    {
      "message": "User does not have the required role 'oncall-engineer' to execute raw SQL queries.",
      "extensions": { "code": "BIFROST_EXECUTION_ERROR" }
    }
  ]
}
```

Row cap exceeded:

```json
{
  "errors": [
    {
      "message": "The query returned more than 5000 rows (raw-sql-max-rows). Narrow it, or add a LIMIT/TOP.",
      "extensions": { "code": "BIFROST_EXECUTION_ERROR" }
    }
  ]
}
```

<details>
<summary>Other raw SQL errors (write attempts and missing sessions)</summary>

- **Write or multi-statement SQL**: Non-`SELECT` statements fail validation before running. An `UPDATE` returns `SQL validation failed: Forbidden SQL keyword detected: UPDATE`, `SELECT ... INTO` returns `SQL validation failed: Forbidden SQL keyword detected: INTO`, and stacked statements like `SELECT 1; DELETE ...` return `SQL validation failed: Multiple SQL statements are not allowed. Only a single SELECT is permitted.`
- **Unauthenticated call**: On a host without the `/graphql` gate, an unauthenticated `_rawQuery` call returns `"Authentication required to execute raw SQL queries."`

</details>

## Wire the routes in React

Both sections share one session cookie and one `/graphql` endpoint. Serving the built React files from the same origin (see `HostedSpa` in [Example Projects](/BifrostQL/getting-started/examples/)), loading the signed-in `user` session state, and implementing the query box and results table inside `SqlConsole` (calling `runSql` above) live in your React app:

```tsx
import { Route, Routes } from 'react-router-dom';
import { Editor } from '@standardbeagle/edit-db';
import '@standardbeagle/edit-db/style.css';
import { SqlConsole } from './SqlConsole';

type Session = {
  roles: string[];
};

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

`uiPath` sets the editor's own starting route (`/` or `/<table>`), rather than the mount prefix; passing `/admin` tries to open a table named `admin`. Strip the prefix first to deep-link `/admin/bookings` ([Router integration](/BifrostQL/guides/embedded-editor/#router-integration)).

## Reference: metadata rules and defaults

| Metadata key | Value here | Default | Effect |
| --- | --- | --- | --- |
| `user-audit-key` | `user_id` | Not set | This key picks the identity claim copied into `populate` and `soft-delete-by` columns. |
| `visibility` | `hidden` | Visible | `hidden` removes a table from shaped GraphQL; local auth and `_rawQuery` bypass it. |
| `soft-delete` / `soft-delete-by` | `deleted_at` / `deleted_by` | Off | These keys turn GraphQL deletes into updates and omit deleted rows unless requested. |
| `populate` | `created-*`, `updated-*` | Off | `populate` stamps GraphQL writes on the server and drops client `created_*` values on updates. |
| `raw-sql` | `enabled` | Disabled | `enabled` adds the `_rawQuery` root field. |
| `raw-sql-role` | `oncall-engineer` | `bifrost-raw-sql` | The resolver requires this role claim in `AppIdentity.Roles` to run `_rawQuery`. |
| `raw-sql-timeout` | `30` | `30` s | This cap clamps the per-query `timeout` argument in seconds. |
| `raw-sql-max-rows` | `5000` | `1000` rows | `_rawQuery` returns an error when a query exceeds this row count. |
| `max-query-rows` | `500` | `10000` | This cap limits rows returned by shaped GraphQL queries; omitting `limit` returns `100` rows. |

## Related

- [Configuration reference](/BifrostQL/reference/configuration/): all `raw-sql-*`, `soft-delete`, and `populate` metadata keys.
- [Authorization policies](/BifrostQL/guides/authorization/#worked-example-seven-application-guards-as-metadata): per-table `policy-actions` and `policy-write-when` guards, plus how `HostedSpa` drives UI controls from server grants while keeping enforcement on the server.
- [Mutations](/BifrostQL/guides/mutations/): the GraphQL write path for support edits and on-call data fixes.
- [Module System](/BifrostQL/guides/modules/): how soft-delete and audit transformers compose in the pipeline.
- [Example Projects](/BifrostQL/getting-started/examples/): the `HostedSpa` sample for serving a React portal from the same BifrostQL host.
- [Multi-tenant field-service SaaS](/BifrostQL/case-studies/multi-tenant-saas/): adding tenant isolation across shared tables.
