---
title: "Authentication: Local Login, MFA, OIDC, and JWT"
description: "Configure BifrostQL authentication with local DB login, TOTP MFA, Microsoft 365 or Google OIDC, JWT bearer tokens, and per-request IGrantResolver grants."
---

BifrostQL supports three HTTP authentication paths: local DB-backed user login, OIDC providers (Microsoft 365 and Google), and raw JWT bearer tokens. Non-HTTP protocol adapters authenticate on their own wire protocols and project into the same identity model (see [Non-HTTP transports](#non-http-transports)). Every path produces the same provider-agnostic identity, which drives tenant isolation, audit column population, and any custom modules that depend on user context.

This guide covers identity — establishing *who* the caller is. What that identity may then read or write is a separate layer: see [Row and Column Authorization Policies](/BifrostQL/guides/authorization/).

## The shared identity contract

Every sign-in path produces an `AppIdentity`, so downstream security modules never need to know which provider authenticated the request.

`AppIdentity` carries:

| Field | Purpose |
|-------|---------|
| `Id` | Stable, provider-neutral user identifier |
| `Email` | User's email address, if known |
| `DisplayName` | Human-readable name, if known |
| `Provider` | Which provider produced the identity (`local`, `oidc:microsoft365`, `oidc:google`) |
| `TenantId` | Primary tenant identifier for tenant isolation, if the user belongs to one tenant |
| `OrgIds` | All organization/group identifiers the user belongs to |
| `Roles` | Roles granted to the user |
| `Permissions` | Fine-grained permissions granted to the user |
| `Grants` | Case-insensitive union of `Roles` and `Permissions` used by policy evaluation |
| `Claims` | Additional provider claims, copied verbatim into the user context |

`OrgIds`, `Roles`, `Permissions`, `Grants`, and `Claims` are never null — they default to empty collections, so consumers never need to null-check them.

`IdentityContextMapper` projects an `AppIdentity` into the `UserContext` dictionary that modules read. It writes these keys, always under these names:

| Key | Source field | Shape |
|-----|--------------|-------|
| `tenant_id` | `AppIdentity.TenantId` | string; omitted when the identity has no tenant |
| `tenant_ids` | `AppIdentity.OrgIds` | list of strings |
| `user_id` | `AppIdentity.Id` | string |
| `id` | `AppIdentity.Id` | string |
| `roles` | `AppIdentity.Roles` | list of strings |
| `permissions` | `AppIdentity.Permissions` | list of strings |

Provider claims (`AppIdentity.Claims`) are copied into the dictionary first, so the mapped identity keys above always take precedence over a same-named provider claim.

For an HTTP caller, the user context also includes raw claims from the authenticated principal under these four rules:

- **Values arrive as string arrays.** Each raw claim type is stored as a `string[]` (for example, `region` holds `["us-east"]`).
- **Keys compare case-insensitively.** Claim types differing only in case (`groups` and `Groups`) merge into one key holding all their values, and a raw claim never overwrites an existing key in another case (for example, a raw `User` claim beside `user` is dropped).
- **Mapper-owned keys are never copied from raw claims.** Even when the mapper leaves `tenant_id` empty, a raw `tenant_id` claim is ignored rather than assigning a tenant to a tenant-less identity, so the tenant filter refuses that caller.
- **A `user-context-function` writes after the mapper.** When the model names one, its columns replace these keys (`tenant_id` included) and add to `roles` and `permissions`; see [Loading the user context from a SQL function](#loading-the-user-context-from-a-sql-function-user-context-function).
- **Metadata keys select a dictionary key without renaming mapped keys.** `tenant-context-key` and `user-audit-key` name the key a module reads from this dictionary; they do not change the names `IdentityContextMapper` writes (see [Changing claim keys](#changing-claim-keys)).

## Local-user login

For self-hosted deployments, BifrostQL can authenticate users against an app-user table in the same database it already serves. Credentials are verified server-side and never leave the server — only a session cookie is returned to the client.

### 1. Register local auth

`AddBifrostLocalAuth` adds cookie authentication and the user store. The app-user table is reached through a server-side connection factory built from the connection string you pass — typically the same `bifrost` connection string the GraphQL endpoint uses.

For a local-auth-only host, set `BifrostQL:DisableAuth` to `true` in `appsettings.json` and supply a base64-encoded 32-byte root key (`Bifrost:RootKey`) for MFA secret encryption:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=app;Trusted_Connection=True;"
  },
  "Bifrost": {
    "RootKey": "<base64-encoded-32-byte-key>"
  },
  "BifrostQL": {
    "DisableAuth": true,
    "Metadata": ["dbo.app_users { visibility: hidden }"]
  }
}
```

`BindStandardConfig` requires a `JwtSettings` section unless `BifrostQL:DisableAuth` is `true`. Running with `DisableAuth: true` skips the OIDC challenge gate (`UseUiAuth`), so the host calls `UseAuthentication()` and protects `/graphql` itself (either in middleware as shown below, or in metadata, with `:root { policy-default: deny }` and a grant in brackets on every action that needs a sign-in, such as `read[member]`; `policy-default: deny` alone closes only the tables no rule opens). To offer local login next to an OIDC provider instead, keep `DisableAuth: false` with `JwtSettings`: `AddBifrostQL` and `AddBifrostLocalAuth` share one `Cookies` scheme in either call order, local sign-ins are revalidated against their session row, and OIDC sign-ins pass through.

```csharp
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.SqlServer;

// Dialect packages don't register themselves; register the engine before the host starts.
DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

// Local auth requires a TOTP second factor by default. Its secrets are sealed with field
// encryption, so the host supplies a base64-encoded 32-byte root key and a durable data-key store.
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

// Because DisableAuth is true, UseBifrostQL() installs no login gate; gate /graphql explicitly.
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

`UseBifrostLocalAuth()` (from `BifrostQL.Server.Auth`) maps the login, logout, session, password-change, MFA, and admin endpoints. Call it after `UseAuthentication()` so the issued cookie is honored on subsequent requests.

Without `MfaKeyRef`, `AddBifrostLocalAuth` throws at startup while `RequireMfa` is on (the default). A deployment that does not need a second factor opts out explicitly with `options.RequireMfa = false`; see [Multi-factor authentication](#multi-factor-authentication).

#### App-user table and seeding the first user

No HTTP endpoint creates users. Create the `app_users` table (matching the column names configured in `LocalAuthOptions`) and seed the initial account in your database migration or startup bootstrap:

```sql
CREATE TABLE app_users (
    id            INT PRIMARY KEY,
    email         VARCHAR(256) NOT NULL UNIQUE,
    display_name  VARCHAR(256),
    password_hash VARCHAR(512) NOT NULL,
    tenant_id     VARCHAR(128),
    roles         VARCHAR(1024)
);
```

Keep the sign-in table out of the API with the `dbo.app_users { visibility: hidden }` rule above; signing in keeps working because sign-in reads the table itself. In released versions up to NuGet `0.4.1326` the table is served unless this rule hides it, so keep the rule. Later versions leave the table named by `options.UserTable` out of every endpoint and profile without it, and log a warning at start when no rule names the table. Manage accounts and roles in a migration, a script, or a tool of your own.

To serve the table in a version after `0.4.1326`, name it in the endpoint's `Metadata`, without a wildcard, and list the actions your app needs:

```json
"dbo.app_users { visibility: visible; policy-actions: read,update[user-admin] }",
"dbo.app_users.roles { write-requires: user-admin }"
```

In those versions `options.PasswordHashColumn` is never readable or writable through the generated API: a rule that shows the column is overridden, and a computed column over it, `search` on it, or `deferrable` on the table stops the model from loading. `_rawQuery`, where you enable it, and database views of your own read whatever the database login can. `options.RolesColumn` is written only by callers its `write-requires` rule names, and by the model's `policy-admin-role`; without such a rule no one else writes it. A profile may hide the table again, but cannot open it. Sign-in also reads the login, tenant and disabled columns, so if callers may update the table, give those columns a `write-requires` rule too.

API tokens look their person up in the table named by `ApiTokens:People:Table`, or the one `person_id`'s foreign key points to, through BifrostQL's own model, so if that table is hidden, every token call fails with `The API token could not be checked.` If it is the sign-in table, open it as above with `policy-actions: read` and a `tenant-filter`.

Hash passwords with ASP.NET Core's `PasswordHasher<string>` (from `Microsoft.AspNetCore.Identity`), passing the login value as the user argument:

```csharp
using Microsoft.AspNetCore.Identity;

var hash = new PasswordHasher<string>()
    .HashPassword("admin@example.com", "ChangeMe!2026");
```

`LocalUserStore` verifies hashes with PBKDF2-HMAC-SHA512 at `PasswordHashIterations` (default `210000`). A seeded hash created with `PasswordHasher<string>`'s default iteration count still verifies and is automatically rehashed in place at `PasswordHashIterations` on the user's first successful login.

### 2. Endpoints

| Endpoint | Method | Behavior |
|----------|--------|----------|
| `/auth/login` | `POST` | Accepts `{ "login": "...", "password": "..." }`. Verifies credentials and opens a server-side session or begins the MFA step (see the status-code table below). |
| `/auth/logout` | `POST` | Revokes the server-side session, clears the cookie and returns `204`. A copied cookie stops working too. |
| `/auth/session` | `GET` | Returns `200` with the current caller's camelCase `AppIdentity` JSON (`id`, `email`, `displayName`, `provider`, `tenantId`, `orgIds`, `roles`, `permissions`, `grants`, `claims`). Returns `200` `{"status":"mfa-enrollment-required"}` for a live enrollment-only session (with no identity fields), `401` when anonymous, and `403` when an authenticated principal has no subject claim. |
| `/auth/password` | `POST` | Accepts `{ "login", "currentPassword", "newPassword" }`, plus `"code"` or `"recoveryCode"` when the account has a second factor (else `401`). The current password is checked like a login (rate windows, lockout, audit); an expired one is accepted. A new password that breaks the policy returns `400` `{"error":"password_policy","rule":"..."}`, where the rule is `min_length`, `max_length`, `letter_and_digit` or `reused`. On success every session of the user is revoked and `204` is returned; the user signs in again. |
| `/auth/admin/revoke-sessions`, `/auth/admin/unlock`, `/auth/admin/reset-mfa` | `POST` | Mapped only when `AdminRole` is set. JSON body `{ "userId": "..." }`; the caller must hold `AdminRole`. Revokes every session of the user, ends a lockout, or removes the user's second factor (and revokes their sessions). Host code can call the same actions on `LocalAuthAdministration`. |

#### `POST /auth/login` responses

| Status | Body | Meaning |
|--------|------|---------|
| `204` | *(empty)* | Valid credentials and no second factor owed; session cookie set. |
| `200` | `{"status":"mfa-required","challenge":"...","expiresAt":"..."}` | Valid password for an MFA-enrolled user; no cookie set. Complete login at `POST /auth/mfa/verify`. |
| `200` | `{"status":"mfa-enrollment-required","challenge":null,"expiresAt":null}` | Valid password for an unenrolled user required to enroll; enrollment-only cookie set. |
| `400` | *(empty)* | Missing `login` or `password`, or malformed JSON. |
| `401` | *(empty)* | Missing user, wrong password, disabled account, or locked account (identical response so none can be distinguished). |
| `403` | `{"error":"password_expired"}` | Valid password past `MaxPasswordAge`; no session opened. |
| `403` | `{"error":"mfa_unavailable"}` | Valid password for an enrolled user whose host removed `MfaKeyRef`; no session opened. |
| `405` | *(empty)* | HTTP method is not `POST`. |
| `415` | *(empty)* | Request `Content-Type` is not JSON. |
| `429` | *(empty)* | Over `MaxLoginAttemptsPerSource` or `MaxLoginAttemptsPerAccount`; audited as `rate-limited`. |

Passwords are verified with the vetted ASP.NET Core `PasswordHasher` (PBKDF2-HMAC-SHA512, `PasswordHashIterations`, default 210,000); no plaintext password is ever stored or compared.

#### Verify local login

Sign in, complete MFA if enrolled, check `GET /auth/session`, call `/graphql`, and confirm `GET /auth/session` returns `401` after logout:

```bash
# 1. Sign in (cookie stored in cookies.txt; returns 204 without MFA, or 200 with mfa-required)
curl -i -c cookies.txt -X POST http://localhost:5000/auth/login \
  -H "Content-Type: application/json" \
  -d '{"login":"admin@example.com","password":"ChangeMe!2026"}'

# 2. If /auth/login returned {"status":"mfa-required","challenge":"<ticket>","expiresAt":"..."}:
curl -i -c cookies.txt -X POST http://localhost:5000/auth/mfa/verify \
  -H "Content-Type: application/json" \
  -d '{"challenge":"<ticket>","code":"123456"}'

# 3. Verify the active session (200 with AppIdentity JSON, or {"status":"mfa-enrollment-required"} mid-enrollment)
curl -i -b cookies.txt http://localhost:5000/auth/session

# 4. Run an authenticated GraphQL query with the session cookie
curl -i -b cookies.txt -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -d '{"query":"{ __typename }"}'

# 5. Sign out (204) and confirm /auth/session now returns 401
curl -i -b cookies.txt -c cookies.txt -X POST http://localhost:5000/auth/logout
curl -i -b cookies.txt http://localhost:5000/auth/session
```

### 3. App-user table configuration

The table and column names are configurable so local auth can point at whatever schema your app-user rows use. Pass a configuration callback to `AddBifrostLocalAuth`:

```csharp
builder.Services.AddBifrostLocalAuth(
    builder.Configuration.GetConnectionString("bifrost")!,
    options =>
    {
        options.UserTable = "app_users";          // default: app_users
        options.LoginColumn = "email";            // default: email
        options.IdColumn = "id";                  // default: id
        options.PasswordHashColumn = "password_hash"; // default: password_hash
        options.DisplayNameColumn = "display_name";   // default: display_name
        options.TenantColumn = "tenant_id";       // default: tenant_id
        options.RolesColumn = "roles";            // default: roles (delimited list, e.g. admin,editor)
        options.LoginPath = "/auth/login";        // default: /auth/login
        options.LogoutPath = "/auth/logout";      // default: /auth/logout
        options.MfaKeyRef = "config:mfa";         // required while RequireMfa is on (the default)
    });
```

Additional path and member-claim enrichment options on `LocalAuthOptions`:

| Option | Default | Effect |
|---|---|---|
| `SessionPath` | `/auth/session` | Path for the `GET` session endpoint. |
| `PasswordChangePath` | `/auth/password` | Path for the `POST` password-change endpoint. |
| `MemberTable` | none | Optional table holding member-profile rows used to add a `household_id` claim at login. Runs only when `MemberTable`, `MemberUserIdColumn`, and `MemberHouseholdColumn` are all set. |
| `MemberUserIdColumn` | none | Foreign-key column on `MemberTable` referencing `IdColumn`. |
| `MemberHouseholdColumn` | none | Column on `MemberTable` surfaced as the `household_id` provider claim. |

A successful login produces an `AppIdentity` with `Provider` set to `local`, the email set to the login column's stored value (not the caller's spelling of it), and roles parsed from the delimited roles column.

### Login throttling and session lifetime

Login attempts are counted per source IP and per account before the password is checked, so a flood of guesses never reaches the hash verifier. Over either cap the endpoint answers `429` with the same text whether or not the account exists, and audits the refusal (reason `rate-limited`, no subject, never the login name typed):

| Option | Default | Effect |
|---|---|---|
| `MaxLoginAttemptsPerSource` | `20` | Attempts one IP may make per window, across all accounts. |
| `MaxLoginAttemptsPerAccount` | `10` | Attempts against one login per window, from any IP. |
| `LoginAttemptWindow` | `5 min` | The window both caps count over. |
| `SessionLifetime` | `8 h` | Absolute session lifetime from sign-in. Activity does not extend it. At most 3650 days. |

A successful login whose stored hash uses outdated parameters is rehashed in place, unless the account is locked. The rehash only replaces the hash it just verified and keeps the user's other sessions. For a user with a second factor it happens at the password step, before the challenge ticket is issued, since the password is not available at step two; the ticket binds the upgraded hash's stamp.

### Sessions, lockout and password policy

Each sign-in opens a row in `_bifrost_auth_sessions`, and every authenticated request checks it. Long-lived connections check it too: the binary WebSocket before every message (an ended session closes it with PolicyViolation), and a `/_chat` stream before each tool call (an ended session ends the stream with a `session-ended` error event). The cookie carries a random session id; the table keeps only its SHA-256.

`AddBifrostLocalAuth` registers a hosted service that creates all six state tables in the app-user database at host startup (before any request) and validates `MfaKeyRef`:

- `_bifrost_auth_sessions`
- `_bifrost_auth_lockouts`
- `_bifrost_auth_password_history`
- `_bifrost_auth_audit`
- `_bifrost_auth_mfa`
- `_bifrost_auth_mfa_challenges`

The database connection needs `CREATE TABLE` permission in the app-user database unless those tables already exist or you register a custom `ILocalAuthStateStore` before `AddBifrostLocalAuth`; missing DDL rights fail host startup rather than the first login. These `_bifrost_auth_*` tables are hidden from GraphQL endpoints, except through `_rawQuery`, which runs caller SQL and is opt-in (`raw-sql: enabled`) and role-gated (`raw-sql-role`).

| Option | Default | Effect |
|---|---|---|
| `SessionIdleTimeout` | `15 min` | A session with no request for this long is revoked. |
| `SessionRevalidationInterval` | `1 min` | How often a session re-reads its user row. A deleted or disabled user, a changed password, or changed roles, tenant or household revoke every session of that user. A display-name change only refreshes the claims. |
| `MaxConcurrentSessions` | none | A sign-in past the cap revokes the user's oldest sessions. |
| `DisabledColumn` | none | Column on the user table; a true or non-zero value blocks sign-in and revokes sessions. |
| `LockoutThreshold` | `10` | Consecutive failed logins (or password-change attempts) that lock the account. |
| `LockoutDuration` | `30 min` | How long the lock lasts, at most 3650 days; `null` locks until an administrator unlocks. |
| `MinPasswordLength` / `MaxPasswordLength` | `12` / `256` | Length bounds for a new password, in characters. |
| `PasswordRequiresLetterAndDigit` | `true` | A new password needs a letter and a digit. |
| `PasswordHistoryCount` | `4` | A new password may not match the current one or the N before it. |
| `MaxPasswordAge` | none | A password older than this cannot sign in until changed. An account with no recorded change counts as expired. |
| `AdminRole` / `AdminPath` | none / `/auth/admin` | Enables the administration endpoints. |

Settings are validated at `AddBifrostLocalAuth`; an out-of-range value throws at startup. Every local-auth endpoint answers `405` to the wrong HTTP method, the `POST` endpoints other than `/auth/logout` (which reads no body) answer `415` to a body that is not JSON, and the administration endpoints answer `400` to a `userId` longer than 128 characters.

Every login, logout, lock, unlock, password change, revocation, privilege change and MFA event (enroll, enable, disable, verify success and failure, recovery-code use and regeneration, administrator reset) is written to `_bifrost_auth_audit`, logged under the `BifrostQL.Audit.Authentication` category, and passed to every registered `IAuthAuditSink`. See [Compliance controls](/BifrostQL/guides/compliance-controls/) for how these map to HIPAA, SOX and PCI DSS.

### Multi-factor authentication

Local auth has a TOTP second factor (RFC 6238: SHA-1, 30-second step, 6 digits by default), and requires it of every user unless you opt out.

| Option | Default | Effect |
|---|---|---|
| `RequireMfa` | `true` | Every local user must present a second factor. A user not yet enrolled gets an enrollment-only session. |
| `RequireMfaForRoles` | empty | With `RequireMfa = false`, require it only of users holding one of these roles. |
| `MfaKeyRef` | none | Field-encryption key-ref (e.g. `config:mfa`) that seals TOTP secrets. Needs an `IRootKeyProvider` and a durable `IDataEncryptionKeyStore`. Null turns the MFA endpoints off; startup fails if `RequireMfa` or `RequireMfaForRoles` asks for MFA without it. |
| `MfaPath` | `/auth/mfa` | Base path of the MFA endpoints. |
| `MfaIssuer` | `BifrostQL` | Issuer shown in authenticator apps. |
| `MfaTotpAlgorithm` / `MfaTotpDigits` / `MfaTotpPeriodSeconds` | `Sha1` / `6` / `30` | TOTP parameters for new enrollments. Most authenticator apps support only the defaults. |
| `MfaChallengeLifetime` | `5 min` | How long a login challenge ticket can be answered. |
| `MaxMfaChallengeAttempts` | `5` | Wrong codes that spend a challenge ticket. |
| `MfaEnrollmentTimeout` | `10 min` | How long an unconfirmed enrollment, and an enrollment-only session, last. |
| `MaxMfaAttemptsPerSource` / `MaxMfaAttemptsPerAccount` | `20` / `10` | Code attempts and enrollment starts per `LoginAttemptWindow`, counted before the code is checked; over either cap answers `429`, audited with reason `rate-limited`. |

#### Sign-in and verification

For an enrolled user, a correct password returns `mfa-required` and a challenge ticket. The client posts `{ "challenge": "...", "code": "123456" }` (or `"recoveryCode"`) to `/auth/mfa/verify`, which opens the session and returns `204`. A wrong password still returns the same bare `401`, so it does not reveal whether the account has MFA. A wrong or replayed code returns a bare `401` and counts toward the lockout; an expired, spent or unknown ticket returns `401` `{"error":"mfa_challenge_invalid"}` (sign in again).

#### MFA endpoints

All MFA endpoints are `POST` with a JSON body (`405` on other methods, `415` on non-JSON). Every MFA endpoint counts the request against the `MaxMfaAttemptsPerSource` / `MaxMfaAttemptsPerAccount` windows and answers `429` over either cap; `/auth/mfa/enroll` checks no code but is counted too. Each `429` is audited as an MFA failure with reason `rate-limited`.

| Endpoint | Session | Body | Result |
|---|---|---|---|
| `/auth/mfa/verify` | none (challenge ticket) | `{ "challenge", "code" }` or `{ "challenge", "recoveryCode" }` | `204` and sets the full session cookie. `401` `{"error":"mfa_challenge_invalid"}` on an unknown, expired, spent, or voided ticket (a request with no `challenge` field answers `400`); bare `401` on a wrong/replayed code or locked account. |
| `/auth/mfa/enroll` | any, including enrollment-only | `{}` | `{ "secret", "otpAuthUri", "expiresAt", "algorithm", "digits", "period" }`. Render `otpAuthUri` as a QR code, or let the user type `secret`. `409` `{"error":"mfa_already_enabled"}` if MFA is already on. |
| `/auth/mfa/enroll/confirm` | any, including enrollment-only | `{ "code" }` | Turns MFA on and returns `{ "recoveryCodes": [10 codes] }`, shown this once. Revokes every session of the user and signs the caller in again with a full session. Returns `400` `{"error":"mfa_enrollment_expired"}` when no unexpired enrollment is pending, `400` `{"error":"mfa_code_invalid"}` on a wrong/replayed code, or `403` `{"error":"account_locked"}` if locked. |
| `/auth/mfa/recovery-codes` | full | `{ "code" }` or `{ "recoveryCode" }` | Replaces all recovery codes; returns the new ones. Revokes every other session. Returns `409` `{"error":"mfa_not_enabled"}` if MFA is off, `400` `{"error":"mfa_code_invalid"}` on a wrong/replayed code, or `403` `{"error":"account_locked"}` if locked. |
| `/auth/mfa/disable` | full | `{ "code" }` or `{ "recoveryCode" }` | Removes the second factor and revokes every session including the caller's (`204`). Returns `409` `{"error":"mfa_not_enabled"}` if MFA is off, `400` `{"error":"mfa_code_invalid"}` on a wrong/replayed code, or `403` `{"error":"account_locked"}` if locked. |

#### Enforcement and security behavior

- **Enrollment-only sessions.** An enrollment-only session counts as signed in only on `/auth/mfa/enroll`, `/auth/mfa/enroll/confirm` and the logout path; every other request, GraphQL included, runs anonymous (`GET /auth/session` returns `200` `{"status":"mfa-enrollment-required"}`). The binary WebSocket (`/bifrost-ws`) closes with PolicyViolation at the next message, and a `/_chat` stream ends with `session-ended` before its next tool call. A password-only session of a user the requirement covers (for example, one issued before the role was added to `RequireMfaForRoles`) is revoked at its next check.
- **Wrong passwords.** The second-factor row is read only after the password verifies, so a wrong password answers the same bare `401`, with the same work, whether or not the account has a second factor. For an enrolled user the failed-attempt count clears only when the second factor passes.
- **Session claims.** The cookie carries an `amr` claim per method (`pwd` and `otp` per RFC 8176, plus Bifrost's own `recovery` value for recovery codes), and `bifrost:mfa-pending` on an enrollment-only session. The session row records the same.
- **Replay and storage.** A code is accepted only for a time step later than the last one accepted, with ±1 step of drift. The secret is sealed with field encryption and bound to the user; recovery codes are 80-bit random values stored as salted SHA-256 and spent on use. If `MfaKeyRef` is later removed, an enrolled user's login answers `403` `{"error":"mfa_unavailable"}` rather than skipping the factor.

## OIDC providers (Microsoft 365 and Google)

BifrostQL normalizes authenticated OIDC principals into the same `AppIdentity` contract local auth produces. Each provider ships a claim mapper that knows which raw claim types carry the subject, email, name, tenant, and group memberships.

### 1. Configure OIDC and register claim mappers

When `BifrostQL:DisableAuth` is `false` and `JwtSettings` is present, `AddBifrostQL` registers cookie authentication and an `AddOpenIdConnect("oauth2", ...)` handler from `JwtSettings`:

```json
{
  "JwtSettings": {
    "Authority": "https://login.microsoftonline.com/<tenant-id>/v2.0",
    "ClientId": "<client-id>",
    "ClientSecret": "<client-secret>",
    "Scopes": "profile email",
    "Callback": "/signin-oidc",
    "ClaimsIssuer": "https://login.microsoftonline.com/<tenant-id>/v2.0"
  },
  "BifrostQL": {
    "DisableAuth": false
  }
}
```

`Scopes` is space-delimited (`openid` is always added automatically). `Callback` (sets `CallbackPath`) and `ClaimsIssuer` are optional.

Each OIDC provider also needs a claim mapper, keyed by the issuer URL the provider stamps into the `iss` claim. `UseUiAuth()` selects the mapper by issuer and re-issues the cookie in the shared claim shape. For one provider, name its mapper in `JwtSettings:Mapper` and no host code is needed:

```json
{
  "JwtSettings": {
    "Authority": "https://accounts.google.com",
    "ClientId": "<client-id>",
    "ClientSecret": "<client-secret>",
    "Scopes": "profile email",
    "Mapper": "google"
  }
}
```

| `Mapper` value | Registers | Issuer it maps |
|---|---|---|
| `google` | `GoogleClaimMapper` | `Authority`, trailing `/` removed (Google's is `https://accounts.google.com`) |
| `microsoft365` | `Microsoft365ClaimMapper` | `Authority`, trailing `/` removed (Entra's v2 issuer is `https://login.microsoftonline.com/<tenant-id>/v2.0`) |

The value is case-insensitive. Any other value stops startup with `JwtSettings:Mapper: '<value>' is not a known OIDC claim mapper. Use one of: google, microsoft365.`, and so does a `Mapper` with no `Authority`. The value is checked even when `BifrostQL:DisableAuth` is `true`, but the mapper is registered only when auth is on. Configured mappers use the default claim mappings below.

To accept several providers, or to pass a custom `OidcClaimMapping`, register the mappers in code with `AddBifrostOidcClaimMappers`. Code and `JwtSettings:Mapper` compose into one issuer table, in either call order; an issuer registered twice stops startup:

```csharp
builder.Services.AddBifrostOidcClaimMappers(mappers =>
{
    mappers.AddMicrosoft365("https://login.microsoftonline.com/<tenant-id>/v2.0");
    mappers.AddGoogle("https://accounts.google.com");
});
```

Two conditions fail closed with `403`:

- An authenticated principal carries an `iss` claim that matches no issuer registered by `JwtSettings:Mapper` or `AddBifrostOidcClaimMappers`.
- An authenticated principal has no subject claim (`sub` or `ClaimTypes.NameIdentifier`). On GraphQL, `BifrostHttpMiddleware` returns `403` (`The caller identity is not accepted by this deployment.`) and logs the missing claim or unmapped issuer server-side.

### 2. Provider claim mappings

Each provider has a default mapping for which raw claim type supplies the tenant and group memberships:

| Provider | Tenant claim | Groups claim |
|----------|--------------|--------------|
| Microsoft 365 | `tid` → `TenantId` | `groups` → `OrgIds` |
| Google | none by default | none by default |

Google issues no tenant claim by default, so a Google identity has no `TenantId` unless you supply a custom mapping. A deployment that wants Workspace-domain isolation can point the mapper at Google's hosted-domain claim (`hd`) or an app-specific org claim:

```csharp
mappers.AddGoogle(
    "https://accounts.google.com",
    new OidcClaimMapping { TenantClaimType = "hd" });
```

The same `OidcClaimMapping` override works for Microsoft 365 when a deployment presents a custom claim shape.

Subject, email, and name are resolved provider-neutrally — the mapper reads the standard OIDC claim types with ASP.NET-mapped fallbacks, so mapping works whether or not ASP.NET's inbound claim mapping has rewritten the claim types.

When the provider sends an `email_verified` claim that is not `true`, the mapped identity has no email at all: the user context, `GET /auth/session`, grant resolvers and the [`user-context-function`](#the-email-and-email_verified) never see the address. The cookie the login gate re-issues does not carry the raw `email_verified` claim, so the rule is applied when the mapper runs.

The mapper is selected by the id_token's `iss` claim. ASP.NET's OpenIdConnect handler deletes `iss` from the signed-in principal by default; the handler BifrostQL registers from `JwtSettings` keeps it so the mapper can run. A host that registers its own `AddOpenIdConnect` handler and wants a mapper to run on it must do the same with `options.ClaimActions.Remove("iss")`.

### 3. Signing out

With auth on and `JwtSettings` present, `UseBifrostQL()` (and `UseBifrostEndpoints()`) maps a sign-out route for the OIDC login at `JwtSettings:SignOutPath`, default `/auth/logout`, ahead of the login gate:

```json
{
  "JwtSettings": {
    "SignOutPath": "/auth/logout",
    "SignOutOfProvider": false
  }
}
```

| Request | Answer |
|---|---|
| `POST` with `Content-Type: application/json` (no body is read) | Ends the login cookie and returns `204`. |
| The same, with `SignOutOfProvider: true` | Ends the login cookie and returns `200` with `{"redirect": "<end-session URL>"}`. Navigate the browser there; the provider ends its own session and sends the browser back through `/signout-callback-oidc` to `/`. A provider that publishes no `end_session_endpoint` (Google publishes none) gets `204` and a logged warning: only the BifrostQL cookie ends. |
| Any other method | `405`. |
| A `POST` with any other content type | `415`, and nothing is signed out. |

The JSON requirement is the CSRF guard every local-auth `POST` uses: a cross-site form can post, but it cannot send `application/json` without a CORS preflight. It is also why the end-session URL comes back in the body: a page signs out with `fetch`, which cannot follow a cross-origin redirect.

```js
const res = await fetch('/auth/logout', {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  credentials: 'same-origin',
});
if (res.status === 200) window.location.assign((await res.json()).redirect);
else window.location.assign('/');
```

`SignOutPath` must start with `/`, and `SignOutOfProvider` must be `true` or `false`; any other value stops startup with an `InvalidOperationException` naming the key. When local auth (`AddBifrostLocalAuth`) uses the same path for its `LogoutPath`, BifrostQL maps nothing there and local auth's logout (which also revokes the server-side session) handles it; that collision with `SignOutOfProvider: true` stops startup, because local auth's logout never reaches the provider. A host route at the sign-out path mounted after `UseBifrostQL()` is no longer reached: move it, or set `SignOutPath`.

### 4. Returning to the requested screen after sign-in

By default the login gate sends a browser back to `/` after the provider signs it in, whatever
it asked for. Set `JwtSettings:RetainRequestUrl` to `true` and a person whose login cookie has
ended, who opens `/time/day/2026-12-01?review=return` directly, lands on that screen with its
path and query once they sign in again:

```json
{
  "JwtSettings": {
    "RetainRequestUrl": true
  }
}
```

The gate retains the request's `PathBase + Path + QueryString` only for a `GET` whose value is a
local path: it starts with a single `/` (never `//` or `/\`, which a browser reads as another
host), has no scheme or host, and holds no control character. Anything else returns to `/`, and
so does a request to the sign-in routes themselves (the OIDC callback, the sign-out route, and
local auth's login, logout and session routes), so a sign-in never loops. A sign-in that asked
for `/` still lands on `/`. Any value other than `true` or `false` stops startup with an
`InvalidOperationException` naming the key. The gate's `401` for API callers is unchanged: only a
browser navigation is sent to the provider.

### Onboarding path: start local, add OIDC later by configuration

A self-hosted deployment can start with local DB-backed login and add Google or Microsoft 365 login later in configuration without rewriting its authorization rules.

1. **Start with local auth.** `AddBifrostLocalAuth` against the app-user table is enough to sign users in. Tenant isolation, audit columns, and policy checks all work off the `AppIdentity` local login produces.
2. **Add OIDC when you want it.** Add a `JwtSettings` section with `Mapper: google` or `Mapper: microsoft365` (or register the claim mappers with `AddBifrostOidcClaimMappers`) and add the matching `AddOpenIdConnect` client configuration. Gate it behind a config section so the wiring stays inert until a real issuer and client secret are supplied — see the [HostedSpa sample](https://github.com/standardbeagle/BifrostQL/tree/main/samples/HostedSpa), which ships the OIDC block commented out and runs on local auth only by default.
3. **Verify claim values before switching providers.** Local and OIDC logins project into the same `UserContext` key names (`tenant_id`, `roles`, `id`, and `user_id`), so downstream security modules never read provider-specific keys. However, the OIDC mapper derives each value from the incoming provider claims and does not automatically link accounts to `app_users` rows: a different subject, an absent `tenant_id`, or different `roles` will change what a user can see or do. Before cutting users over, sign in with a test account on both paths and compare `id`, `tenantId`, `roles`, and `permissions` in the `GET /auth/session` response.

## JWT bearer tokens

BifrostQL also supports OAuth2/OIDC via raw JWT bearer tokens, without the cookie re-issue path.

### From configuration: `JwtSettings:Bearer`

A `JwtSettings:Bearer` section makes `AddBifrostQL` register bearer-token validation itself, with no host code. A request carrying `Authorization: Bearer ...` is authenticated by the token; any other request by the login cookie, so the OIDC or local login keeps working on the same host:

```json
{
  "JwtSettings": {
    "Bearer": {
      "Authority": "https://login.microsoftonline.com/<tenant-id>/v2.0",
      "Audience": "api://<api-client-id>",
      "Mapper": "microsoft365"
    }
  },
  "BifrostQL": {
    "DisableAuth": false
  }
}
```

| Key | Required | Meaning |
|---|---|---|
| `Authority` | this or `SigningKey` | The OpenID provider that signs the tokens. Its discovery document supplies the signing keys and, unless `Issuer` is set, the issuer. Must be an absolute `https` URL. |
| `Issuer` | with `SigningKey` | The `iss` a token must carry. Optional with `Authority`. |
| `Audience` | yes | The `aud` a token must carry. |
| `SigningKey` | this or `Authority` | **Tests and development only.** A shared HS256 key (UTF-8, at least 32 bytes) instead of the provider's keys. Startup logs a warning when it is set. |
| `Mapper` | no | `google` or `microsoft365`: registers that claim mapper for the bearer issuer (`Issuer`, else `Authority` without a trailing `/`), as `JwtSettings:Mapper` does for the OIDC login. |

Every token must be signed, unexpired, from the issuer and for the audience. A missing `Audience`, neither or both of `Authority` and `SigningKey`, an `http` authority, a short key, a key with no `Issuer`, or an unknown `Mapper` stops startup with an `InvalidOperationException` naming the key. The section is checked even when `BifrostQL:DisableAuth` is `true`, but registered only when auth is on.

The section can stand alone. The OIDC login is registered only when `JwtSettings:ClientId` is set, so a `JwtSettings` holding just `Bearer` gives an API-only host: a valid token is served, and any request without one, a browser navigation included, gets `401` (there is no login to redirect to). `JwtSettings:SignOutOfProvider: true` on such a host stops startup.

A bearer token goes through the same identity mapping as the OIDC login. When the token's `iss` has a mapper (from `Bearer:Mapper`, from `JwtSettings:Mapper` when the bearer issuer is the OIDC `Authority`, or from `AddBifrostOidcClaimMappers`), the mapper projects it; when no mapper is registered at all, the token is read through the local claim shape (`sub` as the subject); when mappers are registered but none matches the token's issuer, the request is refused with `403`. Omit `Bearer:Mapper` when the bearer issuer is the OIDC `Authority`: `JwtSettings:Mapper` already covers it, and naming the issuer twice stops startup. A bearer request is never issued a session cookie. The gRPC listener, the binary WebSocket and the other HTTP mounts read the same authenticated principal; pgwire, RESP and LDAP authenticate on their own wire protocols and are unaffected.

With this section, do not also call `AddJwtBearer()` for the default `Bearer` scheme: the scheme would be registered twice and startup fails. The reference host (`BifrostQL.Host`) skips its own bearer wiring when the section is present.

### In code

#### 1. Configure JWT settings

Add your identity provider settings to `appsettings.json`:

```json
{
  "JwtSettings": {
    "Authority": "https://your-idp.com",
    "Audience": "your-api"
  },
  "BifrostQL": {
    "DisableAuth": false
  }
}
```

#### 2. Wire up authentication middleware

Add JWT bearer authentication before BifrostQL in your `Program.cs`:

```csharp
using BifrostQL.Server;
using Microsoft.AspNetCore.Authentication.JwtBearer;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o => builder.Configuration.Bind("JwtSettings", o));

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseAuthentication();
app.UseBifrostQL();
await app.RunAsync();
```

When auth is enabled (`DisableAuth: false`), `UseBifrostQL()` calls `UseAuthentication()` before installing the login gate. Calling `app.UseAuthentication()` explicitly earlier is still needed when `DisableAuth` is `true` or when middleware mounted before `UseBifrostQL()` (such as `UseBifrostLocalAuth()` or host routes) reads `HttpContext.User`.

The `AddAuthentication` call may come before or after `AddBifrostQL`. BifrostQL registers its own cookie and OIDC login, but it only fills in the default schemes your host left unset, so your `JwtBearerDefaults.AuthenticationScheme` default stays the scheme that authenticates `/graphql`.

#### Verify bearer authentication

An API request (`Accept: application/json` or `Authorization: Bearer ...`) without a valid token receives `401` rather than an OIDC redirect:

```bash
# Without a token: returns 401 Unauthorized
curl -i -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Accept: application/json" \
  -d '{"query":"{ __typename }"}'

# With a valid bearer token: returns 200 OK
curl -i -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Accept: application/json" \
  -H "Authorization: Bearer <token>" \
  -d '{"query":"{ __typename }"}'
```

### Which routes the login gate covers

With auth enabled, `UseBifrostQL()` puts a login gate in the pipeline: an unauthenticated request gets `401` (API clients) or an OIDC login redirect (browsers). By default the gate covers **every request that reaches it**, including routes your host maps for itself, such as a health check.

To gate only BifrostQL's own GraphQL endpoint and playground, pass the scope explicitly:

```csharp
app.UseBifrostQL(BifrostAuthGateScope.BifrostRoutes);
app.UseAuthorization();
app.MapGet("/health", () => "ok");                    // reachable anonymously
app.MapPost("/billing", Bill).RequireAuthorization(); // your route, your authorization
```

`BifrostRoutes` widens what an anonymous caller can reach. Every route your host maps must then declare its own authorization. Choose it deliberately. Register `builder.Services.AddAuthorization();` before `builder.Build()`, and call `app.UseAuthorization();` after `app.UseBifrostQL(...)` and before your routes. Without either line a route with `.RequireAuthorization()` answers 500. With `AddAuthorization()` alone, ASP.NET Core runs authorization before `UseBifrostQL()` reads the token, so a signed-in caller gets 401.

Under either scope, the gate lets two kinds of request through without sign-in when the model asks for them: a `GET` or `HEAD` under a `:root { link-paths: … }` prefix (a link's page), and a GraphQL `POST` that may be a link read of a `link-read` object, which may then read that object by its exact link value and nothing else. A model with neither key opens nothing. See [Link Reads](/BifrostQL/guides/link-reads/).

## User context

BifrostQL builds a `BifrostContext` from the authenticated user. This context is available to all modules and transformers, and exposes a `UserContext` dictionary keyed by claim names. Modules read from this dictionary to populate filters and audit columns.

### Key claims

| Claim | Used by | Default key |
|-------|---------|-------------|
| Tenant ID | `TenantFilterTransformer` | `tenant_id` |
| User audit key | `AuditMutationTransformer` | configured by `user-audit-key` (use `user_id`) |
| Arbitrary row filters | `AutoFilterTransformer` | configured by `auto-filter` |

### Changing claim keys

The tenant and audit claim keys can be overridden via model metadata. Each one names the user-context key the module reads. It does not rename the keys `IdentityContextMapper` writes: the identity's tenant is always written as `tenant_id`, and its subject as `id` and `user_id`.

```text
":root { tenant-context-key: org_id; user-audit-key: user_id; }"
```

The first setting tells `TenantFilterTransformer` to read `org_id` instead of `tenant_id`:

- Nothing maps `AppIdentity.TenantId` to `org_id`, so `org_id` must arrive as a raw claim on the authenticated principal (for example, a custom JWT claim).
- A single-valued claim is used as the tenant value. A caller with no `org_id` claim — including a local-auth or OIDC user whose tenant landed in `tenant_id` — or with multiple `org_id` values is refused; the filter never falls back to `tenant_id` and never serves unscoped rows.
- A client can never supply `tenant-context-key` or `user-audit-key` through wire context.

The second setting stamps actor columns with `user_id`, the caller's subject as the mapper writes it. Do not name a raw token claim such as `sub` here: under the default JWT inbound claim map `sub` is renamed and absent, and where it is present it arrives as a string array. Any write whose `user-audit-key` value is not a single value is refused.

For additional row-level filters, map columns to claims with `auto-filter`:

```text
"dbo.orders { auto-filter: organization_id:org_id,region_id:region; }"
```

## Loading the user context from a SQL function (`user-context-function`)

When who a person is in your application lives in the database (their account, their person row, their grants, the ids they may see), let a SQL function supply the user context. Name it once at model level:

```text
":root { user-context-function: public.sign_in_context }"
```

Each time BifrostQL builds a caller's identity, it calls the function with two parameters, the caller's `user_id` (the provider subject) and their email (and, when you list them, [a request selector and chosen claims](#passing-the-requests-selector-and-extra-claims)), and merges the function's single row into the user context:

```sql
CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
RETURNS TABLE (tenant_id text, person_id uuid, roles text[], visible_person_ids uuid[])
LANGUAGE plpgsql VOLATILE AS $$
BEGIN
  -- First sign-in: bind the subject to the invited person with this verified email.
  UPDATE people p SET auth_subject = p_subject, status = 'active'
   WHERE p.email = p_email AND p.auth_subject IS NULL AND p.status <> 'archived';
  -- person_grants() and visible_people() stand for your own SQL returning text[] and uuid[].
  RETURN QUERY
    SELECT p.account_id, p.id, person_grants(p.id), visible_people(p.id)
      FROM people p
     WHERE p.auth_subject = p_subject AND p.status <> 'archived';
END $$;
```

Metadata then reads the keys like any claim: `tenant-filter` reads `tenant_id`, `user-audit-key: person_id` stamps actors, `policy-*` rules and transition brackets read `roles` and `permissions`, bypass roles read `roles`, and `auto-filter: person_id:visible_person_ids` reads the array.

### What the row does to the context

| Column | Effect |
|---|---|
| Any column | Becomes a user-context key of the same name, replacing the provider's value. `tenant_id` and `tenant_ids` may come from here. |
| `roles`, `permissions` | Unioned with the token's own (case-insensitive). An array column, or a comma-separated string on engines without arrays (`'staff, reviewer'`). |
| An array column | Stays an array claim, so `auto-filter` compiles it to `IN`. An empty array matches no rows. |
| A NULL column | Removes the key, so a NULL `tenant_id` leaves the caller with no tenant (refused by `tenant-filter`), never the provider's. |
| A reserved column | Refuses every caller (see below). |

### Who is refused

- **No row: 403.** The person is unknown, archived, or bound to another subject. The HTTP mounts answer `403` ("The caller identity is not accepted by this deployment."); pgwire, RESP and LDAP refuse the login; gRPC and MCP refuse the call.
- **The database fails: 503, never served from claims.** A fault of the database rather than of the call (unreachable, a pool timeout, a killed connection, a statement or lock timeout, a deadlock) is logged as a server fault (Error level, with the cause). Nothing was decided about the caller, so the HTTP mounts answer `503` with `Retry-After` and the message "The server could not check who you are because a service it depends on is unavailable. Try again shortly.", and gRPC answers `UNAVAILABLE`; a client retries instead of signing the user out. A pooled connection the server killed before the call committed (SQLSTATE `57P01`, class `08`) is retried once on a new connection first, so a database restart does not refuse the next caller. pgwire, RESP and LDAP refuse the login.
- **The function fails or breaks its contract: refused.** A statement error from the function itself (it raises, it does not exist, a cast fails), more than one row, or two columns with the same name is logged as a server fault and the caller is refused like a missing row: retrying would change nothing. BifrostQL never falls back to the claims-only context, and the driver's text never reaches the caller.
- **A reserved column refuses everyone.** A column named `user_id`, `id`, `sub`, `iss`, `user`, `email`, `email_verified`, `operation_id`, the name-identifier or email claim type, or any name starting with `_` or `bifrost` would let the database rewrite who the caller is, which audit columns, history actors and policy identities record. The check runs on the result's column names before any row is read, so it fails on the first sign-in after the function is deployed, not on some later caller. Return the person's id under a name of your own (`person_id`) and point `user-audit-key` at it.
- **The configured `user-audit-key` is reserved too, once the identity carries it.** When the caller's identity or token already holds a value under the model's `user-audit-key` (say `user-audit-key: oid` and an Entra `oid` claim), a function column of that name refuses the caller the same way, before the transaction commits. The database can't replace the claim the deployment stamps writes with. When the identity carries no such value, the function may supply it, as in the `person_id` pattern above.

### The email and `email_verified`

The function receives the email from the identity only, never from a client. When the provider sends an `email_verified` claim (Google and most OIDC providers do) and it is not `true`, the function receives `NULL` for the email, so an unverified address can never match a person. This holds on every path: on BifrostQL's own OIDC login the claim mapper drops the address before the login gate re-issues the cookie, and a bearer token read without a mapper is checked against its own `email_verified` claim. A provider that sends no such claim (Microsoft Entra ID, local auth) is trusted as is. Microsoft's `email` claim is not always verified, so match by email only to bind the subject on first sign-in, and from then on match by subject, as the example does: a later change of email at the provider can then never move a subject onto another person.

### Transaction, cost and caching

- **Its own short transaction.** The call runs on its own connection in its own transaction. It commits only when the caller is admitted (exactly one row, no reserved column), so a first-sign-in binding the function writes persists only for an accepted sign-in. No row, two rows, a reserved column or an error roll it back.
- **Writing needs PostgreSQL.** On PostgreSQL the function can write (declare it `VOLATILE`). SQL Server forbids side effects in functions, so an inline or multi-statement table-valued function there can only read; bind subjects some other way and match on email and subject together.
- **Once per projection, never cached.** Like the grant resolver, the function runs every time an identity is projected, so a change in the database takes effect on the next request: once per HTTP request, binary WebSocket message, gRPC call and MCP tool call, and once per connection login on pgwire, RESP and LDAP (see [When the resolver runs by transport](#when-the-resolver-runs-by-transport)). Nothing caches the result; only the policy gate built from it is shared within one request scope. Keep the function cheap and its write idempotent, since it runs on every request.
- **Before the grant resolver.** The function runs first, so an `IGrantResolver` sees the database's `tenant_id`, roles and permissions in its `AppIdentity`.

### Every front door

The function runs inside the default `IBifrostAuthContextFactory.CreateUserContextAsync`, the one projection every front door awaits: the GraphQL, OData, S3, feeds, chat, app-metadata, saved-objects and binary WebSocket mounts, gRPC, MCP, pgwire, RESP and LDAP. A fixed service identity (the Prometheus scrape identity) is projected the same way, so the function must answer for it too, or the scrape is refused. A host factory that decorates the default one must await its `CreateUserContextAsync`. The synchronous `CreateUserContext` cannot call the function without blocking, so it refuses an authenticated caller whenever a function is named, or might be (an endpoint with a metadata source whose model has not loaded yet).

### Configuration rules

- **Schema-qualified, quoted.** The value is exactly `schema.function`, each part letters, digits and underscores. A bare name is refused because PostgreSQL would resolve it through `search_path`, where a same-named function in another schema could answer. Both parts are quoted through the database's identifier quoting, so `public.Sign_In` calls `"public"."Sign_In"` (case-sensitive on PostgreSQL). Every argument, the [extra ones](#passing-the-requests-selector-and-extra-claims) included, is a bound parameter.
- **PostgreSQL and SQL Server only.** Model load refuses the key on SQLite and MySQL, which have no table-valued functions.
- **One endpoint per host.** Identity is host-wide. In a multi-database host at most one endpoint may name a function, and its connection runs the call; two endpoints naming one refuse every authenticated caller. The key is read from the endpoint's base model, so a profile's metadata cannot add or change it.
- **Hosts that name no function pay nothing.** When an endpoint's metadata comes only from the `Metadata` configuration rules, BifrostQL decides at startup whether it names a function, so a host without one never touches the database to build an identity. An endpoint that also reads metadata from a file or database source might get the key from there, so its model is loaded the first time an authenticated caller arrives (it then stays cached); if that load fails, for example because the database is down, the caller is refused rather than served without the function. An endpoint with no connection string configured yet names nothing.

### Passing the request's selector and extra claims

The two fixed arguments identify the person. To let the function also choose *which* of the person's accounts a request acts in, or apply a rule that depends on how they signed in, list extra arguments with `user-context-function-args`:

```text
":root { user-context-function: public.sign_in_context; user-context-function-args: cookie:five_account, header:X-Five-Account, claim:identity_provider, claim:amr, claim:organization, claim:scope }"
```

They are passed in order, after the user id and the email, each as a bound `text` parameter. So that function takes eight parameters:

```sql
CREATE FUNCTION public.sign_in_context(
    p_subject text, p_email text,
    p_account_cookie text, p_account_header text,   -- cookie:five_account, header:X-Five-Account
    p_idp text, p_amr text, p_org text, p_scope text) -- the four claim: entries
RETURNS TABLE (tenant_id uuid, person_id uuid, roles text[], refusal text)
LANGUAGE plpgsql VOLATILE AS $$
DECLARE wanted uuid := nullif(coalesce(p_account_header, p_account_cookie), '')::uuid;
BEGIN
  RETURN QUERY
    SELECT m.account_id, m.person_id, m.grants, NULL::text
      FROM memberships m
     WHERE m.auth_subject = p_subject
       -- The account asked for, when the person is a member there; otherwise the last one used.
     ORDER BY (m.account_id = wanted) DESC NULLS LAST, m.last_signed_in_at DESC
     LIMIT 1;
END $$;
```

| Entry | Value passed |
|---|---|
| `cookie:<name>` | The request cookie of that name. |
| `header:<name>` | The request header of that name (several values joined with `, `). |
| `claim:<type>` | The signed-in identity's claim of that type. Several claims of the type, or a JSON array value, are joined with single spaces (`amr` of `["pwd","otp"]` arrives as `pwd otp`); a JSON object value is its keys joined with spaces (Keycloak's `organization` claim `{"acme":{…}}` arrives as `acme`). A claim the token handler renamed on the way in (`amr` becomes a Microsoft URI unless inbound claim mapping is off) is found under its raw name too. |

- **A missing value is `NULL`**, and so is a value longer than 256 characters (logged as a warning naming the argument, never its value).
- **Cookies and headers are read only on HTTP front doors.** The GraphQL, OData, S3, feeds, chat and binary WebSocket mounts pass them. gRPC passes `NULL` (its metadata is not a browser request), and so do MCP, pgwire, RESP and LDAP, which have no HTTP request to read. Claims are passed on every front door.
- **They are requests, not facts.** A cookie or header is whatever the client sent. The function decides what it may select (an account the person is a member of, as above) and must never trust it as a claim: a value naming an account the person does not belong to should be ignored, not refused, so a stale cookie never locks anyone out. Nothing a client sends becomes a user-context key by itself; only the function's returned columns do.
- **Claims survive the session cookie.** BifrostQL's OIDC login re-issues the session cookie in its own claim shape. The claims named by `claim:` entries are kept on that cookie (all but `iss`), so the function receives them on every later request of the session, not only the first. The OpenID Connect handler drops a few claims before that (`acr`, `aud`, `nonce` among them), so name only claims the provider puts in the ID token or the userinfo response.
- **Token callers.** A call made with an [API token](#api-tokens-from-a-table) passes the arguments the same way: cookies and headers from that request, claims from the token caller. A token carries no sign-in, so its caller has only the claims the token scheme issues: the subject (`http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier`), the email, `bifrost:provider` (`api-token`), `bifrost:api_token` (the row's id), `bifrost:api_token_person` and, on a read-only token, `bifrost:read_only` (`true`). A claim only a sign-in brings (`amr`, `identity_provider`, an IdP's `scope`) is `NULL`, so a function that requires one (a second factor, say) refuses every token, which is usually what you want; to answer tokens differently, also list `claim:bifrost:provider` and branch on `api-token`. The token check calls the function with these same values before the call runs, so the person it admits is the person the call runs as.
- **Checked at model load.** An entry that is not `cookie:`, `header:` or `claim:`, a cookie or header name that is not an HTTP token, or the key without `user-context-function` fails model load. On PostgreSQL, model load also reads the function's parameter count from `pg_proc` and refuses a function that cannot be called with two plus the listed number of arguments, naming both counts.

## API tokens from a table

Personal API tokens are opaque, revocable bearer tokens that live in a table you own. A person
makes one on their profile, sees it once, and calls `/graphql`, `/odata`, the binary WebSocket or
gRPC with it; the call runs as that person, with exactly their grants (or read-only), in their
account. Revoking the row stops the token on the next call. Turn them on with a root `ApiTokens`
section:

```json
"ApiTokens": {
  "Table": "public.api_tokens",
  "Prefix": "acme_pat_"
}
```

The table holds one row per token. The column names are the feature's contract; add your own
(a tenant column) beside them:

```sql
CREATE TABLE api_tokens (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  account_id uuid NOT NULL,
  person_id uuid NOT NULL REFERENCES people ON DELETE CASCADE,
  name text NOT NULL,
  token_prefix text NOT NULL,                        -- 'acme_pat_3f9a', shown in lists
  token_hash bytea NOT NULL UNIQUE,                  -- SHA-256 of the token
  read_only boolean NOT NULL DEFAULT false,
  expires_at timestamptz, revoked_at timestamptz, last_used_at timestamptz
);
```

```text
"public.api_tokens { tenant-filter: account_id; policy-actions: read, update, delete; policy-row-scope: person_id = {person_id}; policy-write-deny: person_id,token_prefix,read_only,expires_at,last_used_at,name }",
"public.api_tokens.token_hash { visibility: hidden }"
```

BifrostQL refuses to serve tokens (every token call fails as a server fault, logged) from a table
whose metadata would let a caller forge or widen one: `token_hash` must be `visibility: hidden`,
`policy-actions` must give callers no `create`, and `person_id`, `token_prefix`, `read_only` and
`expires_at` must be in `policy-write-deny`. With that metadata a person lists, revokes (`update` of `revoked_at`) and deletes only their own
tokens through GraphQL, and nobody reads a digest. The table needs no `create` action: tokens are
minted only by the endpoint below.

| Setting | Default | Meaning |
|---|---|---|
| `Table` | required | The token table (`schema.name`, or a name unique across schemas). |
| `Prefix` | required | Every token starts with it: 3 to 32 letters, digits or `_`, starting with a letter. A bearer token with this prefix is checked against the table; any other goes to the JWT bearer or cookie scheme as before. |
| `People:Table`, `People:Key` | the table and key `person_id` references | The people table, when `person_id` has no foreign key. |
| `People:SubjectColumn` | `auth_subject` | The person's sign-in subject, written by your `user-context-function` at sign-in. |
| `People:EmailColumn` | `email` | The person's email: passed to the function, and the Basic username on OData. |
| `PersonContextKey` | `person_id` | The user-context key your function returns the person's id under. |
| `Path` | `/auth/api-tokens` | The mint endpoint. |
| `Endpoint` | the single endpoint | The GraphQL endpoint whose database holds the table, on a multi-database host. |

### What a token is, and what is stored

A token is the prefix followed by 43 base62 characters: 256 bits from the operating system's
cryptographic random generator. Only its SHA-256 digest is stored, in `token_hash` (bytes, or
lowercase hex in a text column), plus `token_prefix` (the prefix and the next four characters) so a
list can tell tokens apart. The plaintext exists once, in the mint response. A stolen database
backup holds no usable token: the digest cannot be turned back into one, and with 256 random bits
there is nothing to guess. A presented token is looked up by its digest and the stored digest is
compared with the presented one in constant time.

### How a call is checked

On every call (nothing is cached, so revoking, expiring or archiving takes effect on the very next
call), `Authorization: Bearer <Prefix>…` authenticates when:

1. the token has the deployment's shape (the prefix and exactly 43 base62 characters);
2. a row has its digest, with `revoked_at` empty and `expires_at` empty or in the future;
3. the person the row names has a stored subject; and
4. the model's [`user-context-function`](#loading-the-user-context-from-a-sql-function-user-context-function),
   called with that person's stored subject and email, still returns a row for them, and that row's
   `person_id` (`PersonContextKey`) is the token's person. A row with no `person_id` refuses the
   token: the function must say which person it resolved. The function gets its
   [extra arguments](#passing-the-requests-selector-and-extra-claims) here exactly as the call's
   projection will: cookies and headers from the token request, and claims from the token caller,
   which has only the token's own claims (see "Token callers" there). So a selector that would move the call
   into another membership's person is refused here, with `401`.

Anything else is `401`. The call then runs exactly as that person's sign-in does: the request is
projected through the same user-context function, grant resolver, tenant filter and audit columns.
An archived person, whom the function no longer returns, has every token refused. A token minted
for one membership of a person who belongs to two accounts cannot act in the other: the function
must resolve the same `person_id`. `last_used_at` is written at most once a minute per token. A binary WebSocket or chat stream
opened with a token re-reads the token's row before each message and closes when it has been
revoked or has expired.

The token scheme answers for the whole host, not only BifrostQL's routes: your own controllers
behind `[Authorize]` see the token's person as signed in (with the `bifrost:provider` claim
`api-token`, and `bifrost:read_only` `true` on a read-only token). BifrostQL enforces read-only on
its own front doors only; a host route that writes must check those claims, or require the cookie
scheme.

Name a `user-context-function` when you use API tokens: without one, check 4 cannot run, so
nothing but `revoked_at` and `expires_at` stops a token of a person who has left.

### `POST /auth/api-tokens`

A signed-in person mints a token for themself:

```bash
curl -X POST https://app.example.com/auth/api-tokens -b cookies.txt \
  -H 'Content-Type: application/json' \
  -d '{"name": "Power BI", "read_only": true, "expires_at": "2027-06-30T00:00:00Z"}'
```

```json
{"id": "6c1f…", "name": "Power BI", "token": "acme_pat_3f9aQ…", "token_prefix": "acme_pat_3f9a", "read_only": true, "expires_at": "2027-06-30T00:00:00.0000000Z"}
```

- `name` (required, at most 200 characters), `read_only` (required, `true` or `false`), and
  `expires_at` (optional, in the future). Any other field is refused with 400.
- The row is inserted through BifrostQL's write path as the caller, so the tenant filter,
  auto-filter, audit columns and history apply. BifrostQL alone writes `person_id` (the caller's
  own, from `PersonContextKey`), `token_prefix` and `token_hash`.
- Only a signed-in browser session may mint: a request carrying any `Authorization` header (an API
  token, an app's bearer token) is refused with 401, so no token, and no third-party app, can mint
  itself a longer-lived or writable credential. A read-only caller is refused with 403. The body
  must be `application/json`, which a cross-site form cannot send.
- The answer is `201` with `Cache-Control: no-store`; the token appears nowhere else.

### Read-only callers

A caller whose user context has `read_only` true can read and cannot write. Every mutation
operation, `_batch` and file upload is refused before it runs, with

```json
{"errors": [{"message": "This token can only read. Make a token that can write.", "extensions": {"code": "TOKEN_READ_ONLY"}}]}
```

and the same refusal stops a write through every other front door (OData, gRPC, S3, MCP), at the
write pipeline. Queries are answered as usual.

Two things set it:

- **A read-only API token** (`read_only` on its row). It is set after the user-context function
  runs, so no function column can clear it.
- **Your `user-context-function`**, by returning a boolean `read_only` column. Use it for a
  person who may only read, or for a caller whose access token was granted a read-only scope by
  your identity provider: the function decides from what it knows of the caller and returns
  `read_only = true`.

The flag only ever restricts: once set for a request, nothing a client sends clears it.

## Loading grants per request (`IGrantResolver`)

Claims baked into a token live as long as the token does — a JWT issued for weeks still carries the permissions the user had at sign-in. When your capability set lives in the database and a permission change must take effect *when made*, register a grant resolver. It runs once per identity projection for authenticated principals, at the single point every transport assembles the user context. Its result is added to the `permissions` context key before any policy, tenant, or filter module reads the context.

```csharp
builder.Services.AddBifrostGrantResolver(async (identity, sp, ct) =>
{
    // Track shape: the user's profile row carries a text[] of capabilities.
    await using var conn = sp.GetRequiredService<NpgsqlDataSource>().CreateConnection();
    return await conn.QuerySingleAsync<string[]>(
        "SELECT capabilities FROM permission_profiles WHERE user_id = @id",
        new { id = identity.Id }) ?? Array.Empty<string>();
});
```

Or register it as a scoped service: `builder.Services.AddBifrostGrantResolver<MyGrantResolver>()` where `MyGrantResolver : IGrantResolver`.

### When the resolver runs by transport

Nothing memoizes identity projection, so how often the resolver runs depends on how often each transport projects:

| Transport | Projection frequency | When grant changes take effect |
|---|---|---|
| HTTP mounts (GraphQL, OData, S3, Feeds, `/_chat`, `/_app-metadata`, `/_saved-objects`, `/_blob`) | Once per HTTP request | Next request |
| Binary WebSocket (`/bifrost-ws`) | Once per message (in that message's DI scope) | Next message |
| gRPC | Once per RPC call | Next call |
| MCP | Once per tool call | Next tool call |
| pgwire, RESP, LDAP | Once per connection, at login/bind | Next connection |
| Prometheus `/metrics` | Once per row-scoped metric per scrape, for the fixed service identity (in its own DI scope) | Next scrape |

### Contract and behavior

#### Cost and async execution

Budget one database read each time BifrostQL projects an identity. Caching and its revocation policy are up to the application — if you cache, you decide how stale a grant may be. Every Bifrost transport gate awaits the resolver asynchronously, so no thread blocks on the read, but keep the query bounded because it runs on every projection.

#### Projection seam (`IBifrostAuthContextFactory`)

Every Bifrost gate awaits `IBifrostAuthContextFactory.CreateUserContextAsync`, where the default factory runs the resolver. Host-written front doors and decorators over the default factory must await `CreateUserContextAsync` too. The synchronous `CreateUserContext` cannot await a resolver: when a resolver is registered, calling `CreateUserContext` for an authenticated principal throws `InvalidOperationException` instead of blocking or dropping grants, and every gate treats that throw as a refused identity. A host factory that implements only the sync method keeps working (the interface's default `CreateUserContextAsync` calls it), whereas a decorator that forwards only the sync method is refused while a resolver is registered.

#### Union semantics, failures, and cancellation

- **Union, never replacement.** Returned grants are unioned into `permissions`. A `null` result is treated as empty, leaving the identity's own mapped permissions intact. `permissions` is an identity-owned key, so client-supplied wire context can never add to it.
- **Fail closed on errors.** If the resolver throws, BifrostQL wipes the `permissions` set for that projection (including pre-resolver permissions) and logs a `Warning` naming the identity id. The exception does not reach the caller; policies needing the missing grant return a policy deny rather than a server error. Token `roles` are not resolver-sourced and remain intact. The next projection runs the resolver again.
- **Cancellation refuses the caller.** If the resolver throws after the request cancellation token was cancelled — whatever exception type the driver raises (for example `SqlException`) — BifrostQL propagates an `OperationCanceledException` and refuses the caller rather than serving an empty permission set.

#### Tenant and raw claims in the resolver

The resolver runs before any model is resolved, so `identity.TenantId` holds the `tenant_id` value (the mapper's, or the `user-context-function`'s when the model names one), not a custom `tenant-context-key`. If your model sets `tenant-context-key: org_id` from a raw `org_id` claim, `identity.TenantId` is `null` while the tenant filter still scopes by `org_id`.

To read a custom claim across every transport (including pgwire, RESP, and LDAP, where no `IHttpContextAccessor` exists), read `identity.Claims`: it holds the principal's raw claims as case-insensitive `string[]` values (`identity.Claims.TryGetValue("org_id", out var org)`). Key per-tenant grants on `identity.TenantId` when using the default `tenant_id` key (since an OIDC mapper may produce `TenantId` from a differently named claim like `tid`), and on a single-valued `identity.Claims[<tenant-context-key>]` only when `tenant-context-key` names a raw claim the mapper does not own.

#### Scoped lifetime and `IPolicyGateAccessor`

An endpoint that calls `GetBifrostUserContextAsync()` and then awaits `IPolicyGateAccessor.GetAsync()` projects twice and runs the resolver twice. Pass the context instead (`GetAsync(userContext)`) so projection runs once and the gate answers for the same identity the endpoint writes under. `IPolicyGateAccessor` holds one gate per DI scope and rebuilds it if a supplied context's user id, roles, or permissions differ from the last call. Resolving `IPolicyGateAccessor` from the root container (captured by a singleton) throws `InvalidOperationException`.

In a SignalR hub that projects through `Context.GetHttpContext()`, `RequestServices` lives for the entire connection. The resolver still runs on each projection, but any fields it caches on a scoped instance live until the client reconnects.

## Non-HTTP transports

Every non-HTTP protocol adapter authenticates on its own wire protocol and projects the resulting `ClaimsPrincipal` through the same `IBifrostAuthContextFactory` seam used by HTTP:

| Transport | Wire authentication | Guide |
|---|---|---|
| PostgreSQL wire protocol (pgwire) | `IPgCredentialStore` (SCRAM-SHA-256 or cleartext over TLS) | [PostgreSQL Wire Protocol (pgwire)](/BifrostQL/guides/pgwire/) |
| Redis wire protocol (RESP) | `IRespCredentialStore` (`AUTH` or inline `HELLO ... AUTH`) | [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/) |
| LDAP directory | `ILdapCredentialStore` + `ILdapPasswordHasher` (simple bind over LDAPS or StartTLS) | [LDAP Directory Endpoint](/BifrostQL/guides/ldap/) |
| gRPC | HTTP/2 bearer token via ASP.NET Core `UseAuthentication()` | [gRPC Endpoint](/BifrostQL/guides/grpc/) |
| Binary WebSocket (`/bifrost-ws`) | HTTP upgrade principal (cookie or bearer) | [Binary Transport](/BifrostQL/guides/binary-transport/) |
| MCP server | `McpAuthOptions` (`FailClosed` by default; `Bearer` via `ValidateBearerToken` or `IMcpCredentialStore`) | [MCP Server (Agent Tools)](/BifrostQL/guides/mcp-server/) |

## Disabling authentication

For development, testing, or a cookie-only local-auth host, set `DisableAuth` to `true`:

```json
{
  "BifrostQL": {
    "DisableAuth": true
  }
}
```

`DisableAuth` skips the login gate (`UseUiAuth`) and the `UseAuthentication()` call that `UseBifrostQL()` normally adds. What happens on a request depends on whether the host authenticated the caller itself:

- **No authenticated principal (anonymous request):** the caller gets an empty user context with no placeholder identity. Tenant-filtered tables refuse every request, and actor columns (`created-by`, `updated-by`, `deleted-by`, `soft-delete-by`) and the history `actor` are stamped NULL, so a NOT NULL actor column fails the write.
- **Already authenticated by the host:** `BifrostHttpMiddleware` still projects `HttpContext.User` through `IBifrostAuthContextFactory`, so the caller gets its full `AppIdentity` and user context. Local-auth-only hosts run this way by calling `app.UseAuthentication()` and `app.UseBifrostLocalAuth()` alongside `DisableAuth: true`.

## CORS

If your GraphQL client runs in a browser on a different origin, configure CORS:

```csharp
builder.Services.AddCors();

var app = builder.Build();
app.UseCors(x => x.AllowAnyMethod().AllowAnyHeader().AllowAnyOrigin());
app.UseAuthentication();
app.UseBifrostQL();
```

For production, restrict the allowed origins:

```csharp
app.UseCors(x => x
    .WithOrigins("https://your-app.com")
    .AllowAnyMethod()
    .AllowAnyHeader()
    .AllowCredentials());
```

When you use cookie-based local auth or the OIDC cookie re-issue path from a browser on a different origin, the client must send credentials and CORS must allow them — use `.AllowCredentials()` with explicit origins (it cannot be combined with `.AllowAnyOrigin()`).

## Related

- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/)
- [Multi-Tenant Org Model](/BifrostQL/guides/org-model/)
- [Compliance Controls (HIPAA, SOX, PCI)](/BifrostQL/guides/compliance-controls/)
- [Rotating Field-Encryption Keys](/BifrostQL/guides/field-encryption/)
