---
title: "LDAP Endpoint for SQL Users and Groups"
description: "Serve SQL user and group tables as a read-only LDAPv3 directory over LDAPS or StartTLS, then connect ldapsearch and Grafana."
---

Suppose your shop's staff and teams live in SQL Server, and Grafana wants an LDAP directory for sign-in. Keeping a separate directory server in step with SQL is a second job. BifrostQL's LDAP [protocol adapter](/BifrostQL/concepts/protocol-adapters/) answers read-only LDAPv3 searches straight from your mapped tables, using the same GraphQL pipeline that enforces read policies, soft-delete, and tenant (per-customer) filters.

If you need directory writes, Active Directory features, SASL/Kerberos, or replication, run OpenLDAP or Active Directory instead. If your client speaks SQL, use [PostgreSQL Wire Protocol (pgwire)](/BifrostQL/guides/pgwire/).

Once wired up, `ldapsearch` binds (LDAP's word for signing in) as Mia over LDAPS and reads Mia's row and team straight from SQL Server:

```bash
ldapsearch -x -LLL -H ldaps://127.0.0.1:1636 \
  -D "uid=mia,ou=people,dc=shop,dc=example" -W \
  -b "dc=shop,dc=example" "(uid=mia)"
```

```text
dn: uid=mia,ou=people,dc=shop,dc=example
objectClass: inetOrgPerson
uid: mia
cn: Mia Torres
mail: mia@example.com
memberOf: cn=managers,ou=groups,dc=shop,dc=example
```

Here's how to get there.

## Before you start

You need four things on your machine:

- **The .NET 10 SDK** builds the host and runs a one-file program.
- **SQL Server with the shop database** holds the sample tables; [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql) creates the database.
- **Bash and OpenSSL** generate the local TLS certificate. On Windows, use WSL or Git Bash for the certificate commands (not tested there).
- **`ldapsearch`** (`ldap-utils` on Debian and Ubuntu) queries the directory.

Create the host project and add the server and SQL Server packages:

```bash
dotnet new web -n ShopDirectory
cd ShopDirectory
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.SqlServer
```

## People and teams in SQL

This walkthrough adds `staff`, `teams`, and `team_members` tables to the shop database and signs in as Mia. First, put `hash.cs` in its own folder beside `ShopDirectory` with no project file, and run `dotnet run hash.cs` there four times to hash four passwords, one each for `mia`, `leo`, `priya`, and `grafana`, getting an `AQAAAA...` hash each time:

```csharp
#:sdk Microsoft.NET.Sdk.Web
using Microsoft.AspNetCore.Identity;

Console.Error.Write("Password: ");
Console.WriteLine(new PasswordHasher<string>().HashPassword("", Console.ReadLine()!));
```

Run this SQL in your shop database, replacing each `<hash>` with a hash from `hash.cs`. The `team_members` table has only the two foreign keys, so BifrostQL exposes the `staff` relationship on `teams` automatically.

```sql
CREATE TABLE staff (
    id            INT IDENTITY PRIMARY KEY,
    username      NVARCHAR(50)  NOT NULL UNIQUE,
    full_name     NVARCHAR(100) NOT NULL,
    email         NVARCHAR(200) NOT NULL,
    password_hash NVARCHAR(200) NOT NULL,
    active        BIT           NOT NULL DEFAULT 1
);
CREATE TABLE teams (
    id          INT IDENTITY PRIMARY KEY,
    name        NVARCHAR(50)  NOT NULL UNIQUE,
    description NVARCHAR(200) NOT NULL
);
CREATE TABLE team_members (
    team_id  INT NOT NULL REFERENCES teams(id),
    staff_id INT NOT NULL REFERENCES staff(id),
    PRIMARY KEY (team_id, staff_id)
);
INSERT INTO staff (username, full_name, email, password_hash) VALUES
    ('mia',     'Mia Torres',              'mia@example.com',     '<hash>'),
    ('leo',     'Leo Grant',               'leo@example.com',     '<hash>'),
    ('priya',   'Priya Shah',              'priya@example.com',   '<hash>'),
    ('grafana', 'Grafana service account', 'grafana@example.com', '<hash>');
INSERT INTO teams (name, description) VALUES
    ('managers', 'Store managers'), ('warehouse', 'Warehouse crew'), ('support', 'Customer support');
INSERT INTO team_members (team_id, staff_id) VALUES (1, 1), (2, 2), (3, 3);
```

## Create a TLS certificate

BifrostQL refuses credentialed binds over plain TCP, so you need a TLS certificate whose SAN (Subject Alternative Name) includes `127.0.0.1`. Back in `ShopDirectory`, export a password of your choice in `LDAP_PFX_PASSWORD` and run these commands in the same shell you'll use to start the host:

```bash
openssl req -x509 -newkey rsa:2048 -nodes -days 30 -keyout ca.key -out ca.crt -subj "/CN=Shop test CA"
openssl req -newkey rsa:2048 -nodes -keyout ldap.key -out ldap.csr -subj "/CN=shop-ldap"
openssl x509 -req -in ldap.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 30 -out ldap.crt \
  -extfile <(printf "subjectAltName=IP:127.0.0.1")
openssl pkcs12 -export -out ldap.pfx -inkey ldap.key -in ldap.crt -certfile ca.crt -passout env:LDAP_PFX_PASSWORD
```

## Mapping tables into the directory

BifrostQL publishes nothing over LDAP until you declare a base DN (Distinguished Name, the root of the directory tree) on `:root` and mapping rules on each table. Put the connection string, ports, certificate path, and mapping rules in `appsettings.json`, with your own server and password in `ConnectionStrings:bifrost`. Ports `1389` and `1636` avoid Linux privileges below 1024; standard LDAP ports are `389` for StartTLS and `636` for LDAPS:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
  },
  "LdapPort": 1389,
  "LdapsPort": 1636,
  "Certificate": {
    "Path": "ldap.pfx"
  },
  "BifrostQL": {
    "DisableAuth": true,
    "Metadata": [
      ":root { ldap-base-dn: dc=shop,dc=example }",
      "dbo.staff { ldap-object-class: inetOrgPerson; ldap-dn-template: uid={username},ou=people; ldap-attributes: uid=username,cn=full_name,mail=email; ldap-credential: password_hash; policy-actions: read; policy-read-deny: password_hash }",
      "dbo.teams { ldap-object-class: groupOfNames; ldap-dn-template: cn={name},ou=groups; ldap-attributes: cn=name,description=description; ldap-member: staff }"
    ]
  }
}
```

`"DisableAuth": true` opens GraphQL on this machine for local testing while LDAP still requires a sign-in; remove it and configure [Authentication](/BifrostQL/guides/authentication/) before deploying. Each rule names `:root` or a table followed by semicolon-separated keys in braces; see the [Metadata Keys Reference](/BifrostQL/reference/metadata-keys/#ldap).

Here `inetOrgPerson` and `groupOfNames` are the standard LDAP names for a person and a group. Each entry's DN joins three parts, so Mia becomes `uid=mia,ou=people,dc=shop,dc=example`:

- `uid=mia` is the RDN (Relative Distinguished Name), built from `uid={username}` and Mia's row.
- `ou=people` is the container from `ldap-dn-template`.
- `dc=shop,dc=example` is the root from `ldap-base-dn`.

Containers are derived from your templates automatically, and tables marked [`visibility: hidden`](/BifrostQL/reference/metadata-keys/) stay out of the directory.

On `dbo.staff`, `ldap-credential` hides `password_hash` on LDAP, while `policy-actions: read; policy-read-deny: password_hash` hides it on GraphQL and other endpoints.

On `dbo.teams`, `ldap-member` names a one-to-many or many-to-many relationship; if a link table carries extra columns, declare the relationship first, as in `many-to-many: users:user_groups; ldap-member: users`.

If a metadata rule is invalid, the host still starts, GraphQL answers HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.`, and the log names the table, key, and reason (such as `[ldap-member]` reporting `does not name a known relationship on the table`).

