---
title: "LDAP Endpoint for SQL Users and Groups"
description: "Expose users and groups from SQL tables as a read-only LDAPv3 directory. Configure LDAPS or StartTLS, map DNs and attributes, connect ldapsearch and Grafana."
---

BifrostQL can answer LDAPv3 on a TCP port so directory clients—such as `ldapsearch`, Grafana's LDAP authentication, or an application client—can read your users and groups as directory entries. It is a [protocol adapter](/BifrostQL/concepts/protocol-adapters/): the wire is LDAP, and every read still runs through the same transformer pipeline as GraphQL, so tenant isolation, soft-delete, and policy read guards are enforced on the wire.

This read-only front door is not a general-purpose directory server such as OpenLDAP or Active Directory. It publishes only the tables you explicitly map, over the operations listed below, and answers everything outside that surface with a standard result code. Write verbs (add, modify, delete, and modifyDN) are not implemented and not planned.

> Already have a running endpoint and want to validate `ldapsearch` or a real
> Grafana login end to end? Jump to the
> [LDAP Smoke Runbook](/BifrostQL/guides/ldap-smoke/).

## Enabling the front door

Register the adapter with `AddBifrostLdap` from the `BifrostQL.Server` package (`using BifrostQL.Server.Ldap;`). Authentication requires two host-supplied services: `ILdapCredentialStore` and `ILdapPasswordHasher`. Neither has a default registration. A listener registered without them still starts, but every bind is refused with `unwillingToPerform` (a credentialed bind over a cleartext connection gets `confidentialityRequired` first), so the front door never authenticates against a fallback credential source.

```csharp
using BifrostQL.Server.Ldap;

builder.Services.AddBifrostLdap(o =>
{
    o.Port = 389;                                   // default 389 (the LDAP port)
    o.LdapsPort = 636;                              // opt-in second port for implicit TLS; null = disabled
    o.TlsCertificatePath = "/etc/bifrost/ldap.pfx"; // serves BOTH LDAPS and StartTLS
    o.TlsCertificatePassword = pfxPassword;
    o.Endpoint = "/graphql";                        // which BifrostQL endpoint to read; null = the only one
    o.PagedResultsCookieSecret = cookieSecret;      // REQUIRED for multi-instance; see Paged results
    // o.AnonymousBindEnabled = true;               // opt-in; even then, discovery only (default off)
    // o.MemberOfEnabled = true;                    // opt-in reverse membership attribute (default off)
});

// REQUIRED for bind — the identity source and the hash verifier. No default registration.
builder.Services.AddSingleton<ILdapCredentialStore, MyDirectoryCredentialStore>();
builder.Services.AddSingleton<ILdapPasswordHasher, MyArgon2idHasher>();

// OPTIONAL — the structured bind audit log and lockout hook.
builder.Services.AddSingleton<ILdapBindObserver, MyBindAuditor>();
```

