---
title: "Web Admin Portal for a Legacy WPF SQL Server App"
description: "Add a browser admin portal beside a legacy WPF SQL Server app using BifrostQL metadata rules, audit columns, local auth, and @standardbeagle/edit-db."
---

:::note[Simulated case study]
Meridian Supply Co. is fictional, but the server wiring, metadata rules, SQL, and React component in this walkthrough are real and runnable. Meridian needs a browser admin for the SQL Server database its WPF client already uses.
:::

## The situation

Meridian Supply Co. is a regional industrial distributor. Their order-management system is a **WPF desktop app**, roughly ten years old, talking directly to a SQL Server database called `MeridianOps`. It works, and nobody wants to rewrite it.

The problem is everyone who *isn't* on the desktop app:

- The warehouse lead wants to correct inventory counts from a tablet on the floor.
- Accounting wants to fix billing addresses without filing a ticket to the two developers who still know the WPF codebase.
- The operations manager wants to look up orders from home.

The database (simplified):

```text
dbo.customers      (customer_id PK, name, billing_address, credit_limit, created_on, updated_on, updated_by*)
dbo.orders         (order_id PK, customer_id FK, status, order_date, total, created_on, updated_on, updated_by*)
dbo.order_lines    (order_line_id PK, order_id FK, product_id FK, qty, unit_price)
dbo.products       (product_id PK, sku, name, list_price, qty_on_hand, updated_by*)
dbo.sync_state     (internal replication bookkeeping — must never appear in any UI)
dbo.price_history  (append-only, written by a nightly job — read-only for humans)
```

*Nullable `updated_by` columns are added in step 3 for web actor attribution; existing WPF queries do not read or write them.

**Constraints:**

1. The WPF app keeps working, unchanged. No breaking changes to existing columns or stored procedures.
2. The web admin must not expose `sync_state` or `app_users`, and must not let anyone write to `price_history`.
3. Every edit made through the web must record who made it and when — the desktop app already maintains `created_on`/`updated_on`, and the web side has to keep that contract.
4. There are two developers. The admin site cannot become a third codebase to maintain.

## The plan

| Constraint | BifrostQL feature |
|------------|-------------------|
| No changes to the WPF client | [Schema generation](/BifrostQL/concepts/schema-generation/) reads the existing database as-is |
| Hide `sync_state` and `app_users`, protect `price_history` | [Metadata rules](/BifrostQL/reference/configuration/): `visibility: hidden`, `policy-actions: read` |
| Audit columns maintained | `populate: created-on` / `updated-on` / `updated-by` rules |
| Minimal new code | The [embeddable editor](/BifrostQL/guides/embedded-editor/) generates the UI from the schema |
| Who-did-what | [Local-user auth](/BifrostQL/guides/authentication/) against `dbo.app_users` and Bifrost's auth-state tables |

All database additions are additive and invisible to the WPF app:

- `dbo.app_users` for web logins (created by your migration and hidden from GraphQL explicitly).
- Nullable `updated_by` columns on editable tables that require actor attribution (`dbo.customers`, `dbo.orders`, `dbo.products`).
- Six Bifrost-owned local-auth state tables (`_bifrost_auth_sessions`, `_bifrost_auth_lockouts`, `_bifrost_auth_password_history`, `_bifrost_auth_audit`, `_bifrost_auth_mfa`, `_bifrost_auth_mfa_challenges`), provisioned automatically at startup by `AddBifrostLocalAuth` if absent and always hidden from GraphQL.

## Walkthrough

### 1. Stand up the API next to the database

Create a new ASP.NET Core project:

```bash
dotnet new web -n MeridianAdmin
cd MeridianAdmin
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.SqlServer
```

```csharp
// Program.cs
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.SqlServer;

// Dialect packages do not register themselves; register SQL Server before AddBifrostLocalAuth/AddBifrostQL.
DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

// Local auth requires a TOTP second factor by default; its secrets are sealed with
// field encryption, so the host supplies a 32-byte base64 root key and a durable data-key store.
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
app.UseBifrostLocalAuth();   // maps /auth/login, /auth/logout, /auth/session, /auth/password, /auth/mfa/*

// Because BifrostQL:DisableAuth is true for a local-auth-only host, UseBifrostQL()
// installs no login gate; refuse anonymous callers on /graphql and /graphiql here.
app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/graphql")
        || ctx.Request.Path.StartsWithSegments("/graphiql"),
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
app.UseBifrostSpa(spa => spa
    .AddExcludedPathPrefix("/auth")
    .AddExcludedPathPrefix("/graphiql"));

await app.RunAsync();
```

