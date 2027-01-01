---
title: "HIPAA, SOX and PCI DSS Compliance Controls in BifrostQL"
description: "Map HIPAA 164.312, SOX ITGC and PCI DSS v4.0 requirements to BifrostQL controls: the option and default for each, plus the gaps your deployment must close."
---

This page maps the access, authentication and audit requirements of HIPAA (45 CFR
164.312), SOX IT general controls and PCI DSS v4.0 onto what BifrostQL ships. Each
supported row names the control and the option that configures it, with assessor
call-site evidence listed under the table. Each gap row names who has to close it.

Nothing here makes a deployment compliant on its own. An assessor looks at the
whole system: the database, the host, the network and the processes around them.
BifrostQL covers the parts that live in the API layer.

## Framework summary

| Framework | Shipped in BifrostQL | Owned by host, IdP, or operator |
|---|---|---|
| HIPAA (45 CFR 164.312) | Unique user ID (`164.312(a)(2)(i)`), row/column policies and tenant isolation (`164.312(a)(1)`), local-auth automatic logoff (`164.312(a)(2)(iii)`), local-auth audit trail (`164.312(b)`), transactional change history (`164.312(c)(1)`), local-auth TOTP MFA (`164.312(d)`), column-level encryption (`164.312(a)(2)(iv)`). | OIDC session and MFA rules, whole-database encryption at rest, TLS termination (`164.312(e)(1)`), read-access audit, log retention and tamper evidence. |
| SOX ITGC | Local-auth logical access, session revocation on password change at once and on privilege or disable changes within `SessionRevalidationInterval`, administrator revocation, transactional change history, record attribution (`AuditMutationTransformer`), maker-checker approval workflows. | OIDC session and MFA rules, SIEM forwarding and write-once log retention, network segmentation. |
| PCI DSS v4.0 | Local-auth unique user ID (`8.2.1`), access termination (`8.2.2` / `8.2.6`), idle logoff (`8.2.8`), PBKDF2-HMAC-SHA512 storage (`8.3.2`), lockout (`8.3.4`), password policy/history/rotation (`8.3.6` / `8.3.7` / `8.3.9`), TOTP MFA (`8.4.1` / `8.4.2` / `8.5.1`), auth audit events and fixed record shape (`10.2.1.2` / `10.2.1.4` / `10.2.1.5` / `10.2.2`), column encryption and DEK rotation (`3.5` / `3.6` / `3.7`), least-privilege policies (`7`). | OIDC MFA and sessions, cross-node rate limits, read-access audit (`10.2.1.1`), 90-day inactive-account disable (`8.2.6`), whole-DB encryption (`3.5`), root-key rotation (`3.7.4`), TLS termination (`4.2`), 12-month tamper-evident audit retention (`10.3` / `10.5.1`), network segmentation (`1.x`). |

## Local-auth sessions and accounts