`LdapWireOptions` controls the listener, authentication, and search bounds (also listed in the [Host Options Reference](/BifrostQL/reference/host-options/#ldapwireoptions)).

### Listener and TLS options

| Option | Type | Default | Meaning |
|--------|------|---------|---------|
| `Port` | `int` | `389` | TCP port the cleartext listener binds. StartTLS is the route to confidentiality on it. |
| `BindAddress` | `IPAddress` | `IPAddress.Loopback` | Address **both** listeners bind. An undeclared exposure posture is loopback; widening it (loopback → LAN → public) is an operator decision. |
| `LdapsPort` | `int?` | `null` | Opt-in implicit-TLS port (conventionally `636`). Setting it **requires** a certificate: an LDAPS port with nothing to present aborts startup rather than becoming a second cleartext port. |
| `ServerCertificate` | `X509Certificate2?` | `null` | Server certificate presented by both LDAPS and StartTLS. Takes precedence over `TlsCertificatePath`. A certificate with no private key aborts startup. |
| `TlsCertificatePath` | `string?` | `null` | Path to a PKCS#12 (`.pfx`) file containing the server certificate and private key, used when `ServerCertificate` is null. A path that cannot be loaded aborts startup and is never treated as "no certificate configured". |
| `TlsCertificatePassword` | `string?` | `null` | Password protecting `TlsCertificatePath`, when the file is encrypted. |
| `Endpoint` | `string?` | `null` | Registered BifrostQL endpoint whose directory model this front door serves; `null` selects the single registered endpoint. Unset with several endpoints registered, or a path none is registered under, refuses to start. |
| `MaxConnections` | `int` | `100` | Concurrent connections across **both** listeners, so opening LDAPS does not double the ceiling. Slots are taken at accept, before any TLS handshake. |
| `IdleTimeout` | `TimeSpan` | `5 min` | How long a credentialed connection may sit idle before it is closed. |
| `WriteTimeout` | `TimeSpan` | `1 min` | How long one response write or flush may wait on a peer that is not reading before the connection is closed. Before a credentialed bind, writes are also cut at the `AuthenticationTimeout` deadline. Must be positive. |
| `TlsHandshakeTimeout` | `TimeSpan` | `30 s` | Deadline for a handshake on either surface; the admission slot is already held while it runs. |
| `MaxMessageLength` | `int` | `1 MiB` (`1048576`) | Cap on one LDAPMessage, applied on the unauthenticated path before the body buffer is allocated. |

### Authentication limits

The three `MaxBindAttempts…` limits count as described here in versions after NuGet `0.4.1326`; `MaxBindAttemptsPerAccountAcrossSources` is new there.

| Option | Type | Default | Meaning |
|--------|------|---------|---------|
| `AllowInsecureSimpleBind` | `bool` | `false` | **Development only.** Admits a credentialed bind on a cleartext connection. Enabling it logs a startup warning; it is never inferred from a missing certificate. |
| `AnonymousBindEnabled` | `bool` | `false` | Whether an anonymous bind is admitted at all. Off by default; even when on, the session reaches only the RootDSE and the subschema. |
| `AuthenticationTimeout` | `TimeSpan` | `30 s` | Session deadline fixed at accept. A connection that has not completed a credentialed bind by then is closed, including one stalled writing to a peer that does not read. An anonymous session lives only until this same deadline, and re-binding anonymously never extends it. A failed re-bind on a credentialed session drops it to anonymous and re-arms one window. |
| `MaxPasswordLength` | `int` | `4096` | A longer presented password is refused **before** the adaptive hasher runs, so an oversized password cannot be used as a hash-DoS. |
| `MaxBindAttemptsPerSource` | `int` | `100` | Failed binds admitted from one address per window, over all accounts. |
| `MaxBindAttemptsPerAccount` | `int` | `10` | Failed binds admitted from one address to one bind DN per window. |
| `MaxBindAttemptsPerAccountAcrossSources` | `int` | `100` | Failed binds admitted to one bind DN per window, from all addresses together. An address that signed in to the DN in the last 24 hours is not refused by it. |
| `BindRateLimitWindow` | `TimeSpan` | `1 min` | The fixed window the three limits are counted over. |

### Search limits

| Option | Type | Default | Meaning |
|--------|------|---------|---------|
| `MaxNestingDepth` | `int` | `32` | How deeply a filter may nest. The decoder recurses per level, so this cap prevents stack overflow on deeply nested filters. |
| `MaxFilterComponents` | `int` | `1024` | Total filter nodes in one SearchRequest. |
| `MaxSearchAttributes` | `int` | `1024` | Attributes one SearchRequest may name. |
| `MaxSearchResults` | `int` | `1000` | Hard ceiling on entries from one search. A client's own `sizeLimit` can only narrow it. |
| `MaxPageSize` | `int` | `500` | Largest page the paged-results control may request; a larger request is narrowed, never honoured. |
| `SearchBatchSize` | `int` | `200` | Rows consumed per pipeline round trip while filling a page. Each fetch reads one extra row to tell a full batch from the last, and the model's `max-query-rows` ceiling narrows the batch to one below the ceiling (the ceiling is at least 2; a smaller value fails model load). |
| `MaxSearchDuration` | `TimeSpan` | `30 s` | Wall-clock ceiling on one search; a client's `timeLimit` can only narrow it. |
| `MaxMembersPerEntry` | `int` | `1000` | Cap on member DNs resolved for one group entry. Exceeding it answers `adminLimitExceeded` rather than returning a silently truncated member list. |
| `MaxMembershipValuesPerSearch` | `int` | `10000` | Cap on `member` plus `memberOf` values one search request resolves, summed over every entry. Each membership read is limited to what is left before its rows are read. Exceeding it answers `adminLimitExceeded`. |
| `MemberOfEnabled` | `bool` | `false` | Whether entries publish the reverse `memberOf` attribute. Off by default: it costs an extra bounded query per search. |
| `PagedResultsCookieSecret` | `string?` | `null` | Secret keying the HMAC over paging cookies. Unset generates a random per-process key—safe, but cookies stop validating across restarts and across instances. |
| `PagedResultsCookieTtl` | `TimeSpan` | `10 min` | How long a paging cookie stays valid. |

All limits are validated at registration and again at startup, so a value that would disable a guard aborts the host rather than quietly serving unbounded reads.

## Mapping tables into the directory

Nothing is published without an explicit opt-in. A model opts in by declaring a base DN; a table opts in by declaring the objectClass its rows present as, the DN template that names each entry, and the attribute→column mappings a search returns. Six [metadata keys](/BifrostQL/reference/metadata-keys/#ldap) control the mapping:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { ldap-base-dn: dc=example,dc=com }",
      "dbo.users { ldap-object-class: inetOrgPerson; ldap-dn-template: uid={username},ou=people; ldap-attributes: uid=username,cn=full_name,mail=email; ldap-credential: password_hash }",
      "dbo.groups { ldap-object-class: groupOfNames; ldap-dn-template: cn={name},ou=groups; ldap-attributes: cn=name,description=description; ldap-member: members }"
    ]
  }
}
```

Multi-database hosts pass the same rule strings on `e.Metadata` inside `AddBifrostEndpoints(o => o.AddEndpoint(e => { ... }))`.

| Key | Level | Meaning |
|-----|-------|---------|
| `ldap-base-dn` | model (`:root`) | The base DN every entry is rooted under. Required once any table opts in; a mapped model with nowhere to root its entries fails startup. Parsed as an RFC 4514 DN, the same parse the listener uses: escape a comma, plus, equals, or backslash in a value with a backslash (`o=Acme\, Inc,dc=example,dc=com`). |
| `ldap-object-class` | table | Comma-separated objectClasses the rows present as. **Presence of this key is the opt-in**; a present-but-empty value is rejected. |
| `ldap-dn-template` | table | The DN, relative to the base DN. The leftmost component is the RDN (`attribute={column}`), and every remaining component is a static `attribute=value` path segment. |
| `ldap-attributes` | table | Comma-separated `attribute=column` mappings the directory returns. The RDN's naming attribute must appear here, or a search could never surface the value the entry is named by. |
| `ldap-credential` | table | Marks the password-hash column on a mapped table as non-publishable across attributes, DNs, filters, and the subschema. No built-in credential store reads this key; a custom `ILdapCredentialStore` may read `LdapMappingConfig.FromTable(table).CredentialColumn`. See below. |
| `ldap-member` | table | The relationship whose target rows are the entry's group members, surfaced as `member`. |

A table hidden with `visibility: hidden` is excluded from the directory entirely.

### DN design

An entry's DN is its RDN plus the template's static components plus the base DN. `uid={username},ou=people` under `dc=example,dc=com` names a row with `username = 'ada'` as:

```
uid=ada,ou=people,dc=example,dc=com
```

The static tail (`ou=people`) is the entry family's **container**, which is what a one-level search addresses. Containers are derived from the templates; they are not separate entries you configure.

Design rules the model enforces at load, so a typo fails fast rather than publishing the wrong directory:

- **Exactly one placeholder, in the RDN.** Only the leftmost component may carry `{column}`; a placeholder anywhere else is rejected, so a DN can never depend on unresolved input.
- **The naming attribute must be a returned attribute.**
- **No duplicate attributes** in `ldap-attributes` (matched case-insensitively).
- **Attribute syntax must match the column.** Well-known LDAP attributes carry a required syntax, and mapping one onto an incompatible column type (such as `description` onto an `INTEGER` column) fails model load:
  - `DirectoryString`: `uid`, `cn`, `sn`, `givenName`, `displayName`, `mail`, `ou`, `o`, `dc`, `description`, `title`, `telephoneNumber`, `member`, `memberOf`
  - `Integer`: `uidNumber`, `gidNumber`
  - `GeneralizedTime`: `createTimestamp`, `modifyTimestamp`

  Attributes outside this registry are unconstrained, which lets you map custom columns. A column classifies as `GeneralizedTime` when it holds an unambiguous point in time (`date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamptz`, `timestamp with time zone`, `timestamp without time zone`). Bare `timestamp` is SQL Server's `rowversion` and classifies as `OctetString` (binary); `time` has no date and classifies as `DirectoryString`.
- **No two tables may share a DN namespace.** Templates that normalize to the same shape are a rejected collision, not a silent overlap.

### The credential column never leaves

Bind authentication verifies passwords against whatever hash your `ILdapCredentialStore` returns; BifrostQL ships no built-in store that reads `ldap-credential` automatically. Declaring `ldap-credential` tells model load which column stores password hashes so the directory can enforce that the column never leaks, and exposes the resolved name via `LdapMappingConfig.FromTable(table).CredentialColumn` for custom stores that query the mapped table.

A column named by `ldap-credential` is never a searchable or returned attribute, and model load rejects the mapping if:

- the same column also appears as a source in `ldap-attributes` under **any** attribute name; or
- the same column is the DN template's RDN naming column, which would put the password hash in every entry's DN.

Both are refused at the parse boundary, so no configuration can publish a password hash. A search that *filters* on the credential column matches nothing and fetches nothing extra, and the column never appears in the subschema.

## Authentication and identity mapping

A client authenticates with an LDAP **simple bind**: a bind DN and a password. `ILdapCredentialStore.FindAsync(bindDn, cancellationToken)` resolves the DN to an `LdapCredentialRecord(PasswordHash, Principal, Enabled)`:

- **`PasswordHash`** — the stored credential in a self-describing hash format (such as bcrypt `$2*`, Argon2id `$argon2id$`, or ASP.NET Core `PasswordHasher` PBKDF2). It is a **hash**, never a plaintext password: the bind path only hands it to `ILdapPasswordHasher.Verify`, and there is no code path that compares a plaintext.
- **`Principal`** — the `ClaimsPrincipal` the account maps to. This is the *candidate* identity only: it is still projected through [`IBifrostAuthContextFactory`](/BifrostQL/guides/protocol-adapters/#identity-the-auth-context-factory), the same fail-closed seam the HTTP GraphQL and pgwire gates use. A subject-less or unmapped-issuer principal is rejected there.
- **`Enabled`** — whether the account may bind at all.

An unknown DN resolves to `null` and the bind fails. A store must never hand back an ambient or anonymous identity to stand in for a failed lookup. A store that throws is treated as an unknown DN, logged server-side, and never surfaced on the wire. The tenant and policy claims on the mapped principal scope every subsequent read; a principal that projects to an empty user context is rejected rather than degraded to anonymous.

Because both `ILdapCredentialStore` and `ILdapPasswordHasher` have no built-in default, every deployment supplies its own implementations. The example below uses `LocalAuthClaims` so the default `IBifrostAuthContextFactory` projects the user ID, tenant, and role claims directly, and uses ASP.NET Core's `PasswordHasher<string>` (PBKDF2-HMAC-SHA512) for verification and `DecoyHash`:

```csharp
using System.Security.Claims;
using System.Text;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Ldap;
using Microsoft.AspNetCore.Identity;