Two host prerequisites must be in place before starting `MeridianAdmin`:

1. **Supply `Bifrost:RootKey` (32-byte base64).** `ConfigRootKeyProvider.FromBase64` rejects a missing, malformed, or non-32-byte value at startup. Generate one and pass it via environment variable or your host's secret store (do not commit it to `appsettings.json`):

```bash
export Bifrost__RootKey="$(openssl rand -base64 32)"
```

2. **Provision a durable key directory.** Ensure `/var/lib/bifrost/keys` exists on persistent storage and is writable by the host account. `FileDataEncryptionKeyStore` stores wrapped data-encryption keys there so sealed TOTP secrets stay readable across restarts.

Deploy `MeridianAdmin` on an internal web server that can reach `ops-sql` (typically behind IIS or a reverse proxy terminating TLS) so the SPA, `/auth/*`, and `/graphql` share one origin.

Before writing any configuration, the team ran the `bifrost serve` CLI against the database to sanity-check what BifrostQL would generate:

```bash
bifrost serve --connection-string "Server=ops-sql;Database=MeridianOps;..."
```

That confirmed the FK relationships (`orders → customers`, `order_lines → orders/products`) were detected automatically, so joins and foreign-key navigation would work with no configuration.

### 2. Shape the API with metadata rules

All the constraints from the brief become declarative rules in `appsettings.json`:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=ops-sql;Database=MeridianOps;User Id=meridian_web;Password=xxx"
  },
  "BifrostQL": {
    "Path": "/graphql",
    "Playground": "/graphiql",
    "DisableAuth": true,
    "Provider": "sqlserver",
    "Metadata": [
      "dbo.sync_state { visibility: hidden; }",
      "dbo.app_users  { visibility: hidden; }",

      "dbo.price_history { policy-actions: read; }",

      "dbo.*.created_on { populate: created-on; }",
      "dbo.*.updated_on { populate: updated-on; }",
      "dbo.*.updated_by { populate: updated-by; }",

      "dbo.customers { label: name; }",
      "dbo.products  { label: name; }",

      ":root { raw-sql: disabled; generic-table: disabled; max-query-rows: 500; user-audit-key: user_id; }"
    ]
  }
}
```

`DisableAuth` is set to `true` because `BindStandardConfig` requires a `JwtSettings` section whenever `DisableAuth` is `false`, and this host has no OIDC provider. Running with `DisableAuth: true` relies on the `UseWhen` gate in `Program.cs` to block unauthenticated calls to `/graphql` and `/graphiql`.

The connection to `ops-sql` is encrypted and its certificate validated — the
defaults. If that server's certificate is internally issued and this host cannot
verify it, fix the trust store rather than reaching for
[`TrustServerCertificate`](/BifrostQL/reference/configuration/#trustservercertificate),
which would leave the connection interceptable by anyone on the path.

Reading the metadata rules top to bottom:

- **`sync_state` and `app_users` disappear** from the GraphQL schema. The API has no `sync_state` or `app_users` type, so no client can query them. BifrostQL automatically hides its own `_bifrost_auth_*` state tables, but `dbo.app_users` is an application-owned table and must be hidden explicitly so password hashes never enter the schema.
- **`price_history` becomes read-only.** Its policy lists only `read`, so every insert, update, and delete through the API is refused with a GraphQL error (`"Access denied by authorization policy."`, `extensions.code: "ACCESS_DENIED"`); the nightly job keeps writing to it directly over SQL, unaffected.
- **Audit columns are server-populated.** When an accountant fixes a billing address, BifrostQL stamps `updated_on` (UTC) and `updated_by` (from the authenticated user's `user_id` claim) on every insert and update. The client cannot supply or forge these values — the `populate` rules overwrite any client-supplied value, and an update drops any client-supplied `created_*` value. The desktop app's own writes are untouched; it was already setting `created_on` and `updated_on` itself.
- **`label:` rules** tell generated UIs which column names a row — so a foreign-key dropdown for `customer_id` shows customer names, not integers.
- **The `:root` rule turns off `_rawQuery` and `_table` and caps query size.** An omitted `limit` returns up to 100 rows by default; `max-query-rows: 500` caps any larger `limit` (and `limit: -1`) at 500 rows instead of the default 10,000 ceiling.

**SQL permissions for `meridian_web`:** run the host under a dedicated SQL login with `SELECT`, `INSERT`, `UPDATE`, and `DELETE` on the editable operational tables and the six `_bifrost_auth_*` tables, `SELECT` and `UPDATE` on `dbo.app_users` (`UPDATE` supports in-place password rehashing and `/auth/password`), and `SELECT` only on `dbo.price_history` with `DENY INSERT, UPDATE, DELETE ON dbo.price_history TO meridian_web;` for defense in depth. Grant `CREATE TABLE` in `MeridianOps` on first startup so `AddBifrostLocalAuth` can provision the six `_bifrost_auth_*` tables (or pre-create them with a DBA login and omit `CREATE TABLE`).

### 3. Add web logins and audit attribution

Run the additive migration against `MeridianOps`:

```sql
CREATE TABLE dbo.app_users (
    id            INT IDENTITY PRIMARY KEY,
    email         NVARCHAR(256) NOT NULL UNIQUE,
    password_hash NVARCHAR(500) NOT NULL,
    display_name  NVARCHAR(200) NOT NULL,
    tenant_id     NVARCHAR(50)  NULL,
    roles         NVARCHAR(400) NOT NULL DEFAULT ''
);
```

Add the nullable `updated_by` column to each editable table that requires actor attribution, and verify the columns exist (`dbo.*.updated_by { populate: updated-by; }` attaches only to tables that physically carry an `updated_by` column):

```sql
ALTER TABLE dbo.customers ADD updated_by NVARCHAR(128) NULL;
ALTER TABLE dbo.orders    ADD updated_by NVARCHAR(128) NULL;
ALTER TABLE dbo.products  ADD updated_by NVARCHAR(128) NULL;