## Sign-in and start

LDAP sign-in is your host's code, because BifrostQL ships no default `ILdapCredentialStore` or `ILdapPasswordHasher`. Without both, the listener still starts and refuses TLS binds with `unwillingToPerform` (`bind authentication is not enabled on this listener`). Over plain TCP without TLS, `confidentialityRequired`, result code 13, comes first even when no store is registered.

Add `StaffSignIn.cs` to verify passwords against `staff` with ASP.NET Core's `PasswordHasher<string>`, passing `"ldap"` as the authentication type so `ClaimsIdentity.IsAuthenticated` is `true`:

```csharp
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Server.Ldap;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;

public sealed class StaffCredentialStore(IConfiguration config) : ILdapCredentialStore
{
    static readonly Regex Person = new("^uid=([a-z0-9]+),ou=people,dc=shop,dc=example$");

    public async Task<LdapCredentialRecord?> FindAsync(string dn, CancellationToken ct)
    {
        await using var db = new SqlConnection(config.GetConnectionString("bifrost"));
        await db.OpenAsync(ct);
        await using var find = new SqlCommand(
            "SELECT password_hash, active FROM staff WHERE username = @name", db);
        var name = Person.Match(dn).Groups[1].Value;
        find.Parameters.AddWithValue("@name", name);
        await using var row = await find.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        var user = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, name)], "ldap");
        return new(row.GetString(0), new ClaimsPrincipal(user), row.GetBoolean(1));
    }
}

public sealed class StaffPasswordHasher : ILdapPasswordHasher
{
    readonly PasswordHasher<string> _hasher = new();

    // Checked for an unknown name, so it takes as long as a known one.
    public string DecoyHash { get; } =
        new PasswordHasher<string>().HashPassword("", Guid.NewGuid().ToString());

    public bool Verify(ReadOnlySpan<byte> password, string passwordHash) =>
        _hasher.VerifyHashedPassword("", passwordHash, Encoding.UTF8.GetString(password))
            != PasswordVerificationResult.Failed;
}
```

