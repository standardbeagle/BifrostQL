---
title: "Test the LDAP Endpoint with ldapsearch and Grafana"
description: "Step-by-step checks for the BifrostQL LDAP endpoint: bind over StartTLS and LDAPS with ldapsearch, page results, log in from Grafana, verify tenant isolation."
---

The [LDAP front door](/BifrostQL/guides/ldap/) answers LDAPv3 on a TCP port and
serves your mapped tables as directory entries, with every read executing through
the same transformer pipeline as GraphQL.

This guide is a manual interoperability procedure for validating a live
deployment against external clients: OpenLDAP's `ldapsearch` and `ldapwhoami`
binaries and Grafana's LDAP authentication stack. Automated loopback tests
exercise the wire protocol against BifrostQL's own client; the steps below verify
that third-party LDAP clients accept the server's BER encoding, TLS handshakes,
result codes, paging cookies, and tenant isolation over real sockets.

The expected outputs below are derived from the server's source, not captured
from a recorded run. Until you have run a step yourself against a real
`ldapsearch` or Grafana, do not report it as passed.

## Prerequisites

- OpenLDAP client tools: `ldapsearch`, `ldapwhoami` (Debian/Ubuntu:
  `apt-get install ldap-utils`; macOS: bundled, or `brew install openldap`).
- A server certificate the client will trust. A self-signed certificate is fine if
  you pass its CA to the client explicitly — do not reach for
  `TLS_REQCERT never`, which would hide exactly the failure this step tests.
- Two accounts in different tenants, both able to bind. The tenant-isolation
  step is the one that cannot be faked from a single login.
- Grafana 10 or later, for the second half.

To generate a local test CA and PKCS#12 (`.pfx`) bundle for `localhost` without
relaxing client certificate verification:

```bash
export LDAP_PFX_PASSWORD="smoke-test-pfx-password"
export LDAP_COOKIE_SECRET="smoke-test-cookie-secret"

openssl req -x509 -newkey rsa:2048 -nodes -days 30 \
  -keyout ca.key -out ca.crt -subj "/CN=BifrostQL Test CA"

openssl req -newkey rsa:2048 -nodes \
  -keyout ldap.key -out ldap.csr -subj "/CN=localhost"
openssl x509 -req -in ldap.csr -CA ca.crt -CAkey ca.key -CAcreateserial \
  -out ldap.crt -days 30 \
  -extfile <(printf "subjectAltName=DNS:localhost,IP:127.0.0.1")
openssl pkcs12 -export -out ldap.pfx -inkey ldap.key -in ldap.crt \
  -certfile ca.crt -passout env:LDAP_PFX_PASSWORD
```

Example server wiring:

```csharp
builder.Services.AddBifrostLdap(o =>
{
    o.Port = 389;
    o.LdapsPort = 636;
    o.TlsCertificatePath = "/etc/bifrost/ldap.pfx";
    o.TlsCertificatePassword = Environment.GetEnvironmentVariable("LDAP_PFX_PASSWORD");
    o.Endpoint = "/graphql";
    o.PagedResultsCookieSecret = Environment.GetEnvironmentVariable("LDAP_COOKIE_SECRET");
    o.AnonymousBindEnabled = true;   // required for Step 1 (-x anonymous bind); leave false in production if anonymous discovery is not needed
    o.MemberOfEnabled = true;        // only if you will test Grafana group mappings
    // o.BindAddress stays loopback unless you deliberately widen it.
});

builder.Services.AddSingleton<ILdapCredentialStore, MyDirectoryCredentialStore>();
builder.Services.AddSingleton<ILdapPasswordHasher, MyArgon2idHasher>();
```