public sealed class DirectoryCredentialStore : ILdapCredentialStore
{
    private readonly IUserRepository _users;

    public DirectoryCredentialStore(IUserRepository users) => _users = users;

    public async Task<LdapCredentialRecord?> FindAsync(string bindDn, CancellationToken cancellationToken)
    {
        var user = await _users.FindByBindDnAsync(bindDn, cancellationToken);
        if (user is null)
            return null;

        // Pass an authenticationType ("ldap") so ClaimsIdentity.IsAuthenticated is true.
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(LocalAuthClaims.Tenant, user.TenantId),
                new Claim(ClaimTypes.Role, user.Role),
            },
            authenticationType: "ldap");

        return new LdapCredentialRecord(user.PasswordHash, new ClaimsPrincipal(identity), user.Enabled);
    }
}

public sealed class AspNetLdapPasswordHasher : ILdapPasswordHasher
{
    private readonly PasswordHasher<string> _hasher = new();

    public AspNetLdapPasswordHasher()
    {
        // Precomputed hash in the same format and cost class for unknown-DN timing parity.
        DecoyHash = _hasher.HashPassword("decoy", Guid.NewGuid().ToString("N"));
    }

    public string DecoyHash { get; }

    public bool Verify(ReadOnlySpan<byte> password, string passwordHash)
    {
        try
        {
            var text = Encoding.UTF8.GetString(password);
            return _hasher.VerifyHashedPassword(string.Empty, passwordHash, text)
                != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
```

If your user table stores bcrypt (`$2*`) or Argon2id (`$argon2id$`) hashes, implement `ILdapPasswordHasher` against your chosen crypto library instead, and initialize `DecoyHash` to a valid hash generated with the same algorithm and cost parameters. Implementations should treat a malformed stored hash as a non-match (`false`) rather than throwing.

### One answer for every failure

Unknown DN, wrong password, disabled account, subject-less principal, unmapped issuer, oversized password, and a tripped rate limit all return the same `invalidCredentials` result. The connection stays open so a client can retry. Hash verification runs unconditionally—against the account's hash, or against `ILdapPasswordHasher.DecoyHash` when the DN is unknown—and the existence and enabled checks are AND-ed after it, so an unknown DN and a wrong password perform the same work.

### Anonymous binds

Anonymous binds are off by default. An anonymous bind (empty DN and empty password) is refused with `invalidCredentials` unless `AnonymousBindEnabled` is set. Even when enabled, an admitted anonymous session may read **only** the RootDSE and the subschema subentry; any other base is refused with `insufficientAccessRights`. The subschema an anonymous session reads is a bare skeleton: the entry exists, but it names no objectClass and no attribute type, so the directory's shape cannot be enumerated without binding.

### Rate limiting and the bind audit

This section describes versions after NuGet `0.4.1326`.

Three limits apply per `BindRateLimitWindow`: per address (`MaxBindAttemptsPerSource`), per address and bind DN (`MaxBindAttemptsPerAccount`), and per bind DN over all addresses (`MaxBindAttemptsPerAccountAcrossSources`). A reached limit refuses the bind **before** any hash work and returns the same `invalidCredentials` wire code as a wrong password.

Only failed binds count. A successful bind does not, and neither does one the credential store gave no answer for. A bind still being verified holds its place until it ends; once the address has signed in to the DN, it holds it in the per-address limit only. So `MaxBindAttemptsPerSource` is also the number of binds one address can have in progress at once.

An address that signed in to a DN in the last 24 hours is not refused by the limit over all addresses. The server remembers this in memory: after a restart the address has to sign in once more.

#### A login page in front of the directory

When a web application binds for its visitors, all of them reach the directory from the application's address and share its limits. At the defaults, 100 wrong passwords in a minute, whoever typed them, refuse every visitor until the window ends.

Set `MaxBindAttemptsPerSource` above the number of failed sign-ins the page can have in a busy minute, plus the binds it has in progress at once:

```csharp
builder.Services.AddBifrostLdap(o =>
{
    // ...
    o.MaxBindAttemptsPerSource = 2000;   // the login page binds for about 10,000 people
});
```

The option applies to every address, so each of them may then try that many accounts per window. Keep the listener reachable only from the application and the other clients you know, and limit failed sign-ins per visitor in the application, which sees the visitor's own address. `MaxBindAttemptsPerAccount` can stay as it is: through the page, each account still has its own 10 failures per window.

The optional `ILdapBindObserver` receives every bind attempt as an `LdapBindAuditRecord`:

```csharp
public interface ILdapBindObserver
{
    void OnBind(LdapBindAuditRecord record);
}
```

`LdapBindAuditRecord(LdapBindOutcome Outcome, string BindDn, string Source, DateTimeOffset TimestampUtc)` carries neither the presented password nor the stored hash, so the audit trail cannot disclose credentials. This one seam serves as both the structured bind audit log and the lockout hook: a lockout policy watches the failure stream and disables the account in its store so the next `FindAsync` returns `Enabled: false`. An observer that throws is logged and ignored, so auditing never breaks a bind.

The `Outcome` classification is finer than the wire code so it can drive server-side policy without creating an enumeration oracle:

| `LdapBindOutcome` | Meaning |
|-------------------|---------|
| `Success` | Credentialed simple bind verified and projected to a real identity. |
| `AnonymousSuccess` | Anonymous bind admitted because `AnonymousBindEnabled` is true. |
| `InvalidCredentials` | Unknown DN, wrong password, disabled account, subject-less principal, or unmapped issuer. |
| `RateLimited` | Refused before any hash work because one of the three limits on failed binds was reached. |
| `PasswordTooLong` | Refused before any hash work because the presented password exceeded `MaxPasswordLength`. |
| `AnonymousDisabled` | Anonymous bind refused because `AnonymousBindEnabled` is false. |
| `StoreUnavailable` | Refused because the credential store gave no answer. No password was checked, so a lockout policy should not count it. |

## Transport security

**A credentialed bind is refused on a cleartext connection.** The transport gate runs first on the bind path, ahead of the authenticator, rate limiter, credential store, and hasher. The presented password bytes are zeroed immediately without resolving or comparing the credential. The server replies `confidentialityRequired` identically for real and nonexistent DNs, and leaves the connection open so the client can negotiate StartTLS and retry.

An **anonymous** bind is exempt from the gate because it carries no secret to protect.

Two routes to confidentiality share one certificate and one session loop:

- **LDAPS** (implicit TLS) on `LdapsPort`. The handshake completes before the first LDAP byte. A connection slot is taken at accept, before the handshake, so a peer that stalls mid-handshake is bounded by `TlsHandshakeTimeout` rather than holding a slot for the idle window. A failed handshake closes silently because nothing sayable on that wire would be readable.
- **StartTLS** on the cleartext port. Only the pre-bind, not-yet-confidential state negotiates. Every other state is refused with the session unchanged: no certificate configured answers `unavailable` and the listener stays cleartext; already confidential or already bound answers `operationsError`. Any bytes the peer pipelines behind the StartTLS request cause a fatal protocol error before the success response and before any handshake, preventing cleartext command injection across the TLS upgrade.

After a successful upgrade, the session reads and writes through the confidential stream with a fresh decoder over a fresh buffer, so no bytes or decoder state survive the upgrade. Nothing returns a session to cleartext.

### Exposure posture

Both listeners bind `BindAddress`, which defaults to `IPAddress.Loopback` (`127.0.0.1`). A BifrostQL front door is never published to every network on the host merely by being registered. Because loopback accepts only local connections, remote clients such as Grafana on another host cannot connect until you explicitly widen `BindAddress`. Your hosting URLs (`UseUrls`, `ASPNETCORE_URLS`, `--urls`) continue to bind alongside both listeners.

Bind to a specific private interface address where possible rather than `IPAddress.Any`, pair it with LDAPS or StartTLS (`TlsCertificatePath` / `ServerCertificate`), and restrict the port with host or network firewall rules:

```csharp
using System.Net;
using BifrostQL.Server.Ldap;

builder.Services.AddBifrostLdap(o =>
{
    o.BindAddress = IPAddress.Parse("10.0.1.15");   // internal interface only; both Port and LdapsPort bind here
    o.Port = 389;
    o.LdapsPort = 636;
    o.TlsCertificatePath = "/etc/bifrost/ldap.pfx";
    o.TlsCertificatePassword = pfxPassword;
});
```

## Supported operations

| Operation | Behavior |
|-----------|----------|
| **Bind** (simple) | Verified against `ILdapCredentialStore` + `ILdapPasswordHasher`. Refused with `confidentialityRequired` on a cleartext transport, `unwillingToPerform` when no authenticator is registered, `invalidCredentials` for every authentication failure class. A failed bind resets the session to **anonymous** (RFC 4511 §4.2.1): an identity established by an earlier bind does not survive a failed re-bind. |
| **Search** | Executes as bounded, transformed query intents. Zero or more `SearchResultEntry` messages then exactly one `SearchResultDone`, on every path: success, refusal, or fault. |
| **Unbind** | Closes the connection. No response, by protocol. |
| **Abandon** | A silent no-op. The loop answers one request at a time, so by the time an Abandon is decoded the operation it names has completed. Cancellation of an in-flight search comes from the connection token and the search's own deadline, both linked, so dropping the connection stops work against the database. |
| **Extended: StartTLS** | The transport upgrade described above. |
| **Extended: anything else** | `unwillingToPerform` with fixed diagnostic text (`extended operation is not supported`); the requested OID is not echoed. |
| **Add / Modify / Delete / ModifyDN / Compare** | Not implemented. An unrecognized protocolOp is a fatal protocol error: the server sends a Notice of Disconnection and closes rather than guessing a response shape. |

**Scopes.** `baseObject`, `singleLevel`, and `wholeSubtree` are all served. A base that names one entry narrows by the RDN value as a bound **parameter**, never an interpolation.

## Supported filters

| Filter | Support |
|--------|---------|
| `(attr=value)` equality | Text attributes ignore case (caseIgnoreMatch) on every database. A text value is pushed down as `_istarts_with`, other syntaxes as `_eq`, then every fetched row is evaluated exactly. A negated text equality is not pushed down. |
| `(attr=initial*any*final)` substrings | Supported, ignoring case (caseIgnoreSubstringsMatch, pushed down as `_istarts_with` / `_icontains` / `_iends_with`). An escaped literal `*` in a fragment stays a literal. |
| `(attr>=value)` / `(attr<=value)` | Supported. Text attributes order ignoring case and are evaluated without pushdown, because no SQL ordering is portable to caseIgnore ordering; other syntaxes are pushed down. |
| `(attr=*)` present | Supported. |
| `(&…)` / `(\|…)` / `(!…)` | Supported, bounded by `MaxNestingDepth` and `MaxFilterComponents`. |
| `(attr~=value)` approximate | Accepted, evaluated as equality (not a phonetic match), including `(objectClass~=…)`. |
| `(attr:rule:=value)` extensibleMatch | **Not supported.** Decoded so the filter tree stays complete, then treated as undefined: it constrains nothing and **matches nothing**. A search using it returns zero entries rather than everything. |

Filter pushdown is a sound **over-approximation**: the pipeline narrows the fetch, and every fetched row is then evaluated exactly before it becomes an entry. A filter can only ever narrow what the bound identity was already permitted to read; there is no code path by which one widens it. Values bind as query parameters and are never concatenated into SQL.

## Attributes, members, and the subschema

A search returns the attributes it asked for, or all mapped attributes when it names none. In both cases, only attributes whose column the bound identity may read are returned. A mapped attribute denied by policy is absent, matching a nonexistent attribute (RFC 4511 §4.5.1.8), whether the request named it explicitly or used `*`. Naming a denied attribute never produces an authorization error, so a caller cannot distinguish a hidden column from a missing one. A filter referencing a denied attribute is the one exception: the column is still requested and the pipeline refuses the search, because evaluating the filter without it would mis-match. `1.1` (the no-attributes OID) returns bare DNs, and `typesOnly` returns attribute types with no values.

### Attribute value rendering

Mapped columns serialize to LDAP attribute values according to their derived syntax:

| Column syntax | Database types | Rendered wire value |
|---------------|----------------|---------------------|
| `NULL` | Any nullable column | Attribute omitted (never emitted as an empty string) |
| `Boolean` | `bit`, `bool`, `boolean` | `TRUE` or `FALSE` |
| `GeneralizedTime` | `date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamptz`, `timestamp with/without time zone` | UTC `yyyyMMddHHmmssZ` (for example, `20261129143000Z`) when the database driver returns a `DateTime`; a value the driver returns as another type (`DateTimeOffset`, `DateOnly`) renders as its invariant-culture string. Filters accept RFC 4517 GeneralizedTime and ISO-8601 |
| `OctetString` | `binary`, `varbinary`, `image`, `bytea`, `blob`, `rowversion`, `timestamp` | Base64 string; text filter assertions evaluate as undefined (match nothing) |
| `Integer` / `DirectoryString` | Integer, decimal, text, and other types | Invariant-culture string representation |

**`member`** is synthesized for an entry whose table declares `ldap-member`. Values are DNs built from the *target* family's own mapping, escaped like any other DN. Both join legs run as transformed intents under the bound identity, so a member the caller cannot see never appears—including when the junction row itself is visible but the target row is not. Membership is **not** expanded transitively, and a cyclic membership terminates. A group with more members than `MaxMembersPerEntry`, or a search whose `member` and `memberOf` values add up to more than `MaxMembershipValuesPerSearch`, answers `adminLimitExceeded` for the whole search rather than returning a truncated member list.

**`memberOf`** is the reverse attribute, and is **off by default** (`MemberOfEnabled`). Two constraints apply to `memberOf`:

- It is resolved only when the client actually asks for it, since it costs an extra bounded query.
- It is **absent for a direct one-to-many** relationship. That kind carries its back-reference on the member row, which a search does not project; publishing it would require guessing a second single-column key. Omitting the attribute avoids returning a partially populated group list.

A **composite-key** membership relationship is refused: a many-to-many with a composite bridge is a startup failure, and a composite multi-link resolves nothing rather than joining on a partial key.

**The subschema** is generated from the entry families the session can reach, using the same index the search path resolves against. Introspection uses the same authorization projection as the data path. Credential columns are structurally absent, because an attribute type reaches the subschema only by being a published attribute and the parser refuses to publish a credential column.

## Search bounds and paged results

Each effective limit is the **minimum** of the server's ceiling and what the client asked for, so a client can narrow a limit and never raise one. Reaching a limit is reported rather than silently truncating: `sizeLimitExceeded` for the result ceiling, `timeLimitExceeded` for the duration, `adminLimitExceeded` for the membership fan-out.

**Paged results** (RFC 2696, OID `1.2.840.113556.1.4.319`) is the only request control this front door implements. A page larger than `MaxPageSize` is narrowed. The response carries a resume cookie; an **empty** cookie signals the last page, so a client always knows when paging is complete.

The cookie is integrity-protected and **bound to the search shape and the identity** that was issued it. A cookie that is forged, tampered with, expired, replayed by a different identity, or replayed into a different search is refused outright with `unavailableCriticalExtension`. It never falls back to a fresh scan from the beginning.

> **Set `PagedResultsCookieSecret` for any deployment with more than one instance.**
> Leaving it unset generates a random per-process key. That prevents cookie forgery,
> but outstanding cookies stop validating on restart and across instances behind a
> load balancer, so a client paging through a result set gets a refusal partway.
> The unset case logs a warning at startup.

Results are ordered by all of the table's key columns (including every column of a composite key) so row order stays deterministic across pages.

## Unsupported controls

A control this server does not implement and that the client marked **critical** makes the whole operation unserviceable: it is refused with `unavailableCriticalExtension` and nothing executes, per RFC 4511 §4.1.11. A non-critical unsupported control is ignored and the search runs. Server-side sort (`1.2.840.113556.1.4.473`) and VLV are in the unsupported set.

## Tenant isolation in one namespace

There are **no per-tenant subtrees**. All mapped entries share one DN namespace under the single base DN. Isolation is enforced by the pipeline rather than by tree structure: each search runs as a query intent under the bound identity, and the tenant, policy, and soft-delete transformers AND their predicates onto it.

A reviewer should check these consequences:

- Two identities issuing the **same** request text get disjoint answers.
- A search for another tenant's entry **by its exact DN** is answered identically to a search for a DN that does not exist. Both return `success` with zero entries and an empty diagnostic, so the wire never confirms that an account exists.
- A container or entry of a table the caller may not read at all resolves like one that is not configured: `noSuchObject` for a base inside it, and no entries from a subtree search above it. The wire never confirms that the table is mapped.
- A filter naming another tenant's attribute value matches nothing.
- A `member` list never names an entry outside the caller's scope, in either direction of the join.
- A session that carries **no** projected identity is refused rather than run unscoped. Refusing sessions with an empty user context guarantees the LDAP front door never issues an unscoped query, regardless of pipeline policy configuration.

Do not try to model tenancy as DN structure. Map the tables and let the pipeline scope them.

## Result codes

| Condition | Result code |
|-----------|-------------|
| Success | `success` (0) |
| Malformed request control | `protocolError` (2) on the operation; the session survives |
| Fatal wire violation / unknown protocolOp | `protocolError` (2) as a Notice of Disconnection, then close |
| Search hit the result ceiling | `sizeLimitExceeded` (4), with the entries found so far. Only an entry past the ceiling triggers it: a result of exactly the ceiling is complete |
| Search hit the time ceiling | `timeLimitExceeded` (3) |
| Membership fan-out over `MaxMembersPerEntry` or `MaxMembershipValuesPerSearch`, or a membership read cut by the model row ceiling (`MaxQueryRows`) | `adminLimitExceeded` (11) |
| Connection over `MaxConnections` | Cleartext port: `busy` (51) as a Notice of Disconnection, then close. LDAPS port: closed before the TLS handshake, with no LDAP response |
| Unsupported **critical** control, or a bad/forged/expired paging cookie | `unavailableCriticalExtension` (12) |
| Credentialed bind on a cleartext transport | `confidentialityRequired` (13) |
| Any bind failure whatsoever | `invalidCredentials` (49) |
| Search before binding; anonymous session reaching for data; session with no projected identity; a tenant or policy denial raised by the pipeline (an explicitly named attribute is never the trigger; see [Attributes, members, and the subschema](#attributes-members-and-the-subschema)) | `insufficientAccessRights` (50) |
| A search a [schema reload](/BifrostQL/concepts/schema-generation/) overtook | `busy` (51), diagnostic `The schema was reloaded while this request ran; send the request again.` Nothing ran; send the search again. (`unavailable` means a subsystem is offline, which this is not.) |
| StartTLS with no certificate configured | `unavailable` (52) |
| StartTLS out of order | `operationsError` (1) |
| Unsupported extended operation (fixed text; the request OID is not echoed); bind or search on a listener with no seam to serve it | `unwillingToPerform` (53) |
| Base names nothing published, is malformed, is outside the base DN, or names a table this identity may not read (a row this identity cannot see under a readable container is `success` with zero entries) | `noSuchObject` (32) |
| Any internal fault | `operationsError` (1), diagnostic blanked |

**Diagnostics are sanitized.** An internal exception can wrap raw driver or transformer text such as qualified table names or context-key names, so it is logged server-side and the wire receives only a result code. A denial names neither the table nor the column nor the context key it was denied by. The one message class forwarded verbatim is the adapter's own protocol text, built from the caller's request.

## Non-goals

Not provided:

- **No writes.** Add, modify, delete, and modifyDN do not exist on this wire. This is a directory *view* of your tables; change them through GraphQL or the mutation pipeline.
- **No SASL, no Kerberos/GSSAPI.** Simple bind over a confidential transport is the only authentication mechanism; a SASL bind choice is refused with the same uniform `invalidCredentials`, and every non-StartTLS extended operation with `unwillingToPerform`.
- **No replication.** There is no replica agreement, no changelog, no `syncrepl`.
- **No referrals or chaining.** A base outside the configured namespace is `noSuchObject`, never a referral to somewhere else.
- **Not Active Directory.** No AD schema, no domain controller behaviors, no `sAMAccountName`/`objectSid` semantics, no group policy, no LDAP ping.
- **No ACIs / no directory-side access control.** Authorization is the BifrostQL policy and tenant model, applied by the pipeline. There is no per-entry ACL to configure here, and nothing in LDAP configures one.
- **No extensibleMatch, no server-side sort, no VLV, no persistent search.**
- **No schema modification.** The subschema is generated from your mapping metadata and is read-only.

## Connecting clients

### ldapsearch

Pass `-x` on every command so OpenLDAP `ldapsearch` uses simple bind instead of defaulting to SASL:

```bash
# Discovery: the RootDSE is readable without binding when anonymous bind is enabled.
ldapsearch -H ldap://localhost:389 -x -s base -b "" "(objectClass=*)"

# A real read, over StartTLS on the cleartext port.
ldapsearch -H ldap://localhost:389 -x -ZZ \
  -D "uid=ada,ou=people,dc=example,dc=com" -W \
  -b "ou=people,dc=example,dc=com" "(uid=ada)" uid cn mail

# The same, over LDAPS.
ldapsearch -H ldaps://localhost:636 -x \
  -D "uid=ada,ou=people,dc=example,dc=com" -W \
  -b "dc=example,dc=com" "(objectClass=inetOrgPerson)"

# Paged, for a large result set.
ldapsearch -H ldaps://localhost:636 -x -E pr=100/noprompt \
  -D "uid=ada,ou=people,dc=example,dc=com" -W \
  -b "ou=people,dc=example,dc=com" "(objectClass=*)"
```

`-ZZ` requires StartTLS to succeed rather than falling back to cleartext; use it rather than `-Z`. A credentialed bind without `-ZZ` or `ldaps://` is refused with `Confidentiality required (13)`.

Expected RootDSE output from the discovery command:

```text
dn:
objectClass: top
namingContexts: dc=example,dc=com
supportedLDAPVersion: 3
subschemaSubentry: cn=subschema
vendorName: BifrostQL
```

Expected entry output from the StartTLS user lookup:

```text
dn: uid=ada,ou=people,dc=example,dc=com
uid: ada
cn: Ada Lovelace
mail: ada@example.com
```

### Grafana

Grafana authenticates users by binding as a service account, searching for the user, then rebinding as that user. Point it at the LDAPS port:

```toml
# grafana.ini
[auth.ldap]
enabled = true
config_file = /etc/grafana/ldap.toml
```

```toml
# /etc/grafana/ldap.toml
[[servers]]
host = "bifrost.internal"
port = 636
use_ssl = true
start_tls = false
ssl_skip_verify = false
root_ca_cert = "/etc/grafana/bifrost-ca.crt"

bind_dn = "uid=grafana,ou=people,dc=example,dc=com"
bind_password = "${GRAFANA_LDAP_BIND_PASSWORD}"

search_filter = "(uid=%s)"
search_base_dns = ["ou=people,dc=example,dc=com"]

[servers.attributes]
username = "uid"
name = "cn"
email = "mail"

# Group mappings require the group search below to return entries this
# service account can see; memberOf is off by default on the BifrostQL side.
[[servers.group_mappings]]
group_dn = "cn=admins,ou=groups,dc=example,dc=com"
org_role = "Admin"

[[servers.group_mappings]]
group_dn = "*"
org_role = "Viewer"
```

Two things to get right, both consequences of the sections above:

- The **service account is a real directory identity**, so what Grafana can find is what that identity's tenant and policy scope permits. A service account scoped to one tenant cannot authenticate users of another.
- **`member` is returned, not filterable.** It is synthesized for a group table that declares `ldap-member`, after the rows are fetched, so a filter that asserts `(member=...)` matches nothing. Grafana's `memberOf`-style mapping needs `MemberOfEnabled = true` on the BifrostQL side, and does not work for a direct one-to-many membership relationship (see [Attributes, members, and the subschema](#attributes-members-and-the-subschema)).

Validating a real Grafana login end to end is the [LDAP Smoke Runbook](/BifrostQL/guides/ldap-smoke/).

## See also

- [Protocol Adapters (concept)](/BifrostQL/concepts/protocol-adapters/) — why an adapter owns only its wire and codec.
- [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/) — the intent APIs and conformance kit this front door is built on.
- [LDAP Smoke Runbook](/BifrostQL/guides/ldap-smoke/) — validate `ldapsearch` and Grafana end to end.
- [PostgreSQL Wire Protocol (pgwire)](/BifrostQL/guides/pgwire/) — the sibling read-only SQL front door.
- [Authentication](/BifrostQL/guides/authentication/) — how principals and claims are mapped.
- [Multi-Tenant Org Model](/BifrostQL/guides/org-model/) — the tenant model the directory is scoped by.