This sample store accepts only the plain spelling `uid=mia,ou=people,dc=shop,dc=example`, so `UID=mia` or a space after a comma gets result code 49 (`invalidCredentials`).

Replace `Program.cs` to register the listener and both services:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Ldap;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));
builder.Services.AddBifrostLdap(o =>
{
    o.Port = config.GetValue<int>("LdapPort");
    o.LdapsPort = config.GetValue<int>("LdapsPort");
    o.TlsCertificatePath = config["Certificate:Path"];
    o.TlsCertificatePassword = config["Certificate:Password"];
    o.MemberOfEnabled = true; // Grafana reads a person's groups from memberOf
});

// Who may sign in, and how a password is checked: the host's own code.
builder.Services.AddSingleton<ILdapCredentialStore, StaffCredentialStore>();
builder.Services.AddSingleton<ILdapPasswordHasher, StaffPasswordHasher>();

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
```

Pass the certificate password through the environment and start the host:

```bash
Certificate__Password="$LDAP_PFX_PASSWORD" dotnet run
```

The startup log shows the two LDAP ports with `http://` in front; they speak LDAP all the same. Invalid listener options abort startup right away: `LdapsPort` without a certificate, an unreadable certificate or one without a private key, invalid limits, or an unknown or ambiguous `Endpoint`.

## First search

In a second terminal in `ShopDirectory`, point `ldapsearch` at your test CA:

```bash
export LDAPTLS_CACERT="$PWD/ca.crt"
```

Always pass `-x` for simple bind so `ldapsearch` skips SASL, and use `127.0.0.1` or the server's real hostname rather than `localhost`, because OpenLDAP checks `localhost` against the machine's own name and rejects a `localhost` certificate.

Run this `ldapsearch` command and enter Mia's password to see the entry with `memberOf`:

```bash
ldapsearch -x -LLL -H ldaps://127.0.0.1:1636 \
  -D "uid=mia,ou=people,dc=shop,dc=example" -W \
  -b "dc=shop,dc=example" "(uid=mia)"
```