SELECT TABLE_NAME, COLUMN_NAME
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_SCHEMA = 'dbo' AND COLUMN_NAME = 'updated_by';
```

No HTTP endpoint creates users. Seed the first user row with a password hash produced by ASP.NET Core's `PasswordHasher<string>` (from `Microsoft.AspNetCore.Identity`), passing the login email as the user argument:

```csharp
using Microsoft.AspNetCore.Identity;

var hash = new PasswordHasher<string>()
    .HashPassword("accounting@meridian.example", "ChangeMe!2026");
```

Insert the resulting hash into `dbo.app_users` (`LocalUserStore` verifies PBKDF2 hashes and rehashes outdated iteration counts in place on the first successful login). Because `dbo.app_users` matches `AddBifrostLocalAuth`'s default table and column names, step 1 only sets `MfaKeyRef`.

Because `RequireMfa` is `true` by default, first-time login enrolls a TOTP authenticator and subsequent logins verify a code:

1. **First login (unenrolled user):** `POST /auth/login` with `{ "login": "accounting@meridian.example", "password": "..." }` returns `200` `{"status":"mfa-enrollment-required","challenge":null,"expiresAt":null}` with an enrollment-only cookie. That cookie can call only `/auth/mfa/enroll`, `/auth/mfa/enroll/confirm`, and `/auth/logout`; GraphQL requests remain anonymous until enrollment completes.
2. **Enroll TOTP:** `POST /auth/mfa/enroll` with `{}` returns `{ "secret", "otpAuthUri", "expiresAt", "algorithm", "digits", "period" }` to scan into an authenticator app. `POST /auth/mfa/enroll/confirm` with `{ "code": "123456" }` activates MFA, returns ten single-use `recoveryCodes` once, revokes prior sessions, and sets a full session cookie.
3. **Subsequent logins (enrolled user):** `POST /auth/login` returns `200` `{"status":"mfa-required","challenge":"<ticket>","expiresAt":"..."}` with no cookie set. `POST /auth/mfa/verify` with `{ "challenge": "<ticket>", "code": "123456" }` (or `"recoveryCode"`) returns `204` and sets the full session cookie.

The WPF app never sees `dbo.app_users` or the `_bifrost_auth_*` tables. It authenticates the way it always has.

#### Verify auth, visibility, read-only policy, and attribution

Before opening the browser editor, verify each control from the terminal:

```bash
# 1. Anonymous request to /graphql must return 401 Unauthorized
curl -i -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -d '{"query":"{ __typename }"}'

# 2. After signing in (session cookie in cookies.txt), confirm sync_state, app_users,
#    and _bifrost_auth_* do not appear in the root query fields
curl -s -b cookies.txt -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -d '{"query":"{ __type(name: \"database\") { fields { name } } }"}'

# 3. Confirm billing-address edits stamp updated_on and updated_by
curl -s -b cookies.txt -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -d '{"query":"mutation { customers(update: { customer_id: 1, billing_address: \"420 Industrial Pkwy\" }) }"}'