These controls apply to the local DB-backed login (`AddBifrostLocalAuth`). Sessions
signed in through OIDC are owned by the identity provider; see [Gaps](#gaps). See
[`LocalAuthOptions`](/BifrostQL/reference/host-options/#localauthoptions) for full
property types, valid ranges, and defaults, and
[Authentication](/BifrostQL/guides/authentication/#sessions-lockout-and-password-policy)
for endpoint behavior.

| Requirement | Control | Option (default) |
|---|---|---|
| PCI 8.2.8, HIPAA 164.312(a)(2)(iii) automatic logoff | A session idle for the timeout is revoked server-side across HTTP requests, the binary WebSocket (`/bifrost-ws`), and `/_chat` streams. | `SessionIdleTimeout` (15 min) |
| Absolute session limit | A session ends a fixed time after sign-in, active or not. | `SessionLifetime` (8 h) |
| PCI 8.2.6 / 8.2.2 terminate access | Logout revokes the server-side session as well as clearing the browser cookie. Password change, account disable or delete, a role, tenant, org or household change, and any MFA change (enable, disable, new recovery codes, administrator reset) revoke every session of the user; an administrator can also revoke all sessions directly. | `SessionRevalidationInterval` (1 min), `DisabledColumn` (none), `AdminRole` (none) |
| Concurrent sessions | A sign-in past the cap revokes the user's oldest sessions. | `MaxConcurrentSessions` (no cap) |
| PCI 8.3.4 lockout | 10 consecutive failures lock the account for 30 minutes, or until an administrator unlocks it. Wrong or replayed second-factor codes count toward the same counter, which clears for an enrolled user only when the second factor passes; a locked account answers `401` like a wrong password. | `LockoutThreshold` (10), `LockoutDuration` (30 min; null = until unlocked) |
| Online-guessing throttle | Password attempts are counted per source IP and per account before the hash runs; refusals on login and password change answer `429` and emit an audit event with reason `rate-limited`. Second-factor codes and enrollment starts have separate per-IP and per-account windows, counted before the code is checked; refusals on `{MfaPath}/verify`, `{MfaPath}/enroll`, `{MfaPath}/enroll/confirm`, `{MfaPath}/disable`, and `{MfaPath}/recovery-codes` answer `429` and emit an `mfa-failed` audit event with reason `rate-limited`. | `MaxLoginAttemptsPerSource` (20), `MaxLoginAttemptsPerAccount` (10), `MaxMfaAttemptsPerSource` (20), `MaxMfaAttemptsPerAccount` (10), `LoginAttemptWindow` (5 min) |
| PCI 8.3.6 password strength | At least 12 characters, with a letter and a digit. | `MinPasswordLength` (12), `PasswordRequiresLetterAndDigit` (true), `MaxPasswordLength` (256) |
| PCI 8.3.7 password reuse | Not the current password or any of the 4 before it; hashes are kept in `_bifrost_auth_password_history`. | `PasswordHistoryCount` (4) |
| PCI 8.3.9 rotation | A password older than the limit cannot sign in (`403` `password_expired`) until it is changed. | `MaxPasswordAge` (off) |
| PCI 8.3.2 credential storage | PBKDF2-HMAC-SHA512 at 210,000 iterations (the OWASP Password Storage Cheat Sheet figure); values below 210,000 fail at startup. Older hashes upgrade in place on the next successful password check of an unlocked account, and unknown logins or wrong passwords perform equal work before reading MFA state. | `PasswordHashIterations` (210,000) |
| PCI 8.4.1 / 8.4.2 MFA for all access, HIPAA 164.312(d) person or entity authentication, SOX ITGC logical access | TOTP (RFC 6238) second factor. For an enrolled user, `/auth/login` returns `mfa-required` and a challenge ticket with no session until `{MfaPath}/verify` accepts a code or recovery code; with `RequireMfa`, an unenrolled user gets an enrollment-only session restricted to enroll, confirm, and logout. | `RequireMfa` (`true`), `RequireMfaForRoles` (empty), `MfaKeyRef` (none; required while `RequireMfa` is on, else startup fails) |
| PCI 8.5.1 MFA not replayable or bypassable | Codes are accepted only for a time step strictly above the last accepted step (compare-and-swap on row version, ±1 step drift, constant-time comparison). Challenge tickets are single-use, live 5 minutes, are spent after 5 wrong codes, and void on password change; removing `MfaKeyRef` refuses enrolled users (`403` `mfa_unavailable`), never letting them through on password alone, and password changes also require the second factor. | `MfaChallengeLifetime` (5 min), `MaxMfaChallengeAttempts` (5), `MfaTotpAlgorithm` / `MfaTotpDigits` / `MfaTotpPeriodSeconds` (SHA-1 / 6 / 30 s) |
| MFA secret storage, PCI 3.5 / 8.3.2 | 32-byte CSPRNG secret sealed with AES-256-GCM field encryption under `MfaKeyRef` (AAD bound to user id), stored in `_bifrost_auth_mfa`. Ten 80-bit recovery codes, shown once, stored as salted SHA-256, single use; replacing them requires the current factor. | `MfaKeyRef`, an `IRootKeyProvider`, and a durable `IDataEncryptionKeyStore` |
| Lost authenticator | An administrator removes a user's second factor (`POST {AdminPath}/reset-mfa`), audited with the administrator as actor, and revokes every session of the user. | `AdminRole` (none) |
| PCI 8.2.1, HIPAA 164.312(a)(2)(i) unique user id | Every session carries the app-user's stable id (`AppIdentity.Id`). | `IdColumn` (`id`) |

### Baseline local-auth configuration

Configure the compliance-relevant `LocalAuthOptions` in `Program.cs` alongside your
field-encryption key provider (`IRootKeyProvider`) and durable key store
(`IDataEncryptionKeyStore`) — see
[Register local auth](/BifrostQL/guides/authentication/#1-register-local-auth) for a
full key-store setup:

```csharp
using BifrostQL.Server;
using BifrostQL.Server.Auth;

var builder = WebApplication.CreateBuilder(args);

// Register an IRootKeyProvider and a durable IDataEncryptionKeyStore for MfaKeyRef.
// SiemAuthAuditSink is defined under "Forwarding events with IAuthAuditSink" below.
builder.Services.AddHttpClient("siem", client => client.BaseAddress = new Uri("https://siem.example.com"));
builder.Services.AddSingleton<IAuthAuditSink, SiemAuthAuditSink>();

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
        options.MaxPasswordAge = TimeSpan.FromDays(90);                 // default: null (off)
        options.DisabledColumn = "is_disabled";                         // default: null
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
// With BifrostQL:DisableAuth = true, UseBifrostQL() installs no login gate. Gate /graphql
// as shown in "Register local auth", or set `:root { policy-default: deny }` in metadata
// and name a grant on every action, such as `read[member]`.
app.UseBifrostQL();
await app.RunAsync();
```

<details>
<summary>Implementation evidence for assessors</summary>

| Control | Enforced by |
|---|---|
| Automatic logoff (`SessionIdleTimeout`) | `LocalSessionManager.CheckAsync`, called from `LocalAuthEndpoint.RevalidateSessionAsync` (3 call sites): the cookie `OnValidatePrincipal` hook on every HTTP request, the binary WebSocket (`/bifrost-ws`) on every message, and the `/_chat` stream before each tool call and before the reply is stored. A session that ends closes the WebSocket with `PolicyViolation` and ends the chat stream with a `session-ended` error. |
| Absolute session limit (`SessionLifetime`) | The `ExpiresAt` check in `LocalSessionManager.CheckAsync`, plus cookie expiry (`SlidingExpiration = false`). |
| Terminate access | `LocalSessionManager.RevokeAllAsync` (6 call sites: revalidation, password change, administrator revoke, administrator MFA reset, MFA disable, and the shared re-issue after MFA enable or recovery-code regeneration) and `LocalAuthAdministration.RevokeAllSessionsAsync`. |
| Concurrent sessions | `LocalSessionManager.IssueAsync`. |
| Lockout (`LockoutThreshold` / `LockoutDuration`) | `LocalAuthEndpoint.RecordFailedAttemptAsync` (5 call sites: login, password change, the password change's second factor, MFA login step two, and the signed-in MFA endpoints' shared refusal). `LocalAuthEndpoint.RefuseLockedAsync` (3 call sites: login, password change, MFA login step two); the signed-in MFA endpoints check the lock in their own `RefuseLockedAsync` (2 call sites: enrollment confirm, and the shared front of disable and recovery-code regeneration). `LocalAuthEndpoint.RefuseLockedSinceCheckAsync` (5 call sites: login for a user without a second factor, password change after its factor, MFA login step two, enrollment confirm, and the shared front of disable and regeneration), over the store's conditional `ClearExpiredLockoutAsync` and `ClearFailuresUnlessLockedAsync` — a lapsed lock is cleared only while it is still the lapsed one, and a successful check never clears a lock taken after its own lockout check. |
| Online-guessing throttle | `LocalLoginRateLimiter.TryLogin` (2 call sites: login and password change) calls `LocalAuthEndpoint.RefuseRateLimitedAsync`, which audits with reason `rate-limited` and answers `429`. `LocalMfaRateLimiter.TryAttempt` through `LocalMfaEndpoint.AdmitAsync` (4 call sites: login step two, enrollment start, enrollment confirm, and the shared front of disable and regeneration) audits with reason `rate-limited` and answers `429`. The password change's second factor rides on its `TryLogin` admission. |
| Password strength & reuse | `LocalAuthEndpoint.PasswordPolicyViolationAsync` on the password-change endpoint; hashes kept in `_bifrost_auth_password_history`. |
| Password rotation | `LocalAuthEndpoint.PasswordExpiredAsync` in the login handler. |
| Credential storage | `LocalAuthOptions.CreatePasswordHasher`. Older hashes are upgraded at the next successful password check of an account that is not locked (for an enrolled user, at the password step, before the challenge is issued); the upgrade is conditional on the hash just verified and keeps the user's other sessions. An unknown login, or a stored hash below the configured count, spends the configured count's PBKDF2 work so response time does not tell them apart; a wrong password returns before the second-factor row is read. |
| MFA enforcement | The `GetMfaAsync` branch in `LocalAuthEndpoint.HandleLoginAsync` (1 call site). `LocalAuthEndpoint.SignInSessionAsync` is the only creator of a local session cookie (4 call sites: password-only login, enrollment-only login, login step two, and the shared re-issue after enable or regeneration); for an enrolled user only `HandleVerifyAsync` reaches it. `LocalAuthEndpoint.RevalidateSessionAsync` returns the `EnrollmentOnly` verdict and applies the requirement revoke; its 3 call sites (the cookie hook, the binary WebSocket per message, the chat stream per tool call) each refuse that verdict, running other HTTP requests anonymous, closing `/bifrost-ws` with `PolicyViolation`, and ending `/_chat` streams with `session-ended`. A password-only session of a user the requirement covers is revoked at its next check. |
| MFA replay & bypass protection | `LocalMfaService.VerifyAsync` (4 call sites: login step two, enrollment confirm, the shared front of disable and regeneration, and the password change) and `LocalMfaService.SpendChallengeAsync`. |
| MFA secret storage | `LocalMfaService`; rows in `_bifrost_auth_mfa`. |
| Lost authenticator | `POST {AdminPath}/reset-mfa`, `LocalAuthAdministration.ResetMfaAsync`. |
| Unique user id | `AppIdentity.Id`. |

</details>

## Auth state tables and raw SQL exposure

Session ids and challenge tickets are 256-bit random values: the client receives the
raw value (in the cookie or login challenge response), and the database stores only
its SHA-256. The six state tables (`_bifrost_auth_sessions`, `_bifrost_auth_lockouts`,
`_bifrost_auth_password_history`, `_bifrost_auth_audit`, `_bifrost_auth_mfa`,
`_bifrost_auth_mfa_challenges`) live beside the app-user table. They are created at
host startup, so a connection without DDL rights fails the start, and are never part of a served schema, whatever their metadata says
(`BifrostSystemTables.IsAlwaysHidden`).

:::caution[`_rawQuery` can read auth state tables]
`_rawQuery` runs caller-authored SQL, so when `raw-sql: enabled` is set on a model, a
caller holding `raw-sql-role` (default `bifrost-raw-sql`) can `SELECT` the
`_bifrost_auth_*` tables by name. Leave `raw-sql` disabled on a model whose database
holds local-auth state tables, or grant `raw-sql-role` only to operators who may read
session and audit rows.
:::

## Audit trail

| Requirement | Control | Where it goes |
|---|---|---|
| PCI 10.2.1.4 invalid access attempts, 10.2.1.5 credential changes, 10.2.1.2 administrator actions; HIPAA 164.312(b) audit controls; SOX access logging | Login success and failure (including rate-limited refusals), logout, account locked, unlocked, password changed or rejected (including rate-limited refusals), session revoked, privilege changed; MFA enrollment started, enabled, disabled, challenge issued, verify success and failure (wrong, replayed, unusable ticket), recovery code used, recovery codes regenerated, administrator reset. Rate-limited MFA refusals (`429`) are audited as MFA failures with reason `rate-limited`. | `_bifrost_auth_audit`, the `BifrostQL.Audit.Authentication` log category, and every registered `IAuthAuditSink`. |
| PCI 10.2.2 record content | Each event records time (UTC), kind, outcome, subject user id, acting administrator, source IP and a fixed-vocabulary reason. It never records a password, hash, session id, cookie, the login name typed, a TOTP secret, a code, a recovery code or a challenge ticket. | `AuthAuditEvent` |
| HIPAA 164.312(c)(1) integrity, SOX change trail | Who changed which column from what to what, in the same transaction as the write. | [Change history](/BifrostQL/guides/change-history/) |
| Record attribution | Created-by and updated-by columns filled from the caller's identity. | `AuditMutationTransformer` |

If an audit write fails, the request fails with it.

### Sample audit record and log line

Each event lands in `_bifrost_auth_audit` with ISO-8601 UTC timestamps (`O` format)
and a 32-character hex `event_id`:

| `event_id` | `occurred_at` | `kind` | `outcome` | `subject_id` | `actor_id` | `source_ip` | `reason` |
|---|---|---|---|---|---|---|---|
| `9f8e7d6c5b4a3210fedcba9876543210` | `2026-11-17T10:00:00.0000000+00:00` | `LoginFailed` | `Failure` | `usr_42` | `NULL` | `203.0.113.10` | `bad-credentials` |

The same event is logged at `Information` under the `BifrostQL.Audit.Authentication`
category using the structured message template:

```text
Auth audit LoginFailed Failure subject=usr_42 actor=(null) source=203.0.113.10 reason=bad-credentials event=9f8e7d6c-5b4a-3210-fedc-ba9876543210
```

### Forwarding events with `IAuthAuditSink`

Implement `IAuthAuditSink` and register it as a singleton to push every
`AuthAuditEvent` to a SIEM or external log pipeline. Sinks run after the database
table write and the structured log entry; an exception thrown by a sink fails the
request:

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

## Data protection

| Requirement | Control | Docs |
|---|---|---|
| HIPAA 164.312(a)(2)(iv), PCI 3.5 encryption of stored data | Column-level encryption with masking for roles that may not read plaintext. | [Field encryption](/BifrostQL/concepts/field-encryption/) |
| PCI 3.6 / 3.7 key management | Data-encryption-key rotation with an online re-encryption sweep. | [Rotating keys](/BifrostQL/guides/field-encryption/) |
| HIPAA 164.312(a)(1), PCI 7 least privilege | Row and column policies; tenant isolation. | [Authorization](/BifrostQL/guides/authorization/) |
| Retention and erasure | Scheduled purge policies; tombstoning of the history trail. | [Retention](/BifrostQL/guides/retention/) |
| SOX segregation of duties | A write can require a second person's approval. | [Approval workflows](/BifrostQL/guides/approval-workflows/) |

## Gaps

| Gap | Requirement | Owner | Notes |
|---|---|---|---|
| MFA for OIDC users | PCI 8.4.2, HIPAA 164.312(d) for OIDC users | Identity provider | Local auth enforces its own TOTP factor (`RequireMfa`, `MfaKeyRef`). An OIDC sign-in is trusted as the provider authenticated it; configure MFA at the identity provider. |
| MFA attempt windows across nodes | PCI 8.3.4 / 8.4.2 under scale-out | Host | The second-factor rate windows (`MaxMfaAttemptsPerSource` / `MaxMfaAttemptsPerAccount`), like the password rate windows (`MaxLoginAttemptsPerSource` / `MaxLoginAttemptsPerAccount`), are per process. The lockout counter and replay record are in the database and hold across nodes; add an edge rate limiter for cross-node attempt caps. |
| Phishing-resistant MFA | PCI 8.4 guidance, NIST AAL3 | Host | TOTP is not phishing-resistant. WebAuthn is not shipped; front local auth with an OIDC provider that offers it where that matters. |
| OIDC session controls | PCI 8.2.8, 8.3.4 for OIDC users | Identity provider | Local-auth idle timeout (`SessionIdleTimeout`), lockout (`LockoutThreshold`), session revocation, and `_bifrost_auth_audit` cover local auth only. An OIDC cookie is checked against the provider's own session rules. |
| Read-access audit | PCI 10.2.1.1 (access to cardholder data) | Host | No shipped observer records reads. A custom [`IQueryObserver`](/BifrostQL/guides/extensibility/#query-observers) can record them, but observer exceptions are logged and do not abort the query, so it cannot fail closed. |
| Inactive-account disable | PCI 8.2.6 (90 days) | Host | `DisabledColumn` honours a flag; nothing sets it on inactivity. Run a scheduled job over `_bifrost_auth_audit` login events to set the flag on accounts inactive past your threshold. |
| Encryption at rest (whole database) | HIPAA 164.312(a)(2)(iv), PCI 3.5 | Database operator | TDE or volume encryption. Field encryption covers chosen columns only. |
| Root-key rotation | PCI 3.7.4 | Host | No shipped re-wrap API; see [Rotating keys](/BifrostQL/guides/field-encryption/). The ASP.NET Core Data Protection keys that sign session cookies are the host's to persist and rotate. |
| Transport encryption | HIPAA 164.312(e)(1), PCI 4.2 | Host | Terminate TLS in Kestrel or a proxy, and configure TLS on every wire adapter you enable. gRPC serves cleartext h2c unless `RequireTls` is set, with a startup warning; see [gRPC HTTP/2 and TLS](/BifrostQL/guides/grpc/#http2-and-tls). |
| Audit and log retention, tamper evidence | PCI 10.5.1 (12 months), 10.3 | Operator | `_bifrost_auth_audit` is append-only from BifrostQL but has no purge or hash chain. Ship the `BifrostQL.Audit.Authentication` log category (or an `IAuthAuditSink`) to a SIEM with write-once retention. |
| Network segmentation | PCI 1.x | Operator | Every non-HTTP listener binds loopback by default; widening is the operator's decision (see the [protocol-adapter posture table](/BifrostQL/concepts/protocol-adapters/)). |

## Local-auth MFA flow

For an enrolled user, a correct password creates no session. Login returns a
5-minute, single-use challenge ticket, stored only as its SHA-256 and bound to the
user and the credential stamp, and only `POST {MfaPath}/verify` with a valid code or
recovery code turns it into a session. Nothing that runs on a session can mistake the
half-way state for a signed-in user. A user who has not yet enrolled under
`RequireMfa` receives an enrollment-only session, and
`LocalAuthEndpoint.RevalidateSessionAsync` — the one session check behind the cookie
hook, the binary WebSocket, and the chat stream — keeps it off every path except
enrollment and logout.

`RequireMfa` is on by default (deny, with an explicit opt-out). A host that sets no
`MfaKeyRef` fails at startup with a message naming both ways out: configure the key,
or set `RequireMfa = false`. See
[Authentication](/BifrostQL/guides/authentication/#multi-factor-authentication).

## Related

- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/) — local auth endpoints, MFA enrollment flow, OIDC claim mapping, and `IGrantResolver`.
- [Host Options Reference (`LocalAuthOptions`)](/BifrostQL/reference/host-options/#localauthoptions) — every `LocalAuthOptions` property, type, and default.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — table, row, and column access control and `policy-default: deny`.
- [Database Column Encryption at Rest](/BifrostQL/concepts/field-encryption/) — AES-256-GCM envelope encryption, masking, and blind indexes.
- [Rotating Field-Encryption Keys](/BifrostQL/guides/field-encryption/) — DEK rotation and the online re-encryption sweep.
- [Recording Row Change History](/BifrostQL/guides/change-history/) — in-transaction before/after audit trail for data writes.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) — default ports, loopback bind posture, and shared pipeline guarantees.