Without `tenant-filter` on these tables, everybody who signs in can read every mapped row that no other rule hides; see [Tenant isolation in one namespace](#tenant-isolation-in-one-namespace) and the [LDAP Smoke Runbook](/BifrostQL/guides/ldap-smoke/) for multi-tenant setups.

List the teams:

```bash
ldapsearch -x -LLL -H ldaps://127.0.0.1:1636 \
  -D "uid=mia,ou=people,dc=shop,dc=example" -W \
  -b "dc=shop,dc=example" "(objectClass=groupOfNames)"
```

All three teams come back, each with its `member` DNs; the output below shows the first:

```text
dn: cn=managers,ou=groups,dc=shop,dc=example
objectClass: groupOfNames
cn: managers
description: Store managers
member: uid=mia,ou=people,dc=shop,dc=example
```

To upgrade plain port `1389` with StartTLS, pass `-ZZ` instead of `-Z` so `ldapsearch` won't fall back to cleartext. Naming `cn` returns just the DN and that attribute:

```bash
ldapsearch -x -LLL -H ldap://127.0.0.1:1389 -ZZ \
  -D "uid=mia,ou=people,dc=shop,dc=example" -W \
  -b "dc=shop,dc=example" "(uid=mia)" cn
```

```text
dn: uid=mia,ou=people,dc=shop,dc=example
cn: Mia Torres
```

To page two rows at a time, pass the paged-results control:

```bash
ldapsearch -x -LLL -H ldaps://127.0.0.1:1636 -E pr=2/noprompt \
  -D "uid=mia,ou=people,dc=shop,dc=example" -W \
  -b "dc=shop,dc=example" "(objectClass=inetOrgPerson)" dn
```

The server returns two DNs with a resume cookie, then the last two DNs with an empty cookie marking the end.

If a command fails, the result code tells you why:

- **`Invalid credentials (49)`** means the DN wasn't found, the password is wrong, `active` is `0`, or a failed-bind rate limit tripped.
- **`Confidentiality required (13)`** (`a credentialed bind requires a confidential transport (LDAPS or StartTLS)`) means you bound over `ldap://` without `-ZZ`. For local debugging without TLS, `AllowInsecureSimpleBind = true` permits cleartext binds with a startup warning; keep it off everywhere else.
- **`No such object (32)`** means the base isn't mapped (like `ou=orders,dc=shop,dc=example`), the DN is malformed, the base falls outside `ldap-base-dn`, or policy hides that table.

<details>
<summary>Anonymous root discovery (RootDSE)</summary>

RootDSE is the root discovery entry at an empty base DN. It's off on the host above; to try it, add `o.AnonymousBindEnabled = true;` to `AddBifrostLdap` and restart, then read it over `ldap://` without binding:

```bash
ldapsearch -x -LLL -H ldap://127.0.0.1:1389 -s base -b "" "(objectClass=*)"
```

```text
dn:
objectClass: top
namingContexts: dc=shop,dc=example
supportedLDAPVersion: 3
subschemaSubentry: cn=subschema
vendorName: BifrostQL
```

</details>

## Grafana

Grafana signs a user in by binding as `uid=grafana`, searching for the user, and rebinding as them. Enable LDAP in `grafana.ini` or via `GF_AUTH_LDAP_ENABLED=true` and `GF_AUTH_LDAP_CONFIG_FILE=/etc/grafana/ldap.toml`, copy `ca.crt` to `/etc/grafana/bifrost-ca.crt`, and save `/etc/grafana/ldap.toml`:

```ini
# grafana.ini
[auth.ldap]
enabled = true
config_file = /etc/grafana/ldap.toml
```

```toml
# /etc/grafana/ldap.toml
[[servers]]
host = "127.0.0.1"
port = 1636
use_ssl = true
start_tls = false
ssl_skip_verify = false
root_ca_cert = "/etc/grafana/bifrost-ca.crt"

bind_dn = "uid=grafana,ou=people,dc=shop,dc=example"
bind_password = "${GRAFANA_LDAP_BIND_PASSWORD}"

search_filter = "(uid=%s)"
search_base_dns = ["ou=people,dc=shop,dc=example"]

[servers.attributes]
username = "uid"
name = "cn"
email = "mail"
member_of = "memberOf"

[[servers.group_mappings]]
group_dn = "cn=managers,ou=groups,dc=shop,dc=example"
org_role = "Admin"

[[servers.group_mappings]]
group_dn = "*"
org_role = "Viewer"
```

Set `GRAFANA_LDAP_BIND_PASSWORD` in Grafana's service environment to the password you chose for `grafana`, then restart Grafana. Mia signs in as `Admin` and Leo as `Viewer`. Moving Leo to `managers` in `team_members` makes Leo `Admin` on the next sign-in, and setting `active = 0` on Priya refuses Priya's next sign-in with `Invalid username or password`.

This `ldap.toml` needs both `member_of = "memberOf"` and `MemberOfEnabled = true` on BifrostQL for group roles. Because `member` and `memberOf` are computed after rows are fetched, `(member=...)` and `(memberOf=...)` filters match nothing; without `member_of`, Grafana falls through to this file's `*` mapping and signs Mia in as `Viewer`. `memberOf` also requires a many-to-many relationship, covered in [Attributes, members, and the subschema](#attributes-members-and-the-subschema), and `uid=grafana` finds only users its own read rules allow.

`AddBifrostLdap` defaults `BindAddress` to `127.0.0.1`, which works on the same host; inside a container, `127.0.0.1` is the container itself. For a container or another machine, widen `BindAddress` to a private interface (both LDAP ports open there, so pair it with TLS and firewall rules), issue a new certificate naming the address Grafana connects to since the sample certificate only names `127.0.0.1`, and update `host`, `port`, and `root_ca_cert` in `ldap.toml`.

On any machine, all failed sign-ins through Grafana come from Grafana's one address and share the `MaxBindAttemptsPerSource` limit of 100 a minute; see [Authentication and identity mapping](#authentication-and-identity-mapping). Raise it only if your users really reach it; `500` in the sample below is only an example.

<details>
<summary>Host setup for Grafana on another machine</summary>

```csharp
using System.Net;
using BifrostQL.Server.Ldap;

builder.Services.AddBifrostLdap(o =>
{
    o.BindAddress = IPAddress.Parse("10.0.1.15"); // internal interface; widens both ports to that network
    o.Port = 389;
    o.LdapsPort = 636;
    o.TlsCertificatePath = "/etc/bifrost/ldap.pfx";
    o.TlsCertificatePassword = config["Certificate:Password"];
    o.MemberOfEnabled = true;
    o.MaxBindAttemptsPerSource = 500; // Grafana sends every user's failed bind from its own IP
});
```

</details>

To validate `ldapsearch` and Grafana end to end, follow the [LDAP Smoke Runbook](/BifrostQL/guides/ldap-smoke/).

## Authentication and identity mapping

Who may sign in is your credential store's decision. Tenant, soft-delete, and policy rules guard searches, whereas `ILdapCredentialStore.FindAsync` runs outside the SQL pipeline, so soft-deleted or inactive rows can sign in unless your store checks them.

`FindAsync` receives the raw bind DN string (parse it safely and parameterize your query) and returns `LdapCredentialRecord(PasswordHash, Principal, Enabled)`:

- **`PasswordHash`** holds a self-describing hash verified only through `ILdapPasswordHasher.Verify`, never plaintext.
- **`Principal`** is a candidate `ClaimsPrincipal` that [`IBifrostAuthContextFactory`](/BifrostQL/guides/protocol-adapters/#identity-the-auth-context-factory) turns into BifrostQL's user context. With the default factory, put the tenant in a claim named `LocalAuthClaims.Tenant` and each role in .NET's `ClaimTypes.Role` claim. That factory rejects principals without a subject or from an unmapped issuer.
- **`Enabled`** decides whether the account may sign in.

Return `null` for an unknown DN, and never return somebody else's or an empty identity. A bound connection keeps its identity until it closes, disabled rows still appear in searches unless filtered out, and a failed re-bind resets an active session to anonymous (RFC 4511 §4.2.1).

A password that reaches the check and fails returns `invalidCredentials` and leaves the connection open so the caller can't tell which check failed; see [Result codes](#result-codes). Two refusals come earlier and answer differently: a bind without TLS returns `confidentialityRequired`, code 13, and a listener with no store or hasher registered returns `unwillingToPerform`, code 53. Unknown DNs and wrong passwords both run `ILdapPasswordHasher.Verify`, using `DecoyHash` when the DN isn't found, while oversized passwords and rate-limited attempts fail before hashing.

Anonymous binds are off by default. When `AnonymousBindEnabled` is `true`, an anonymous session reads only the RootDSE and a bare subschema (the directory's self-describing list of objectClasses and attributes at `cn=subschema`) with nothing listed; any other base fails with `anonymous access is limited to the RootDSE and the subschema`, and the session expires at `AuthenticationTimeout`.

Only failed sign-ins count against the bind limits; a successful sign-in never does. Three caps apply per `BindRateLimitWindow` (1 minute), and clients behind a proxy or NAT share the source IP count:

- **`MaxBindAttemptsPerSource`** (default `100`) caps failures from one address across all accounts.
- **`MaxBindAttemptsPerAccount`** (default `10`) caps failures from one address for one bind DN, with case and whitespace variants sharing one window while other addresses keep their own count.
- **`MaxBindAttemptsPerAccountAcrossSources`** (default `100`) caps failures for one DN across all addresses combined. An address that signed in to that DN in the last 24 hours isn't refused by this cap; each account keeps up to 1,000 recently used addresses in memory, so after a restart an address must sign in once more to regain that exemption.

To hit a limit in a test, send wrong passwords from one address, since correct ones never trip it.

For an audit log or lockout hook, register an `ILdapBindObserver` implementing `void OnBind(LdapBindAuditRecord record)`. It receives `Outcome`, `BindDn`, `Source`, and `TimestampUtc` without passwords or hashes, and observer errors are logged and ignored so auditing never breaks sign-in.

| `LdapBindOutcome` | Meaning |
|---|---|
| `Success` | A credentialed bind verified and mapped to a user context. |
| `AnonymousSuccess` | An anonymous bind succeeded while `AnonymousBindEnabled` is true. |
| `InvalidCredentials` | The bind failed for an unknown DN, bad password, disabled user, or rejected principal. |
| `RateLimited` | A bind rate limit tripped before hashing ran. |
| `PasswordTooLong` | The password exceeded `MaxPasswordLength` before hashing ran. |
| `AnonymousDisabled` | An anonymous bind failed because `AnonymousBindEnabled` is false. |

<details>
<summary>Using bcrypt or Argon2id password hashes</summary>

If your table stores bcrypt (`$2*`) or Argon2id (`$argon2id$`) hashes instead of ASP.NET Core's `PasswordHasher`, implement `ILdapPasswordHasher` with a matching `DecoyHash` and return `false` on malformed hashes. Those hashers were not tested here.

</details>

## The credential column

`ldap-credential` keeps a password-hash column off LDAP: BifrostQL never returns it, omits it from the subschema, and lets filters on it match nothing. Model load rejects any rule that also lists that column in `ldap-attributes` or `ldap-dn-template`.

Because `ldap-credential` governs LDAP only, a table without `policy-read-deny: password_hash` still serves that column on GraphQL and other endpoints; with that rule in place, GraphQL refuses the query with `The query references a field that is not permitted by authorization policy.` while LDAP sign-in keeps working. Tables without `ldap-credential` get no LDAP credential guard.

<details>
<summary>Reading the configured column name in custom stores</summary>

A custom `ILdapCredentialStore` that queries the mapped table can read the column name from `LdapMappingConfig.FromTable(table).CredentialColumn`.

</details>

## Transport security

A credentialed bind on plain TCP is refused before your credential store runs, leaving the connection open for StartTLS. Anonymous binds skip this gate because they carry no password.

- **LDAPS** on `LdapsPort` finishes the TLS handshake before the first LDAP byte while holding a slot under `TlsHandshakeTimeout`.
- **StartTLS** on `Port` upgrades a plain connection only before binding and before TLS is active; requesting it with TLS active answers `TLS is already established on this connection`, and pipelining plaintext bytes behind StartTLS triggers a fatal protocol error without negotiating TLS.

Both ports default to `127.0.0.1` (`IPAddress.Loopback`), while `UseUrls`, `ASPNETCORE_URLS`, and `--urls` keep listening alongside them.

## Tenant isolation in one namespace

All mapped entries share one namespace under `ldap-base-dn`, with no per-tenant subtrees. Isolation comes from `tenant-filter`, soft-delete, and policy rules in the pipeline:

- **Two tenant identities** running the same search get disjoint entries.
- **An exact-DN search** for another tenant's entry returns `success` with zero entries, matching a missing DN.
- **A search base** inside an unreadable table returns `noSuchObject`, and a subtree search above it omits those rows.
- **Filters and memberships** never match or include a target or link row from another tenant.
- **A session without an identity** is refused rather than running unscoped.

## Attributes, members, and the subschema

A search returns the attributes you request, or all mapped attributes when you request none, limited to columns your bound identity may read. Policy-denied columns vanish silently whether named explicitly or requested with `*` (RFC 4511 §4.5.1.8), while filtering on one is refused. Requesting OID `1.1` returns only entry names, and `typesOnly` returns attribute names without values.

| Syntax | Database types | Rendered value |
|---|---|---|
| `Boolean` | `bit`, `bool`, `boolean` | The value renders as `TRUE` or `FALSE`. |
| `GeneralizedTime` | `date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamptz`, `timestamp with/without time zone` | Values render as UTC `yyyyMMddHHmmssZ` (`20261129143000Z`), and a date and time without a zone is published as UTC, exactly as stored. Filters accept GeneralizedTime and ISO-8601. |
| `OctetString` | `binary`, `varbinary`, `image`, `bytea`, `blob`, `rowversion`, `timestamp` | Binary values render as Base64, and text filters match nothing. |
| `Integer` / `DirectoryString` | Numeric, text, and other types | Values render as invariant-culture strings. |

A `NULL` column is left out of the entry instead of being rendered as an empty string.

When a table declares `ldap-member`, BifrostQL builds `member` DNs from the target table's mapping and enforces your read rules on both the link table and the target table. Membership isn't transitive, cyclic groups terminate, and exceeding `MaxMembersPerEntry` or `MaxMembershipValuesPerSearch` fails with `adminLimitExceeded` instead of truncating. A relationship where either side joins on more than one column (a person or team table with a multi-column key) is refused; a link table like `team_members` that joins one column on each side works even though its primary key holds both foreign keys.

When `MemberOfEnabled` is `true`, `memberOf` runs an extra bounded query only when requested, and it isn't populated for direct one-to-many relationships. The subschema at `cn=subschema` lists only the objectClasses and attributes your bound identity can read.

## Search bounds and paged results

Each search's effective size and time limit is the smaller of the server's ceiling and the client's request, so a client can only narrow a limit. Returning exactly the entry ceiling finishes with `success`, while finding one entry past it returns `sizeLimitExceeded` with the entries collected so far.

**Paged results** (RFC 2696, OID `1.2.840.113556.1.4.319`) is the only request control BifrostQL supports. Requests over `MaxPageSize` narrow to `MaxPageSize`, and an empty cookie marks the last page. Each cookie is signed and bound to the search shape and identity, so forged, tampered, expired, other-identity, or different-search cookies fail.

> **Set `PagedResultsCookieSecret` for multi-instance hosts or restarts.** When unset, BifrostQL generates a random per-process key at start and logs a warning, so existing paging cookies fail after a restart or on another instance.

Any unsupported critical control fails the operation per RFC 4511 §4.1.11, while non-critical ones are ignored.

<details>
<summary>Supported operations, scopes, and filters</summary>

Scopes `baseObject`, `singleLevel`, and `wholeSubtree` are supported, and single-entry searches pass the RDN value as a SQL parameter. All filter values bind as SQL parameters and are never concatenated into SQL.

- **Operations:** Simple Bind, Search (zero or more `SearchResultEntry` messages then one `SearchResultDone`), Unbind, Abandon, and StartTLS are supported. Unbind closes silently, and Abandon is a silent no-op because each request finishes before the next is read; dropping the connection or hitting the deadline cancels an in-flight query. Any other extended operation fails with `extended operation is not supported`. Add, Modify, Delete, ModifyDN, and Compare send a fatal `protocolError` Notice of Disconnection and close.
- **Filters:** Equality `(attr=value)`, substrings `(attr=a*b*c)` where an escaped `*` stays literal, and ordering `(attr>=value)` or `(attr<=value)` compare text case-insensitively on every database. Presence `(attr=*)`, boolean `(&)`, `(|)`, and `(!)`, and approximate match `(attr~=value)` evaluated as equality rather than phonetic matching are supported. An `extensibleMatch` filter like `(attr:rule:=value)` matches nothing.

</details>

<details>
<summary>Non-goals</summary>

- **Writes** aren't supported; change rows through GraphQL or the mutation pipeline instead.
- **SASL and Kerberos** aren't supported; simple bind over TLS is the only sign-in method, and SASL binds return `invalidCredentials`.
- **Replication, referrals, and chaining** aren't supported; bases outside `ldap-base-dn` return `noSuchObject`.
- **Active Directory features** (`sAMAccountName`, `objectSid`, LDAP ping), directory ACIs, schema edits, `extensibleMatch`, and persistent search aren't supported.
- **Server-side sort** (`1.2.840.113556.1.4.473`) and Virtual List View aren't supported.

</details>

## Reference

### Metadata keys

Also in the [Metadata Keys Reference](/BifrostQL/reference/metadata-keys/#ldap).

| Key | Level | Meaning |
|---|---|---|
| `ldap-base-dn` | `:root` | The RFC 4514 base DN, required once any table maps to LDAP. |
| `ldap-object-class` | table | Comma-separated objectClasses opting the table in; it can't be empty. |
| `ldap-dn-template` | table | The relative DN: `attribute={column}` RDN plus static container segments. |
| `ldap-attributes` | table | Comma-separated `attribute=column` pairs, including the RDN attribute. |
| `ldap-credential` | table | The password-hash column hidden from LDAP attributes, DNs, filters, and subschema. |
| `ldap-member` | table | The one-to-many or many-to-many relationship published as `member`. |

<details>
<summary>DN design, syntax rules, and multi-database hosts</summary>

- **RDN placeholder:** Only the leftmost component of `ldap-dn-template` may hold `{column}`, and that naming attribute must appear in `ldap-attributes`.
- **Uniqueness:** Duplicate names in `ldap-attributes` (matched case-insensitively) and colliding DN shapes across tables fail model load.
- **Escaping:** Values in `ldap-base-dn` follow RFC 4514 escaping, so backslash-escape `,`, `+`, `=`, and `\` as in `o=Acme\, Inc,dc=example,dc=com`.
- **Attribute syntax:** Well-known attributes must match their column syntax, so mapping `description` onto an `int` column is rejected. `DirectoryString` covers `uid`, `cn`, `sn`, `givenName`, `displayName`, `mail`, `ou`, `o`, `dc`, `description`, `title`, `telephoneNumber`, `member`, and `memberOf`; `Integer` covers `uidNumber` and `gidNumber`; and `GeneralizedTime` covers `createTimestamp` and `modifyTimestamp` on `date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamptz`, and `timestamp with/without time zone`. Bare SQL Server `timestamp` is `rowversion` and maps as binary `OctetString`, `time` maps as `DirectoryString`, and custom attributes are unconstrained.
- **Multi-database hosts:** Hosts with several endpoints pass the same rule strings on `e.Metadata` inside `AddBifrostEndpoints`.

</details>

### Host options

`LdapWireOptions` validates every limit at registration and startup so invalid values abort the host ([Host Options Reference](/BifrostQL/reference/host-options/#ldapwireoptions)).

#### Listener and TLS

| Option | Type (default) | Meaning |
|---|---|---|
| `Port` | `int` (`389`) | The port for plain LDAP and StartTLS. |
| `BindAddress` | `IPAddress` (`IPAddress.Loopback`) | The IP address both ports bind. |
| `LdapsPort` | `int?` (`null`) | The implicit-TLS port (typically `636`); it requires a certificate. |
| `ServerCertificate` | `X509Certificate2?` (`null`) | The TLS certificate with private key; it overrides `TlsCertificatePath`. |
| `TlsCertificatePath` | `string?` (`null`) | The `.pfx` file path; an unreadable path aborts startup. |
| `TlsCertificatePassword` | `string?` (`null`) | The password for `TlsCertificatePath`. |
| `Endpoint` | `string?` (`null`) | The GraphQL endpoint served; `null` picks the sole endpoint or aborts. |
| `MaxConnections` | `int` (`100`) | The shared connection cap across both ports, taken before TLS. |
| `IdleTimeout` | `TimeSpan` (`5 min`) | How long a signed-in connection may sit idle. |
| `WriteTimeout` | `TimeSpan` (`1 min`) | The positive write/flush deadline; pre-bind writes also obey `AuthenticationTimeout`. |
| `TlsHandshakeTimeout` | `TimeSpan` (`30 s`) | The TLS handshake deadline while holding a slot. |
| `MaxMessageLength` | `int` (`1 MiB` / `1048576`) | The byte limit per message, checked before allocation. |

#### Authentication limits

| Option | Type (default) | Meaning |
|---|---|---|
| `AllowInsecureSimpleBind` | `bool` (`false`) | A dev-only switch for cleartext binds; it logs a warning and is never inferred. |
| `AnonymousBindEnabled` | `bool` (`false`) | A switch allowing anonymous binds for RootDSE and a bare subschema. |
| `AuthenticationTimeout` | `TimeSpan` (`30 s`) | The bind deadline and total lifetime of an anonymous session. |
| `MaxPasswordLength` | `int` (`4096`) | The max password bytes, checked before hashing. |
| `MaxBindAttemptsPerSource` | `int` (`100`) | The failed-bind cap per IP per window across accounts. |
| `MaxBindAttemptsPerAccount` | `int` (`10`) | The failed-bind cap per IP and normalized DN per window. |
| `MaxBindAttemptsPerAccountAcrossSources` | `int` (`100`) | The failed-bind cap per DN across IPs, exempting IPs signed in within 24 hours. |
| `BindRateLimitWindow` | `TimeSpan` (`1 min`) | The fixed window for all three bind limits. |

#### Search limits

| Option | Type (default) | Meaning |
|---|---|---|
| `MaxNestingDepth` | `int` (`32`) | The max filter nesting depth. |
| `MaxFilterComponents` | `int` (`1024`) | The max filter nodes per search. |
| `MaxSearchAttributes` | `int` (`1024`) | The max named attributes per search. |
| `MaxSearchResults` | `int` (`1000`) | The max entries returned; a client `sizeLimit` can only narrow it. |
| `MaxPageSize` | `int` (`500`) | The max page size; larger requests narrow to this cap. |
| `SearchBatchSize` | `int` (`200`) | The rows fetched per batch (reads 1 extra; capped at `max-query-rows` - 1, min 2, where [`max-query-rows`](/BifrostQL/guides/queries/) is the host's own limit on rows per query). |
| `MaxSearchDuration` | `TimeSpan` (`30 s`) | The max search duration; a client `timeLimit` can only narrow it. |
| `MaxMembersPerEntry` | `int` (`1000`) | The max `member` DNs per group before `adminLimitExceeded`. |
| `MaxMembershipValuesPerSearch` | `int` (`10000`) | The combined `member` and `memberOf` cap per search before `adminLimitExceeded`. |
| `MemberOfEnabled` | `bool` (`false`) | A switch that publishes reverse `memberOf` attributes. |
| `PagedResultsCookieSecret` | `string?` (`null`) | The HMAC key for paging cookies; unset uses a random per-process key and logs a warning. |
| `PagedResultsCookieTtl` | `TimeSpan` (`10 min`) | How long a paging cookie stays valid. |

### Result codes

| Condition | Result code |
|---|---|
| Search or bind succeeded | `success` (0) |
| Malformed request control | `protocolError` (2); the session stays open. |
| Wire framing error or unsupported write/compare op | `protocolError` (2) Notice of Disconnection, then close. |
| Search found an entry past the result ceiling | `sizeLimitExceeded` (4), with entries found so far. |
| Search hit the duration ceiling | `timeLimitExceeded` (3) |
| Membership cap or `max-query-rows` ceiling hit | `adminLimitExceeded` (11) |
| Connection exceeded `MaxConnections` | Cleartext sends `busy` (51) Notice then closes; LDAPS closes before TLS. |
| Unsupported critical control, or bad, forged, or expired cookie | `unavailableCriticalExtension` (12) |
| Credentialed bind over plain TCP | `confidentialityRequired` (13) |
| Unknown DN, wrong password, disabled user, rejected principal, oversized password, SASL bind, or rate-limited bind | `invalidCredentials` (49) |
| Unbound or anonymous data search, empty identity, or pipeline denial | `insufficientAccessRights` (50) |
| Search overtaken by a [schema reload](/BifrostQL/concepts/schema-generation/) | `busy` (51), `The schema was reloaded while this request ran; send the request again.` |
| StartTLS with no certificate configured | `unavailable` (52) |
| Out-of-order StartTLS or internal server fault | `operationsError` (1); internal faults blank diagnostics. |
| Unsupported extended op, or no credential store or hasher registered | `unwillingToPerform` (53) |
| Unmapped, malformed, out-of-scope, or unreadable table base | `noSuchObject` (32); hidden rows under a readable container return `success` (0) with zero entries. |

**Diagnostics are sanitized.** Internal exceptions log server-side and send only a result code on the wire, never naming tables, columns, or context keys; only the adapter's own protocol messages are forwarded.

## Related

- [LDAP Smoke Runbook](/BifrostQL/guides/ldap-smoke/): Validate `ldapsearch` and Grafana end to end, including multi-tenant claims.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): See how non-GraphQL front doors share one pipeline.
- [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/): Inspect the query and mutation intent APIs and conformance kit.
- [Authentication](/BifrostQL/guides/authentication/): Configure principals, claims, and `IBifrostAuthContextFactory`.
- [Multi-Tenant Org Model](/BifrostQL/guides/org-model/): Configure `tenant-filter` rules that scope directory reads.
- [PostgreSQL Wire Protocol (pgwire)](/BifrostQL/guides/pgwire/): Serve the same SQL tables to PostgreSQL clients.