curl -s -b cookies.txt -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -d '{"query":"{ customers(filter: { customer_id: { _eq: 1 } }) { data { customer_id billing_address updated_on updated_by } } }"}'
```

Confirm the read-back returns the updated `billing_address`, a current UTC `updated_on`, and `updated_by` matching the signed-in user's `app_users.id`. Sending any `insert`, `update`, or `delete` mutation against `price_history` with the same cookie must return HTTP `200` with an error of this shape (`data`, `locations` and `path` omitted):

```json
{
  "errors": [
    {
      "message": "Access denied by authorization policy.",
      "extensions": {
        "code": "ACCESS_DENIED"
      }
    }
  ]
}
```

### 4. Mount the embeddable admin UI

Create a Vite + React frontend and install `@standardbeagle/edit-db` alongside its peer dependency `@tanstack/react-query`:

```bash
npm install @standardbeagle/edit-db @tanstack/react-query
```

Build the Vite output into the ASP.NET Core host's `wwwroot/` directory so `app.UseBifrostSpa(...)` serves `/admin` from the same origin as `/graphql` and `/auth/*`. Same-origin hosting lets the browser send the session cookie automatically with no CORS configuration. During local Vite development, proxy `/graphql` and `/auth` to the ASP.NET host:

```ts
// vite.config.ts
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react-swc';

export default defineConfig({
  plugins: [react()],
  build: { outDir: '../wwwroot', emptyOutDir: true },
  server: {
    proxy: {
      '/graphql': 'http://localhost:5000',
      '/auth': 'http://localhost:5000',
    },
  },
});
```

Gate the route on `GET /auth/session`: render a login form on `401`, route to TOTP enrollment (`/auth/mfa/enroll` and `/auth/mfa/enroll/confirm`) on `200` `{"status":"mfa-enrollment-required"}`, and mount the editor once `GET /auth/session` returns the signed-in `AppIdentity` JSON. The editor view itself is one component:

```tsx
import { Editor } from '@standardbeagle/edit-db';
import '@standardbeagle/edit-db/style.css';

export default function Admin() {
  return (
    <div className="h-screen">
      <Editor uri="/graphql" uiPath="/" />
    </div>
  );
}
```

The [editor](/BifrostQL/guides/embedded-editor/) introspects the schema at runtime and renders every visible table: data grids with sorting/filtering/pagination, generated edit forms with validation, and foreign-key click-through (an order row links to its customer and its lines, because the FKs said so).

The editor renders what the step 2 rules left in the schema:

- `sync_state` and `app_users` never render — they are absent from the schema.
- `price_history` renders as a browsable grid, but its forms reject edits because the table's policy allows only `read`.
- `created_on` / `updated_on` / `updated_by` show as read-only values, not editable inputs.

When the warehouse lead asked for company colors, the team set two CSS variables in `@layer app-theme`:

```css
@layer editdb-theme, app-theme;

@layer app-theme {
  :root {
    --ui-primary: #1a5c3a;            /* Meridian green */
    --ui-primary-foreground: #ffffff;
  }
}
```

### 5. What about the desktop app?

The WPF app keeps its direct SQL connection and its own writes, unchanged. Both front ends share one source of truth — the database — and BifrostQL's audit rules keep web-side writes indistinguishable in shape from desktop-side writes (`created_on`/`updated_on` filled in either way).

The one coordination rule the team adopted: **schema changes are still owned by the desktop team**, and the web API picks them up automatically. When a `discontinued` bit was added to `products`, it appeared in the web admin's product form on the next app restart with zero web-side changes.

## Scope of the new code

Meridian avoided building a CRUD endpoint set per table, custom admin screens and validation forms, DTO mappers, a second audit-column implementation, or changes to the WPF application.

What Meridian built: one ASP.NET Core host (`Program.cs` and `appsettings.json`), a React login shell wrapping `@standardbeagle/edit-db`, the `dbo.app_users` table, nullable `updated_by` columns on editable tables, and the six `_bifrost_auth_*` state tables provisioned at startup.

## Where to go deeper

- [Metadata rule reference](/BifrostQL/reference/configuration/) — every property used above
- [Embeddable Data Editor](/BifrostQL/guides/embedded-editor/) — props, theming, custom fetchers
- [Authentication](/BifrostQL/guides/authentication/) — local auth options, OIDC if you'd rather use Microsoft 365
- Next case study: [Two admin sections — application API vs. raw SQL](/BifrostQL/case-studies/two-tier-admin/)