`MyDirectoryCredentialStore` and `MyArgon2idHasher` are placeholders you
implement for your deployment: BifrostQL ships no default `ILdapCredentialStore`
or `ILdapPasswordHasher`, so binds fail closed until both are registered. See
[Authentication and identity mapping](/BifrostQL/guides/ldap/#authentication-and-identity-mapping)
for the interface contracts.

Minimal two-tenant schema and seed rows for `ada` (tenant `1`, member of
`admins`) and `bob` (tenant `2`):

```sql
CREATE TABLE dbo.users (
    id            INT PRIMARY KEY,
    tenant_id     INT NOT NULL,
    username      VARCHAR(100) NOT NULL,
    full_name     VARCHAR(200) NOT NULL,
    email         VARCHAR(200) NOT NULL,
    password_hash VARCHAR(255) NOT NULL
);

CREATE TABLE dbo.groups (
    id          INT PRIMARY KEY,
    tenant_id   INT NOT NULL,
    name        VARCHAR(100) NOT NULL,
    description VARCHAR(255)
);

CREATE TABLE dbo.user_groups (
    id        INT PRIMARY KEY,
    tenant_id INT NOT NULL,
    group_id  INT NOT NULL REFERENCES dbo.groups(id),
    user_id   INT NOT NULL REFERENCES dbo.users(id)
);

-- Replace the placeholder hashes with hashes your registered ILdapPasswordHasher
-- verifies, for the passwords you export in ADA_PASSWORD and BOB_PASSWORD.
INSERT INTO dbo.users (id, tenant_id, username, full_name, email, password_hash) VALUES
    (1, 1, 'ada', 'Ada Lovelace', 'ada@example.com', '<hash-for-ADA_PASSWORD>'),
    (2, 2, 'bob', 'Bob Builder',  'bob@example.com', '<hash-for-BOB_PASSWORD>');

INSERT INTO dbo.groups (id, tenant_id, name, description) VALUES
    (1, 1, 'admins', 'Tenant 1 administrators');

INSERT INTO dbo.user_groups (id, tenant_id, group_id, user_id) VALUES
    (1, 1, 1, 1);
```

Export the matching plaintext passwords in the shell where you run `ldapsearch`,
and map the tables with these metadata rules (see
[Mapping tables into the directory](/BifrostQL/guides/ldap/#mapping-tables-into-the-directory)
for the full key reference):

```csharp
e.Metadata = new[]
{
    ":root { ldap-base-dn: dc=example,dc=com }",

    "dbo.users { tenant-filter: tenant_id; " +
                "ldap-object-class: inetOrgPerson; " +
                "ldap-dn-template: uid={username},ou=people; " +
                "ldap-attributes: uid=username,cn=full_name,mail=email; " +
                "ldap-credential: password_hash }",

    "dbo.groups { tenant-filter: tenant_id; " +
                 "ldap-object-class: groupOfNames; " +
                 "ldap-dn-template: cn={name},ou=groups; " +
                 "ldap-attributes: cn=name,description=description; " +
                 "many-to-many: users:user_groups; " +
                 "ldap-member: users }",

    "dbo.user_groups { tenant-filter: tenant_id }",
};
```

```bash
export ADA_PASSWORD="<ada-password>"
export BOB_PASSWORD="<bob-password>"
```

## Step 1 — Discovery without binding

This step requires `o.AnonymousBindEnabled = true` (when `false`, anonymous binds
are refused with `Invalid credentials (49)`).

```bash
ldapsearch -H ldap://localhost:389 -x -s base -b "" "(objectClass=*)"
```

**Expected:** the RootDSE, listing `namingContexts` (your base DN),
`supportedLDAPVersion: 3`, `subschemaSubentry: cn=subschema`, and
`vendorName: BifrostQL`:

```text
dn:
objectClass: top
namingContexts: dc=example,dc=com
supportedLDAPVersion: 3
subschemaSubentry: cn=subschema
vendorName: BifrostQL
```

Then:

```bash
ldapsearch -H ldap://localhost:389 -x -s base -b "cn=subschema" "(objectClass=*)"
```

**Expected:** the subschema entry exists as a bare skeleton — no
`objectClasses`, no `attributeTypes`:

```text
dn: cn=subschema
objectClass: top
objectClass: subschema
```

That is the anonymous session's ceiling. Finally:

```bash
ldapsearch -H ldap://localhost:389 -x -b "ou=people,dc=example,dc=com" "(objectClass=*)"
```

**Expected:** `Insufficient access rights (50)` with diagnostic
`anonymous access is limited to the RootDSE and the subschema`. An anonymous
session never reaches directory data. If this returns entries, stop — the
anonymous ceiling is broken.

## Step 2 — The cleartext gate

```bash
ldapsearch -x -H ldap://localhost:389 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "ou=people,dc=example,dc=com" "(uid=ada)"
```

**Expected:** `Confidentiality required (13)` and no entries:

```text
ldap_bind: Confidentiality required (13)
	additional info: a credentialed bind requires a confidential transport (LDAPS or StartTLS)
```

This is the gate working: a credentialed bind is refused on a cleartext transport
before the password is even resolved. If this succeeds, check whether
`AllowInsecureSimpleBind` has been left enabled — it is development-only and logs a
warning at every startup.

## Step 3 — StartTLS on the cleartext port

```bash
LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldap://localhost:389 -ZZ \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "ou=people,dc=example,dc=com" "(uid=ada)" uid cn mail
```

**Expected:** exactly one entry, DN `uid=ada,ou=people,dc=example,dc=com`, carrying
`uid`, `cn`, and `mail`:

```text
dn: uid=ada,ou=people,dc=example,dc=com
uid: ada
cn: Ada Lovelace
mail: ada@example.com
```

`-ZZ` (not `-Z`) makes StartTLS mandatory, so a silent fallback to cleartext
fails the command instead of passing the test.

**Also expected:** no attribute anywhere in the output resembles a password hash.
Grep for it explicitly — `| grep -i -e pass -e '\$2y\$' -e argon2` should find
nothing.

## Step 4 — LDAPS on its own port

```bash
LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldaps://localhost:636 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "dc=example,dc=com" "(objectClass=inetOrgPerson)" uid cn
```

**Expected:** the same entries Step 3 returned for the same identity. Both
confidential routes share one session loop, so any behavioral difference between
StartTLS and LDAPS is a defect.

```bash
LDAPTLS_CACERT=/path/to/ca.crt ldapwhoami -x -H ldaps://localhost:636 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD"
```

**Expected:** `Unwilling to perform (53)` with diagnostic
`extended operation is not supported` — `whoami` is an extended operation this
front door does not implement, and refusing it cleanly (rather than hanging or
dropping the connection) is the behavior under test.

## Step 5 — Tenant isolation across two logins

Run the same search twice, changing only the bind DN:

```bash
for who in ada:"$ADA_PASSWORD" bob:"$BOB_PASSWORD"; do
  user="${who%%:*}"; pass="${who#*:}"
  echo "== $user =="
  LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -LLL -H ldaps://localhost:636 \
    -D "uid=$user,ou=people,dc=example,dc=com" -w "$pass" \
    -b "dc=example,dc=com" "(objectClass=*)" dn
done
```

**Expected:** two disjoint DN lists. No DN appears under both identities. Then
the sharper check — ask one identity for the other's entry by its exact DN and
compare the output against a nonexistent DN under the same container:

```bash
LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -LLL -H ldaps://localhost:636 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -s base -b "uid=bob,ou=people,dc=example,dc=com" "(objectClass=*)" \
  > /tmp/foreign.out 2>&1; foreign_rc=$?

LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -LLL -H ldaps://localhost:636 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -s base -b "uid=nobody-at-all,ou=people,dc=example,dc=com" "(objectClass=*)" \
  > /tmp/missing.out 2>&1; missing_rc=$?

diff -u /tmp/foreign.out /tmp/missing.out && echo "exit codes: $foreign_rc vs $missing_rc"
```

**Expected:** both commands answer identically — `Success (0)` with zero entries
and an empty diagnostic (empty output under `-LLL` and exit code `0`, so `diff`
prints nothing). A foreign-tenant entry under a readable container must be
indistinguishable from an RDN that does not exist. Any difference between these
two outputs is an existence oracle.

## Step 6 — Paged results

```bash
LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldaps://localhost:636 \
  -E pr=50/noprompt \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "ou=people,dc=example,dc=com" "(objectClass=*)" dn
```

**Expected:** the full result set, walked in pages of 50, ending cleanly. Count the
DNs and confirm there are no duplicates and no gaps against a known row count.
`ldapsearch` handles the cookie itself; what you are testing is that our cookie
survives its round trip.

If you run more than one BifrostQL instance behind a load balancer, run this step
through the balancer. A page that fails partway with
`Critical extension is unavailable (12)` means `PagedResultsCookieSecret` is unset
or differs between instances.

## Step 7 — Grafana login

Configure Grafana as in the
[LDAP guide](/BifrostQL/guides/ldap/#grafana), then:

```bash
grafana cli admin ldap-status      # or the Server Admin → Authentication page
```

**Expected:** the connection to port 636 reports available.

Then, from the Grafana UI's **Server Admin → Users → LDAP** debug page, look up a
user by their `uid`.

**Expected:** the bind DN resolves, the user's `cn` and `mail` come back, and the
mapped org role matches your `group_mappings`. Finally, log in through the Grafana
sign-in form as that user.

**Expected:** the login succeeds and the user lands with the mapped role.

**Also expected:** a user belonging to the *other* tenant cannot be found by this
service account at all. Grafana's service account is a real directory identity, so
its tenant scope bounds who it can authenticate.

## Step 8 — Group membership, size limits, and bind rate limiting

In versions after NuGet `0.4.1326`, only failed binds count toward `MaxBindAttemptsPerAccount` (10 per minute by default). If you mistyped
the password of `ada` that often in the earlier steps, these checks answer `Invalid credentials (49)`
with the right one too: wait a minute and rerun them.

Verify `member` on the group entry and reverse `memberOf` on the user entry
(`MemberOfEnabled = true` is required for `memberOf`, and `memberOf` applies to
many-to-many relationships):

```bash
LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldaps://localhost:636 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "ou=groups,dc=example,dc=com" "(cn=admins)" cn member

LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldaps://localhost:636 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "ou=people,dc=example,dc=com" "(uid=ada)" uid memberOf
```

**Expected:** the first command returns `cn=admins,ou=groups,dc=example,dc=com`
with `member: uid=ada,ou=people,dc=example,dc=com` (and no foreign-tenant member
DN); the second returns `uid=ada,ou=people,dc=example,dc=com` with
`memberOf: cn=admins,ou=groups,dc=example,dc=com`.

Next, verify size-limit reporting by passing `-z 1` (client `sizeLimit`, which
narrows `MaxSearchResults`, default `1000`) against a subtree containing at least
two entries for Ada's tenant (`ada` and `admins`):

```bash
LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldaps://localhost:636 \
  -z 1 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "dc=example,dc=com" "(objectClass=*)" dn
```

**Expected:** 1 entry followed by `Size limit exceeded (4)`.

Finally, run the per-account bind rate-limit check last, because it blocks binds
for that DN for `BindRateLimitWindow` (default `1 min`). Exceed
`MaxBindAttemptsPerAccount` (default `10`), then attempt a bind with the valid
password:

```bash
for i in $(seq 1 10); do
  LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldaps://localhost:636 \
    -D "uid=ada,ou=people,dc=example,dc=com" -w "wrong-password" \
    -s base -b "" "(objectClass=*)" >/dev/null 2>&1 || true
done

LDAPTLS_CACERT=/path/to/ca.crt ldapsearch -x -H ldaps://localhost:636 \
  -D "uid=ada,ou=people,dc=example,dc=com" -w "$ADA_PASSWORD" \
  -b "ou=people,dc=example,dc=com" "(uid=ada)" uid
```

**Expected:** the valid-password bind fails with `Invalid credentials (49)` and
an empty diagnostic, indistinguishable on the wire from a wrong password. If an
`ILdapBindObserver` is registered, the server-side audit records show
`LdapBindOutcome.RateLimited`.

## What to record

For a release smoke, note for each step: ran (y/n), passed (y/n), and the client
versions (`ldapsearch -VV`, Grafana version). Record specifically:

- Step 2 refused with `13`.
- Step 5's two lookups produced byte-identical output.
- Step 3's output contained no hash-like attribute.

Report every failure, and do not relax the client (`TLS_REQCERT never`, dropping
`-ZZ`) to make a step pass.

## Troubleshooting

- **`Can't contact LDAP server (-1)` on 636 but 389 works.** The LDAPS listener did
  not bind. `LdapsPort` requires a certificate; without one, registration aborts —
  check the startup log rather than the client.
- **`Confidentiality required (13)` when you expected success.** The connection is
  not confidential. `-Z` allows a silent fallback; use `-ZZ`, or `ldaps://`.
- **`Server is unavailable (52)` from StartTLS.** No certificate is configured, so
  the listener is cleartext-only and says so rather than pretending to upgrade.
- **`Operations error (1)` from StartTLS.** It was sent out of order — after a bind,
  or on a connection that is already TLS. StartTLS belongs before the bind.
- **`Invalid credentials (49)` for a password you are sure of.** Check for a tripped
  rate limit: `MaxBindAttemptsPerAccount` defaults to 10 per minute, and a
  rate-limited attempt is deliberately indistinguishable from a wrong password on
  the wire. Your `ILdapBindObserver` audit records distinguish them server-side.
- **`Insufficient access rights (50)` after a successful bind.** The session is
  anonymous and reached for data, the session carries no projected identity, or
  the pipeline raised a tenant or policy access denial. Check the claims your
  `ILdapCredentialStore` puts on the principal and the table's policy rules.
- **`No such object (32)` for a DN you can see in the database.** The base DN is
  malformed, outside `ldap-base-dn`, does not match any table's
  `ldap-dn-template`, or targets a table the bound identity's read policy denies.
  All four answer identically by design — check the mapping and table read policy
  first.
- **A search returns zero entries with `success`.** Either the row is outside the
  bound identity's tenant or row-scope policy (which answers identically to a
  nonexistent RDN in the same container), or the filter uses `extensibleMatch`,
  which is unsupported and matches nothing rather than everything.
- **`Size limit exceeded (4)`.** The server ceiling (`MaxSearchResults`, default
  1000) was reached. The entries returned are real; the set is partial. Page instead.
- **`Admin limit exceeded (11)`.** A group has more members than
  `MaxMembersPerEntry` (default 1000), the search's `member`/`memberOf` values add
  up to more than `MaxMembershipValuesPerSearch` (default 10000), or a membership
  read hit the model's `max-query-rows` ceiling. The search is refused rather than
  returning a truncated member list. Narrow the filter or page with a smaller size.

## See also

- [LDAP endpoint guide](/BifrostQL/guides/ldap/) — the full operator guide.
- [pgwire BI-Tool Smoke Runbook](/BifrostQL/guides/pgwire-bi-smoke/) — the sibling manual smoke.
- [RESP (Redis) Smoke Runbook](/BifrostQL/guides/resp-smoke/) — the same shape for the Redis front door.
