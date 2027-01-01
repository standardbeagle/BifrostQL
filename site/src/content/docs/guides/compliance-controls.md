---
title: "HIPAA, SOX, and PCI DSS Controls in BifrostQL"
description: "Map HIPAA 164.312, SOX ITGC, and PCI DSS v4.0.1 requirements to BifrostQL local-auth and data controls, plus the gaps your host or IdP owns."
---

If your .NET API serves SQL data under HIPAA (45 CFR 164.312), SOX IT general controls (ITGC), or PCI DSS v4.0.1, you need to know what the API layer handles and what your deployment still owns. BifrostQL ships local database-backed login with multi-factor authentication (MFA), account lockout, password rules, and an auth audit trail, alongside opt-in access policies, column encryption, and change history. If you only need login endpoints or OpenID Connect (OIDC) claim mapping, see [Authentication](/BifrostQL/guides/authentication/) or [`LocalAuthOptions`](/BifrostQL/reference/host-options/#localauthoptions).

The session, lockout, password, MFA, and auth-audit controls on this page apply only to local database-backed sign-in (`AddBifrostLocalAuth`). When users sign in through your own OIDC identity provider (IdP), your host's cookie settings and your IdP own those controls instead.

Nothing here makes a deployment compliant on its own. An assessor evaluates your database, host, network, and processes, and no code or test proves that a control fulfills a numbered requirement.

## Framework summary

This table is an index from each requirement area to the related BifrostQL control and the section that explains its limits.

| Requirement area | Related BifrostQL control | What you still own |
|---|---|---|
| PCI `8.2.1`, HIPAA `164.312(a)(2)(i)` (unique user ID) | Local-auth sessions carry each user's stable `IdColumn` value (`AppIdentity.Id`). | Your user table and IdP must keep user IDs unique. |
| HIPAA `164.312(a)(1)`, PCI `7`, SOX ITGC (least privilege) | Row/column policies and tenant isolation restrict queries and writes ([Authorization](/BifrostQL/guides/authorization/)). | Your team defines roles, grants, and least-privilege database credentials. |
| PCI `8.2.5`, SOX ITGC (access termination) | Auth endpoints revoke sessions right away, and `DisabledColumn` blocks disabled accounts on revalidation ([Session revocation](#session-revocation-idle-checks-and-password-limits)). | Ending local access takes two steps: your host sets the disabled flag on the account and calls admin revoke; your host and IdP handle OIDC revocation. |
| PCI `8.2.6` (90-day inactive accounts) | `DisabledColumn` reads a disabled flag on local-auth accounts. | Your host must run an inactivity job to set that flag ([Gaps](#gaps)). |
| PCI `8.2.8`, HIPAA `164.312(a)(2)(iii)` (automatic logoff) | Local auth refuses and revokes idle sessions on the next request past `SessionIdleTimeout` ([Session revocation](#session-revocation-idle-checks-and-password-limits)). | Your host and IdP manage OIDC cookie and session lifetimes ([Gaps](#gaps)). |
| PCI `8.3.2` (credential storage) | Local auth hashes passwords with PBKDF2-HMAC-SHA512 and seals MFA secrets with AES-256-GCM ([How local-auth controls behave](#how-local-auth-controls-behave)). | Your host must protect root encryption keys and database credentials. |
| PCI `8.3.4` (invalid-attempt lockout) | Local auth locks accounts in SQL after repeated failures and enforces per-process rate windows ([Session revocation](#session-revocation-idle-checks-and-password-limits)). | Your infrastructure needs an edge rate limiter across nodes, and your IdP handles OIDC lockout ([Gaps](#gaps)). |
| PCI `8.3.6`, `8.3.7` (password strength and reuse) | The password-change endpoint checks length, character, and history rules ([Session revocation](#session-revocation-idle-checks-and-password-limits)). | Your host must validate passwords created, seeded, or imported directly into the user table. |
| PCI `8.3.9` (password rotation) | `MaxPasswordAge` blocks expired local-auth passwords until changed ([Local-auth options](#local-auth-options-and-controls)). | Your team decides whether to enable rotation, which PCI `8.3.9` asks for only where a password is the sole factor. |
| PCI `8.4.1`, `8.4.2`, `8.5.1` (MFA); HIPAA `164.312(d)` (person or entity authentication); SOX ITGC (logical access) | Local auth enforces a Time-based One-Time Password (TOTP, RFC 6238) second factor that helps verify user identity ([Multi-factor authentication flow](#multi-factor-authentication-flow)). | Your IdP must handle MFA for OIDC and phishing-resistant sign-in; non-local surfaces aren't asked for the second factor ([Gaps](#gaps)). |
| PCI `10.2.1.2`, `10.2.1.4`, `10.2.1.5`, `10.2.2`; HIPAA `164.312(b)`; SOX ITGC (auth audit) | Local auth logs sign-ins, failures, lockouts, credential changes, MFA events, and auth-admin actions ([Audit trail](#audit-trail)). | Your host must log GraphQL policy refusals, data or schema admin edits, and any affected-resource fields required. |
| PCI `10.2.1.1` (read-access audit) | BifrostQL doesn't record reads by itself. | A custom [`IQueryObserver`](/BifrostQL/guides/extensibility/#query-observers) can record them, though BifrostQL logs and swallows observer exceptions so it doesn't stop a read when it fails; an audit that must refuse the read on failure belongs in the database or a proxy ([Gaps](#gaps)). |
| PCI `10.3`, `10.5.1`; HIPAA `164.312(b)`; SOX ITGC (audit retention) | BifrostQL never edits `_bifrost_auth_audit` and forwards events through logs and `IAuthAuditSink` ([Forward events](#forward-events-with-iauthauditsink)). | Your operator owns 12-month retention, 3-month immediate availability, and log tamper protection ([Gaps](#gaps)). |
| HIPAA `164.312(c)(1)`, SOX ITGC (change trail and attribution) | Opt-in [Change history](/BifrostQL/guides/change-history/) records before/after writes in-transaction, and `AuditMutationTransformer` fills actor columns ([Audit trail](#audit-trail)). | Your DB operator must restrict direct SQL writes and protect history tables from edits. |
| SOX ITGC (segregation of duties) | Opt-in [Approval workflows](/BifrostQL/guides/approval-workflows/) can require a second approver ([Data protection](#data-protection)). | Your host must turn off self-approval and manage approver roles ([Data protection](#data-protection)). |
| PCI `3.5`, HIPAA `164.312(a)(2)(iv)` (stored data encryption) | [Field encryption](/BifrostQL/concepts/field-encryption/) encrypts declared columns and masks unauthorized roles ([Data protection](#data-protection)). | Your DB operator and assessor own whole-database encryption and PCI `3.5` scope ([Gaps](#gaps)). |
| PCI `3.6`, `3.7`, `3.7.4` (key management) | [Key rotation](/BifrostQL/guides/field-encryption/) sweeps encrypted columns online with new data encryption keys (DEKs) ([Data protection](#data-protection)). | Your host owns root-key rotation and ASP.NET Core Data Protection cookie keys ([Gaps](#gaps)). |
| PCI `4.2`, HIPAA `164.312(e)(1)` (transport encryption) | Wire adapters (BifrostQL's protocol endpoints other than GraphQL: pgwire, RESP, LDAP, and gRPC) can run over TLS, and gRPC `RequireTls` refuses cleartext HTTP/2. | Your host owns TLS termination on Kestrel, proxies, and enabled wire adapters ([Gaps](#gaps)). |
| PCI `1.x`, SOX ITGC (network segmentation) | Wire adapters bind loopback by default ([Protocol adapters](/BifrostQL/concepts/protocol-adapters/)). | Your operator owns firewalls, segmentation, and any listener widened past loopback ([Gaps](#gaps)). |

## Configure local auth and audit forwarding

Before starting this host, create your app-user table (holding your ID, login, password-hash, and optional disabled columns). You also need to register an `IRootKeyProvider` (which supplies the root wrapping key) and a durable `IDataEncryptionKeyStore` (which stores wrapped data keys) for `MfaKeyRef`, the key reference (such as `"config:mfa"`) that seals TOTP secrets. See [Register local auth](/BifrostQL/guides/authentication/#1-register-local-auth) for that setup.

```csharp
using BifrostQL.Server;
using BifrostQL.Server.Auth;

var builder = WebApplication.CreateBuilder(args);

// Register an IRootKeyProvider and a durable IDataEncryptionKeyStore for MfaKeyRef.
builder.Services.AddBifrostLocalAuth(
    builder.Configuration.GetConnectionString("bifrost")!,
    options =>
    {
        options.SessionIdleTimeout = TimeSpan.FromMinutes(15);          // default: 15 min
        options.SessionLifetime = TimeSpan.FromHours(8);                // default: 8 h
        options.SessionRevalidationInterval = TimeSpan.FromMinutes(1);  // default: 1 min
        options.MaxConcurrentSessions = 3;                              // default: null (no cap)
        options.LockoutThreshold = 10;                                  // default: 10
        options.LockoutDuration = TimeSpan.FromMinutes(30);             // default: 30 min (null = until unlocked)
        options.DisabledColumn = "is_disabled";                         // default: null; set only if your table has one
        options.AdminRole = "security_admin";                           // default: null
        options.RequireMfa = true;                                      // default: true
        // When RequireMfa = false, scope MFA to specific roles instead:
        // options.RequireMfaForRoles.Add("security_admin");
        options.MfaKeyRef = "config:mfa";                               // required while RequireMfa is true
    });

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseAuthentication();
app.UseBifrostLocalAuth();
app.UseBifrostQL();
await app.RunAsync();
```

Add these for production when you want Security Information and Event Management (SIEM) forwarding (`SiemAuthAuditSink` is defined [below](#forward-events-with-iauthauditsink)) or password rotation:

```csharp
// Before AddBifrostLocalAuth:
builder.Services.AddHttpClient("siem", client => client.BaseAddress = new Uri("https://siem.example.com"));
builder.Services.AddSingleton<IAuthAuditSink, SiemAuthAuditSink>();

// Inside AddBifrostLocalAuth options (seeded passwords have no change date and hit 403 password_expired on first sign-in):
options.MaxPasswordAge = TimeSpan.FromDays(90); // default: null
```

:::caution[`BifrostQL:DisableAuth = true` skips the login gate]
With `BifrostQL:DisableAuth = true`, `UseBifrostQL()` installs no login gate, so protect `/graphql` in `Program.cs` (see [Register local auth](/BifrostQL/guides/authentication/#1-register-local-auth)) or in metadata. A login gate and `:root { policy-default: deny }` do separate jobs: the gate says who may call `/graphql`, and `policy-default: deny` closes only the tables that have no rules. When you protect tables in metadata, also name a grant in brackets on every action that needs a sign-in, such as `read[member]`. An action with no bracket admits anonymous callers too.
:::

Three startup checks stop this host before it serves requests:

- **Missing `MfaKeyRef`**: `RequireMfa` defaults to `true`, so omitting `MfaKeyRef` fails registration until you configure a key reference or set `RequireMfa = false`.
- **Missing `CREATE TABLE` rights**: Startup fails if the local-auth login can't create its six auth state tables. Give `AddBifrostLocalAuth` its own connection string with table-creation rights, and give the API's login rights on the application tables only (see the two-tier example in [Case Studies](/BifrostQL/case-studies/)).
- **`PasswordHashIterations` below `210,000`**: Setting a lower iteration count fails startup.

### Forward events with `IAuthAuditSink`

Implement `IAuthAuditSink` and register it as a singleton to push every `AuthAuditEvent` to a SIEM or external log pipeline. BifrostQL writes each event in a fixed order: first to `_bifrost_auth_audit`, then to the `BifrostQL.Audit.Authentication` log category at `Information`, and finally to every registered `IAuthAuditSink`:

```csharp
using System.Net.Http.Json;
using BifrostQL.Server.Auth;

public sealed class SiemAuthAuditSink : IAuthAuditSink
{
    private readonly IHttpClientFactory _httpClients;

    public SiemAuthAuditSink(IHttpClientFactory httpClients) => _httpClients = httpClients;

    public async Task WriteAsync(AuthAuditEvent auditEvent, CancellationToken cancellationToken)
    {
        var client = _httpClients.CreateClient("siem");
        using var response = await client.PostAsJsonAsync("/events", auditEvent, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
```

Plain `PostAsJsonAsync` serializes `kind` and `outcome` as integers (`0`, `1`). If your receiver expects enum names instead of numbers, pass `JsonSerializerOptions` with a `JsonStringEnumConverter`; the database table and structured log already write the names.

If writing to `_bifrost_auth_audit` fails or a sink throws, the request fails with `500` and sets no cookie. Because `_bifrost_auth_audit` is written before sinks run, a sink failure still leaves the row in `_bifrost_auth_audit`, which can record `LoginSucceeded` (`Success`) for a sign-in the caller never received.

The `SiemAuthAuditSink` above is fail-closed: awaiting `PostAsJsonAsync` and calling `EnsureSuccessStatusCode()` means an unreachable receiver stops every sign-in, valid or invalid. If you prefer logins to keep working during a receiver outage, buffer events inside your sink and accept that queued events can be lost if the process stops before flushing.

## What sign-ins and audit records look like

Run the host above to inspect `_bifrost_auth_audit` and the console log directly, or register `SiemAuthAuditSink` with `BaseAddress` pointed at a local HTTP listener that answers `200` on `POST /events` to capture the JSON payloads below.

With an unenrolled user (`id = 1`) in the [app-user table](/BifrostQL/guides/authentication/#1-register-local-auth) and `RequireMfa = true`, send three `POST /auth/login` requests to see what callers and auditors get:

```bash
curl -i -X POST http://localhost:5000/auth/login -H "Content-Type: application/json" -d '{"login":"ada@example.com","password":"<password>"}'
```

1. **Wrong password for an existing user**: `/auth/login` returns `401` with an empty body. The audit event records `LoginFailed` (`Failure`) with `subjectId` `"1"` and reason `bad-credentials`.
2. **Unknown login name**: `/auth/login` also returns `401` with an empty body so callers can't tell an unknown account from a wrong password. The audit event records `LoginFailed` (`Failure`) with `subjectId` `null` and reason `unknown-account`.
3. **Correct password for an unenrolled user**: `/auth/login` returns `200`, sets an enrollment-only session cookie (a limited session allowed only on MFA enrollment and logout paths), and returns:

```json
{"status":"mfa-enrollment-required","challenge":null,"expiresAt":null}
```

When the sink is registered against a local listener, those three requests post three JSON objects to `/events`:

```json
{"eventId":"670669c6-...","occurredAt":"2026-12-31T20:58:33.9562681+00:00","kind":1,"outcome":1,"subjectId":"1","actorId":null,"sourceIp":"127.0.0.1","reason":"bad-credentials"}
{"eventId":"...","occurredAt":"...","kind":1,"outcome":1,"subjectId":null,"actorId":null,"sourceIp":"127.0.0.1","reason":"unknown-account"}
{"eventId":"...","occurredAt":"...","kind":0,"outcome":0,"subjectId":"1","actorId":null,"sourceIp":"127.0.0.1","reason":"mfa-enrollment-required"}
```

An enrollment-only session still logs `LoginSucceeded` (`Success`), so exclude `reason` `mfa-enrollment-required` when counting full sign-ins.

All three destinations share one GUID per event: `_bifrost_auth_audit` stores it as 32 hex characters without dashes, while the sink JSON and the log line format the same GUID with dashes. The table row and log line below show a separate sample event (`usr_42` from `203.0.113.10`, rather than the local run above) so you can compare the full dashless and dashed forms side by side. `_bifrost_auth_audit` stores an ISO-8601 UTC timestamp (`O` format):

| `event_id` | `occurred_at` | `kind` | `outcome` | `subject_id` | `actor_id` | `source_ip` | `reason` |
|---|---|---|---|---|---|---|---|
| `9f8e7d6c5b4a3210fedcba9876543210` | `2026-11-17T10:00:00.0000000+00:00` | `LoginFailed` | `Failure` | `usr_42` | `NULL` | `203.0.113.10` | `bad-credentials` |

The same event logs at `Information` under `BifrostQL.Audit.Authentication`:

```text
Auth audit LoginFailed Failure subject=usr_42 actor=(null) source=203.0.113.10 reason=bad-credentials event=9f8e7d6c-5b4a-3210-fedc-ba9876543210
```

- **Log-level filtering**: Filtering the host to `Warning` or higher drops the `Information` log line, while `_bifrost_auth_audit` keeps the row.
- **Omitted fields**: Audit records never contain passwords, hashes, session IDs, cookies, typed login names, TOTP secrets, codes, recovery codes, or challenge tickets. Because `subject_id` stores `IdColumn`, a host whose `IdColumn` holds an email address records that address.

## How local-auth controls behave

### Multi-factor authentication flow

Local-auth MFA uses TOTP for local-auth sign-ins only. Bearer tokens, OIDC sessions, API tokens, and wire adapters aren't asked for the second factor.

- **Enrolled users**: A valid password on `/auth/login` creates no session. Instead, the endpoint returns `mfa-required` and a single-use challenge ticket bound to the user and credential stamp (so a password change voids it). The ticket expires after `MfaChallengeLifetime` (5 minutes) and is spent after `MaxMfaChallengeAttempts` (5) wrong codes. Only `POST {MfaPath}/verify` with a valid TOTP or recovery code creates a session.
- **Replay and clock drift**: Each verified TOTP code advances the user's last-accepted time step using a row-version check and constant-time comparison. One 30-second step of clock drift is accepted, and two steps are refused. Because the accepted time step must strictly increase, replaying a code fails and parallel requests with the same code yield at most one session.
- **Unenrolled users**: Under `RequireMfa`, a valid password issues an enrollment-only session restricted to enrollment and logout paths. Pending enrollment lasts 10 minutes (`MfaEnrollmentTimeout`). Any existing password-only session covered by `RequireMfa` or `RequireMfaForRoles` is revoked at its next check.
- **Missing key for enrolled users**: When `RequireMfa = false`, removing `MfaKeyRef` lets the host start. Already-enrolled users still get `403` `mfa_unavailable` instead of signing in with a password alone.
- **Administrator MFA reset**: Calling `POST {AdminPath}/reset-mfa` deletes the user's second factor, revokes all their sessions, and logs the admin as the actor. If `RequireMfa` or `RequireMfaForRoles` still covers that user, their next valid password returns an enrollment-only session. If neither setting covers them, their next valid password signs them in directly.
- **Secrets and recovery codes**: BifrostQL seals each 32-byte random TOTP secret in `_bifrost_auth_mfa` with AES-256-GCM under `MfaKeyRef`, with authenticated data bound to the user ID. Ten 80-bit recovery codes work once each (shown once and stored as salted SHA-256 hashes). Replacing recovery codes revokes other sessions, and both replacement and enrolled password changes require the second factor.

See [Authentication](/BifrostQL/guides/authentication/#multi-factor-authentication) for the enrollment endpoints.

### Session revocation, idle checks, and password limits

- **Immediate revocation**: Logout and BifrostQL auth or admin endpoints (password change, MFA enable or disable, recovery-code regeneration, admin revoke, and admin MFA reset) revoke server sessions immediately so a copied cookie stops working.
- **Direct user-row edits and account disable**: `DisabledColumn` defaults to `null` and only tells BifrostQL which column to read; your host or an admin must set the flag in the user row. Direct user-row edits (SQL password updates, disabled or deleted accounts, and role, tenant, org, or household changes) take effect at the first request after `SessionRevalidationInterval` has passed. A session that sends no requests keeps its row until it sends one or expires. Ending access right away takes two steps: set the disabled flag on the user row to block new sign-ins, and call the admin revoke endpoint to end active sessions immediately.
- **Idle and lifetime checks**: BifrostQL checks `SessionIdleTimeout` and `SessionLifetime` on activity rather than on a background timer. Those checks run on every HTTP request, every `/bifrost-ws` WebSocket message, and every `/_chat` tool call and stored reply. Activity updates at most once per `min(1 minute, idle timeout / 15)`, so measured idle time can be up to a minute off at the default 15-minute timeout.
- **Ended or enrollment-only sessions**: A revoked, idle, or expired session fails its next check. An enrollment-only session fails the same way on any path outside enrollment and logout. On failure, HTTP requests run as anonymous, `/bifrost-ws` closes with `PolicyViolation`, and `/_chat` ends with a `session-ended` error.
- **Concurrent sessions**: A sign-in past `MaxConcurrentSessions` revokes the user's oldest sessions.
- **Lockout**: Reaching `LockoutThreshold` consecutive failures locks the account in SQL for `LockoutDuration`, returning `401` even for the right password. Unknown logins lock nothing. Setting `LockoutDuration` to `null` keeps the account locked until a user with `AdminRole` unlocks it through the admin unlock endpoint (see [Authentication](/BifrostQL/guides/authentication/#sessions-lockout-and-password-policy) for `{AdminPath}` routes). Wrong or replayed MFA codes increment the same counter, which clears for an enrolled user only when the second factor passes.
- **Rate limits**: Per-process IP and account rate windows run before password hashing or code checks and count separately from the SQL lockout counter. Refusals on login, password change, and `{MfaPath}` endpoints (`verify`, `enroll`, `enroll/confirm`, `disable`, `recovery-codes`) return `429` and emit an audit event with reason `rate-limited` (MFA refusals audit as MFA failures). A `429` clears by itself when `LoginAttemptWindow` (`5 min` by default) is over.
- **Password policy, history, and expiry**: Length, character, and reuse rules run only on the password-change endpoint, returning `400` `{"error":"password_policy","rule":"min_length|max_length|letter_and_digit|reused"}`. Passwords created, seeded, or imported directly into the user table bypass those checks, leave no `_bifrost_auth_password_history` entry, and have no change timestamp. When `MaxPasswordAge` is set, those accounts return `403` `password_expired` on first sign-in until changed.
- **Password hashing**: Local auth uses PBKDF2-HMAC-SHA512 at `PasswordHashIterations` (default and minimum `210,000`). Unlocked logins upgrade older hashes in place without revoking other sessions. Unknown logins and lower-iteration stored hashes still do the configured work, and wrong passwords return before reading MFA state.

### Auth state tables and raw SQL exposure

Session IDs and challenge tickets are 256-bit (32-byte) random values. Clients receive the raw value in the cookie or login challenge response, and the database stores only its SHA-256 hash.

The six state tables (`_bifrost_auth_sessions`, `_bifrost_auth_lockouts`, `_bifrost_auth_password_history`, `_bifrost_auth_audit`, `_bifrost_auth_mfa`, and `_bifrost_auth_mfa_challenges`) live beside the app-user table. BifrostQL creates them at host startup and excludes them from every served GraphQL schema regardless of metadata (`BifrostSystemTables.IsAlwaysHidden`).

:::caution[`_rawQuery` can read auth state tables]
`_rawQuery` runs caller-authored SQL, so when `raw-sql: enabled` is set on a model, a caller holding `raw-sql-role` (default `bifrost-raw-sql`) can `SELECT` the `_bifrost_auth_*` tables by name. Leave `raw-sql` disabled on a model whose database holds local-auth state tables, or grant `raw-sql-role` only to operators who may read session and audit rows.
:::

## Gaps

| Gap | Requirement | Owner | Details |
|---|---|---|---|
| MFA for OIDC users | PCI `8.4.2`, HIPAA `164.312(d)` | IdP | BifrostQL trusts OIDC sign-ins as authenticated, so your IdP must enforce MFA for OIDC users. |
| Cross-node rate limits | PCI `8.3.4`, `8.4.2` | Host | Rate windows are per process while lockout and replay live in SQL, so scale-out deployments need an edge limiter. |
| Phishing-resistant MFA | NIST AAL3 (Authenticator Assurance Level 3) | Host | TOTP isn't phishing-resistant and WebAuthn isn't shipped, so your deployment needs an OIDC provider that offers it where required. |
| OIDC session controls | PCI `8.2.8`, `8.3.4` | Host and IdP | Local-auth timeouts, lockout, revocation, and `_bifrost_auth_audit` cover local auth only; your host's cookie settings and your IdP decide OIDC session behavior. |
| Read-access audit | PCI `10.2.1.1` | Host | BifrostQL doesn't record reads by itself. A custom [`IQueryObserver`](/BifrostQL/guides/extensibility/#query-observers) can record them, though BifrostQL logs and swallows observer exceptions so it doesn't stop a read when it fails; an audit that must refuse the read on failure belongs in the database or a proxy. |
| Inactive-account disable | PCI `8.2.6` (90 days) | Host | `DisabledColumn` honors a flag and nothing sets it on inactivity. Your host must run a scheduled job over `_bifrost_auth_audit` logins and add a separate rule for accounts that have never signed in (they have no login rows). |
| Whole-database encryption at rest | HIPAA `164.312(a)(2)(iv)`, PCI `3.5` (`3.5.1`) | DB operator and assessor | Field encryption covers declared columns only; your assessor judges whether column encryption covers PCI `3.5`, and disk encryption alone doesn't cover stored card numbers on non-removable disks. Your DB operator must add database- or volume-level encryption where whole-database encryption at rest is needed. |
| Root-key and cookie-key rotation | PCI `3.7.4` | Host | BifrostQL ships no root-key re-wrap API ([Rotating keys](/BifrostQL/guides/field-encryption/)). Your host also persists and rotates the ASP.NET Core Data Protection keys that sign session cookies. |
| Transport encryption | HIPAA `164.312(e)(1)`, PCI `4.2` | Host | Your host must terminate TLS on Kestrel, proxies, and every wire adapter you enable. gRPC serves cleartext HTTP/2 (`h2c`) with a startup warning until `RequireTls` refuses cleartext ([gRPC HTTP/2 and TLS](/BifrostQL/guides/grpc/#http2-and-tls)). |
| Audit retention and tamper protection | PCI `10.5.1`, `10.3` | Operator | PCI `10.5.1` calls for at least 12 months of audit history, with at least the most recent 3 months immediately available for analysis, and `10.3` covers protecting logs from alteration. BifrostQL never edits `_bifrost_auth_audit`, though SQL enforces no append-only rule, purge, or hash chain; shipping logs or `IAuthAuditSink` to write-once SIEM storage is one way to protect retention, alongside other immutable, access-restricted log stores. |
| Network segmentation | PCI `1.x` | Operator | Wire adapters bind loopback by default, so widening any listener is the operator's call ([Protocol adapters](/BifrostQL/concepts/protocol-adapters/)). |

## Reference

### Local-auth options and controls

See [`LocalAuthOptions`](/BifrostQL/reference/host-options/#localauthoptions) for full types and ranges, and [Authentication](/BifrostQL/guides/authentication/#sessions-lockout-and-password-policy) for endpoints.

| Requirement | Option (default) | Scope or note |
|---|---|---|
| PCI `8.2.8`, HIPAA `164.312(a)(2)(iii)` automatic logoff | `SessionIdleTimeout` (`15 min`) | BifrostQL checks this timeout on the next request across HTTP, `/bifrost-ws`, and `/_chat`. |
| Absolute session limit | `SessionLifetime` (`8 h`) | Sessions end a fixed time after sign-in, active or not. |
| PCI `8.2.5`, SOX ITGC access termination | `SessionRevalidationInterval` (`1 min`), `DisabledColumn` (`null`), `AdminRole` (`null`) | Endpoints revoke right away; direct user-row edits take effect at the first request after the interval has passed. |
| Concurrent sessions | `MaxConcurrentSessions` (`null`, no cap) | New sign-ins past the cap evict the user's oldest sessions. |
| PCI `8.3.4` lockout | `LockoutThreshold` (`10`), `LockoutDuration` (`30 min`; `null` = until unlocked) | Consecutive password and MFA failures increment the SQL lockout counter. |
| Online-guessing throttle | `MaxLoginAttemptsPerSource` (`20`), `MaxLoginAttemptsPerAccount` (`10`), `MaxMfaAttemptsPerSource` (`20`), `MaxMfaAttemptsPerAccount` (`10`), `LoginAttemptWindow` (`5 min`) | Per-process windows run before hashing or code verification and count separately from lockout. |
| PCI `8.3.6` password strength | `MinPasswordLength` (`12`), `PasswordRequiresLetterAndDigit` (`true`), `MaxPasswordLength` (`256`) | These rules run on the password-change endpoint only. |
| PCI `8.3.7` password reuse | `PasswordHistoryCount` (`4`) | Password changes reject the current password and recent `_bifrost_auth_password_history` hashes. |
| PCI `8.3.9` password rotation | `MaxPasswordAge` (`null`, off) | PCI `8.3.9` calls for 90-day rotation (or dynamic security-posture checks) only where a password is the sole factor. At runtime, `MaxPasswordAge` applies to every local-auth password, even when MFA is on. |
| PCI `8.3.2` credential storage | `PasswordHashIterations` (`210,000`) | Local auth hashes with PBKDF2-HMAC-SHA512; values below `210,000` fail startup. |
| PCI `8.4.1`/`8.4.2`, HIPAA `164.312(d)`, SOX ITGC (local-auth second factor) | `RequireMfa` (`true`), `RequireMfaForRoles` (empty), `MfaKeyRef` (`null`; required while `RequireMfa` is `true`) | TOTP runs on local-auth sign-ins only; HIPAA `164.312(d)` requires person or entity authentication without naming MFA. |
| PCI `8.5.1` MFA replay and bypass | `MfaChallengeLifetime` (`5 min`), `MaxMfaChallengeAttempts` (`5`), `MfaEnrollmentTimeout` (`10 min`), `MfaTotpAlgorithm` / `MfaTotpDigits` / `MfaTotpPeriodSeconds` (`SHA-1` / `6` / `30 s`) | Verification enforces strictly increasing time steps (±1 step drift) and single-use challenges. |
| PCI `8.3.2` MFA secret storage | `MfaKeyRef`, `IRootKeyProvider`, durable `IDataEncryptionKeyStore` | Secrets are sealed with AES-256-GCM in `_bifrost_auth_mfa`, alongside ten salted SHA-256 recovery codes. |
| Lost authenticator | `AdminRole` (`null`) | Administrators can call `POST {AdminPath}/reset-mfa` (logged with the admin as actor). |
| PCI `8.2.1`, HIPAA `164.312(a)(2)(i)` unique user ID | `IdColumn` (`id`) | Every local-auth session carries `AppIdentity.Id` from this column. |

<details>
<summary>Implementation evidence for assessors</summary>

| Control | Class | What to look at |
|---|---|---|
| Automatic logoff (`SessionIdleTimeout`) | `LocalSessionManager`, `LocalAuthEndpoint` | `CheckAsync` runs via `RevalidateSessionAsync` on the cookie `OnValidatePrincipal` hook, `/bifrost-ws` messages, and `/_chat` streams. |
| Absolute session limit (`SessionLifetime`) | `LocalSessionManager` | `CheckAsync` enforces `ExpiresAt`, and cookie expiry sets `SlidingExpiration = false`. |
| Terminate access | `LocalSessionManager`, `LocalAuthAdministration` | `RevokeAllAsync` runs on auth and revalidation paths, and `RevokeAllSessionsAsync` handles admin revokes. |
| Concurrent sessions | `LocalSessionManager` | `IssueAsync` evicts the user's oldest sessions past the cap. |
| Lockout (`LockoutThreshold` / `LockoutDuration`) | `LocalAuthEndpoint` | `RecordFailedAttemptAsync`, `RefuseLockedAsync`, and `RefuseLockedSinceCheckAsync` update SQL lockouts using conditional `ClearExpiredLockoutAsync` and `ClearFailuresUnlessLockedAsync` calls so a lapsed lock or concurrent failure isn't overwritten. |
| Online-guessing throttle | `LocalLoginRateLimiter`, `LocalMfaRateLimiter`, `LocalMfaEndpoint`, `LocalAuthEndpoint` | `TryLogin` and `TryAttempt` (via `AdmitAsync`) return a boolean, and the endpoints call `RefuseRateLimitedAsync`. |
| Password strength and reuse | `LocalAuthEndpoint` | `PasswordPolicyViolationAsync` checks password changes against `_bifrost_auth_password_history`. |
| Password rotation | `LocalAuthEndpoint` | `PasswordExpiredAsync` blocks expired passwords in the login handler. |
| Credential storage | `LocalAuthOptions` | `CreatePasswordHasher` handles conditional in-place hash upgrades on unlocked login and spends equal work on unknown or lower-iteration hashes. |
| MFA enforcement | `LocalAuthEndpoint` | `HandleLoginAsync` branches on `GetMfaAsync`, `SignInSessionAsync` is the sole local cookie issuer (`HandleVerifyAsync` for enrolled users), and `RevalidateSessionAsync` handles `EnrollmentOnly`. |
| MFA replay and bypass | `LocalMfaService` | `VerifyAsync` updates the time step with compare-and-swap, and `SpendChallengeAsync` enforces single-use challenges. |
| MFA secret storage | `LocalMfaService` | TOTP secrets are sealed with AES-256-GCM under `MfaKeyRef` in `_bifrost_auth_mfa`, and recovery codes are salted SHA-256 hashes. |
| Lost authenticator | `LocalAuthAdministration` | `POST {AdminPath}/reset-mfa` invokes `ResetMfaAsync`. |
| Unique user ID | `AppIdentity` | Each session carries the user's stable `AppIdentity.Id`. |

</details>

### Audit trail

| Requirement | Control and scope limit | Where it goes |
|---|---|---|
| PCI `10.2.1.4` invalid attempts, `10.2.1.5` credential changes, `10.2.1.2` auth-admin; HIPAA `164.312(b)`; SOX access logging | Local auth records login, logout, lockout and unlock, password changes, rate-limited refusals, revocations, privilege changes, and MFA events (enrollment, enable or disable, challenge, verify, recovery codes, admin reset). Policy-refused GraphQL requests and admin data, metadata, or database edits aren't logged here. | `_bifrost_auth_audit`, `BifrostQL.Audit.Authentication`, registered `IAuthAuditSink`s. |
| PCI `10.2.2` record content | Each event holds UTC time, kind, outcome, subject ID, actor, source IP, and a fixed-vocabulary reason, with no affected data, component, or service field. | `AuthAuditEvent` |
| HIPAA `164.312(c)(1)` integrity, SOX change trail | In-transaction change history covers only tables with `history`, columns in `history-columns`, and BifrostQL writes (never direct SQL). `actor` is null without `user-audit-key`; it records changes without preventing them and has no hash chain, so DB writers can edit it. | [Change history](/BifrostQL/guides/change-history/) |
| Record attribution | `AuditMutationTransformer` populates created-by and updated-by columns from caller identity only on `populate` columns for BifrostQL writes. | `AuditMutationTransformer` |

### Data protection

| Requirement | Control and limit | Docs |
|---|---|---|
| HIPAA `164.312(a)(2)(iv)`, PCI `3.5` | Column encryption seals declared columns with AES-256-GCM and masks unauthorized roles; see [Gaps](#gaps) for whole-database encryption and PCI `3.5` scope. | [Field encryption](/BifrostQL/concepts/field-encryption/) |
| PCI `3.6`/`3.7` | Online DEK rotation sweeps encrypted columns; see [Gaps](#gaps) for root-key rotation. | [Rotating keys](/BifrostQL/guides/field-encryption/) |
| HIPAA `164.312(a)(1)`, PCI `7` | Row/column policies and tenant isolation restrict data access. | [Authorization](/BifrostQL/guides/authorization/) |
| Retention and erasure | Scheduled purges and history tombstoning cover configured tables (see guide for limits). | [Retention](/BifrostQL/guides/retention/) |
| SOX segregation of duties | Approval workflows require a second approver only when you set `self-approve: false`; the default (`true`) lets a requester who holds the approver role approve their own change. | [Approval workflows](/BifrostQL/guides/approval-workflows/) |

## Related

- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/): local-auth endpoints, MFA enrollment flow, OIDC claim mapping, and `IGrantResolver`.
- [Host Options Reference (`LocalAuthOptions`)](/BifrostQL/reference/host-options/#localauthoptions): every `LocalAuthOptions` property, type, valid range, and default.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/): table, row, and column access control and `policy-default: deny`.
- [Database Column Encryption at Rest](/BifrostQL/concepts/field-encryption/): AES-256-GCM envelope encryption, masking, and blind indexes.
- [Rotating Field-Encryption Keys](/BifrostQL/guides/field-encryption/): DEK rotation and the online re-encryption sweep.
- [Recording Row Change History](/BifrostQL/guides/change-history/): in-transaction before/after audit trail for data writes.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): default ports, loopback bind posture, and shared pipeline guarantees.
