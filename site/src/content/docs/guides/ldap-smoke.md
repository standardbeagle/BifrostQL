---
title: "Test the LDAP Endpoint with ldapsearch and Grafana"
description: "Verify a live BifrostQL LDAP endpoint with ldapsearch and Grafana: StartTLS, LDAPS, cleartext refusal, paging, groups, rate limits, and isolation."
---

You wired up a BifrostQL [LDAP endpoint](/BifrostQL/guides/ldap/). Before you point Grafana or an internal tool at it, you want proof from real LDAP clients. Will they trust your certificate, and will the server refuse passwords over an unencrypted connection and keep tenants apart?

Let's walk through eight live checks, each with its command and the exact answer to look for. To follow along from scratch, start with [Set up the test host](#set-up-the-test-host).

Already have a live endpoint? Jump to [Shell variables and helper](#shell-variables-and-helper) and swap in your own names. These checks expect the sample's logins, two tenants, and 122 people in tenant 1 (plus the `admins` group), so compare the meaning rather than the counts. Step 8 blocks the login it uses from your test address for a minute (other addresses can still sign in), so pick a test login you don't mind waiting on.

## Prerequisites

For the checks:

- `ldapsearch` and `ldapwhoami` (`apt-get install ldap-utils` on Debian/Ubuntu).
- Bash 4 or newer, for the `ask` helper; macOS ships an older Bash and wasn't tested.
- Your CA certificate. Don't set `LDAPTLS_REQCERT=never`, because it hides certificate errors.

For the sample test host:

- The .NET 10 SDK and OpenSSL, to build the host and generate certificates.
- SQL Server 2022 or newer (for `GENERATE_SERIES`), with an empty `ldap_smoke` database.
- Grafana, for Step 7 only.

One quirk is worth knowing up front: use `127.0.0.1` everywhere and put `IP:127.0.0.1` in your certificate's Subject Alternative Name. OpenLDAP's `libldap` checks `localhost` against the machine name instead. When it trips over that, StartTLS fails with `Connect error (-11)` and LDAPS fails with `Can't contact LDAP server (-1)`, both reporting `TLS: hostname does not match name in peer certificate`.

## Set up the test host

Let's build a small test host so we have a clean directory to poke at. Create the project and add both packages:

```bash
dotnet new web -n LdapSmoke
cd LdapSmoke
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.SqlServer
```

BifrostQL ships no default `ILdapCredentialStore` or `ILdapPasswordHasher`, so binds fail closed until you register both ([Authentication and identity mapping](/BifrostQL/guides/ldap/#authentication-and-identity-mapping)). That means our database needs real password hashes before anyone can sign in.

Save the helper below as `../hash/hash.cs` in a folder of its own beside `LdapSmoke`. Keeping it outside the project folder stops `dotnet run` from starting the web project instead. Run `(cd ../hash && dotnet run hash.cs)` once for each of the three people with a password: `ada`, `bob`, and `grafana`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
using Microsoft.AspNetCore.Identity;

Console.Error.Write("Password: ");
Console.WriteLine(new PasswordHasher<string>().HashPassword("", Console.ReadLine()!));
```

Now let's create `users`, `groups`, and `user_groups` in `ldap_smoke` for two tenants, which are isolated customer slices in one database. Tenant 1 gets `ada` (who belongs to the group `admins`), a `grafana` login for Grafana, and 120 more people for the paging test. Tenant 2 gets only `bob`:

```sql
CREATE TABLE users (
    id            INT PRIMARY KEY,
    tenant_id     INT NOT NULL,
    username      VARCHAR(100) NOT NULL UNIQUE,
    full_name     VARCHAR(200) NOT NULL,
    email         VARCHAR(200) NOT NULL,
    password_hash VARCHAR(255) NOT NULL
);
CREATE TABLE groups (
    id          INT PRIMARY KEY,
    tenant_id   INT NOT NULL,
    name        VARCHAR(100) NOT NULL,
    description VARCHAR(255)
);
CREATE TABLE user_groups (
    id        INT PRIMARY KEY,
    tenant_id INT NOT NULL,
    group_id  INT NOT NULL REFERENCES groups(id),
    user_id   INT NOT NULL REFERENCES users(id)
);

-- Replace each placeholder with output from `(cd ../hash && dotnet run hash.cs)`.
INSERT INTO users (id, tenant_id, username, full_name, email, password_hash) VALUES
    (1, 1, 'ada',     'Ada Lovelace',    'ada@example.com',     '<hash-for-ADA_PASSWORD>'),
    (2, 2, 'bob',     'Bob Builder',     'bob@example.com',     '<hash-for-BOB_PASSWORD>'),
    (3, 1, 'grafana', 'Grafana Service', 'grafana@example.com', '<hash-for-GRAFANA_PASSWORD>');
INSERT INTO users (id, tenant_id, username, full_name, email, password_hash)
SELECT 100 + value, 1, CONCAT('user', value), CONCAT('Test User ', value), CONCAT('user', value, '@example.com'), 'none'
FROM GENERATE_SERIES(1, 120);
INSERT INTO groups (id, tenant_id, name, description) VALUES (1, 1, 'admins', 'Tenant 1 administrators');
INSERT INTO user_groups (id, tenant_id, group_id, user_id) VALUES (1, 1, 1, 1);
```

Next we need a local CA and server certificate that OpenLDAP and Grafana will trust. Type these commands in the shell where you'll start the host so `LDAP_PFX_PASSWORD` stays set:

```bash
export LDAP_PFX_PASSWORD="$(openssl rand -hex 16)"
openssl req -x509 -newkey rsa:2048 -nodes -days 30 -keyout ca.key -out ca.crt -subj "/CN=Shop test CA"
openssl req -newkey rsa:2048 -nodes -keyout ldap.key -out ldap.csr -subj "/CN=shop-ldap"
openssl x509 -req -in ldap.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 30 -out ldap.crt \
  -extfile <(printf "subjectAltName=IP:127.0.0.1")
openssl pkcs12 -export -out ldap.pfx -inkey ldap.key -in ldap.crt -certfile ca.crt -passout env:LDAP_PFX_PASSWORD
```

Now tell BifrostQL how those tables map into the directory and which ports to open ([Mapping tables into the directory](/BifrostQL/guides/ldap/#mapping-tables-into-the-directory)). Put the settings below in `appsettings.json`, and swap your own server and password into the placeholder connection string:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=ldap_smoke;User Id=sa;Password=xxx;TrustServerCertificate=True"
  },
  "BifrostQL": {
    "Metadata": [
      ":root { ldap-base-dn: dc=example,dc=com }",
      "dbo.users { tenant-filter: tenant_id; policy-actions: read; policy-read-deny: password_hash; ldap-object-class: inetOrgPerson; ldap-dn-template: uid={username},ou=people; ldap-attributes: uid=username,cn=full_name,mail=email; ldap-credential: password_hash }",
      "dbo.groups { tenant-filter: tenant_id; ldap-object-class: groupOfNames; ldap-dn-template: cn={name},ou=groups; ldap-attributes: cn=name,description=description; many-to-many: users:user_groups; ldap-member: users }",
      "dbo.user_groups { tenant-filter: tenant_id }"
    ]
  },
  "LdapPort": 1389,
  "LdapsPort": 1636,
  "Certificate": {
    "Path": "ldap.pfx"
  }
}
```

Watch the server log when you start up. If a metadata rule is invalid, the host still starts, GraphQL answers HTTP 200 with a configuration error in place of data, and the server log names the table, the key, and the reason.

Next, wire up the host by replacing `Program.cs` and adding `UserSignIn.cs`. `BindAddress` defaults to loopback, and you'll want `AnonymousBindEnabled` kept `false` in production unless you need anonymous discovery:

```csharp
// Program.cs
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Ldap;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddBifrostQL(o => o.BindStandardConfig(config));
builder.Services.AddBifrostLdap(o =>
{
    o.Port = config.GetValue<int>("LdapPort");
    o.LdapsPort = config.GetValue<int>("LdapsPort");
    o.TlsCertificatePath = config["Certificate:Path"];
    o.TlsCertificatePassword = config["Certificate:Password"];
    o.AnonymousBindEnabled = true; // step 1 looks at what a stranger sees
    o.MemberOfEnabled = true;      // steps 7 and 8 read groups from memberOf
});
builder.Services.AddSingleton<ILdapCredentialStore, UserCredentialStore>();
builder.Services.AddSingleton<ILdapPasswordHasher, UserPasswordHasher>();

var app = builder.Build();
app.UseBifrostQL();
app.Run();
```

```csharp
// UserSignIn.cs
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Ldap;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;

public sealed class UserCredentialStore(IConfiguration config) : ILdapCredentialStore
{
    static readonly Regex Person = new("^uid=([a-z0-9]+),ou=people,dc=example,dc=com$", RegexOptions.IgnoreCase);

    public async Task<LdapCredentialRecord?> FindAsync(string dn, CancellationToken ct)
    {
        await using var db = new SqlConnection(config.GetConnectionString("bifrost"));
        await db.OpenAsync(ct);
        await using var find = new SqlCommand(
            "SELECT id, tenant_id, password_hash FROM users WHERE username = @name", db);
        find.Parameters.AddWithValue("@name", Person.Match(dn).Groups[1].Value);
        await using var row = await find.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        var user = new ClaimsIdentity(
        [
            new(ClaimTypes.NameIdentifier, $"{row.GetInt32(0)}"),
            new(LocalAuthClaims.Tenant, $"{row.GetInt32(1)}"), // what tenant-filter compares with tenant_id
        ], "ldap");
        return new(row.GetString(2), new ClaimsPrincipal(user), Enabled: true);
    }
}

public sealed class UserPasswordHasher : ILdapPasswordHasher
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

Start the server from inside the `LdapSmoke` folder, because `ldap.pfx` is found relative to that folder:

```bash
Certificate__Password="$LDAP_PFX_PASSWORD" dotnet run
```

## Shell variables and helper

Leave the host running and open a second terminal in `LdapSmoke`. To save typing the same `ldapsearch` flags on every check, let's export these variables and define an `ask` helper. It searches over LDAPS as the login you name and reads the password from that login's environment variable.

Testing an endpoint on standard ports? Set `LDAP_PORT=389` and `LDAPS_PORT=636` instead. Our sample uses higher ports because unprivileged Linux processes can't bind below `1024`.

```bash
export LDAP_PORT=1389
export LDAPS_PORT=1636
export LDAPTLS_CACERT="$PWD/ca.crt"
export ADA_PASSWORD="<ada-password>"
export BOB_PASSWORD="<bob-password>"
export GRAFANA_PASSWORD="<grafana-password>"

# ask <login> <ldapsearch arguments>: a search over LDAPS with the login's password from the environment
ask() {
  local login=$1 password="${1^^}_PASSWORD"; shift
  ldapsearch -x -LLL -H "ldaps://127.0.0.1:$LDAPS_PORT" \
    -D "uid=$login,ou=people,dc=example,dc=com" -y <(printf %s "${!password}") "$@"
}
```

## Step 1: Check anonymous discovery and its ceiling

First, let's see what a stranger can read without signing in. Anonymous callers should see only the RootDSE (the root discovery entry) and a bare subschema (the directory's schema entry). This check needs `AnonymousBindEnabled = true`, because the default `false` answers `Invalid credentials (49)`.

Ask for the RootDSE first:

```bash
ldapsearch -x -LLL -H "ldap://127.0.0.1:$LDAP_PORT" -s base -b "" "(objectClass=*)"
```

Expect the RootDSE advertising your base DN (distinguished name):

```text
dn:
objectClass: top
namingContexts: dc=example,dc=com
supportedLDAPVersion: 3
subschemaSubentry: cn=subschema
vendorName: BifrostQL
```

That tells LDAP clients where the directory tree begins. Now read `cn=subschema`:

```bash
ldapsearch -x -LLL -H "ldap://127.0.0.1:$LDAP_PORT" -s base -b "cn=subschema" "(objectClass=*)"
```

You should see a bare skeleton with no `objectClasses` or `attributeTypes`:

```text
dn: cn=subschema
objectClass: top
objectClass: subschema
```

So discovery works. Now what happens if that same anonymous caller tries to read `ou=people`?

```bash
ldapsearch -x -LLL -H "ldap://127.0.0.1:$LDAP_PORT" -b "ou=people,dc=example,dc=com" "(objectClass=*)"
```

Expect `Insufficient access (50)` and `Additional information: anonymous access is limited to the RootDSE and the subschema`.

**If it differs:**

- **`Invalid credentials (49)` on the first search:** Anonymous binds are off. If you keep anonymous access off on purpose, that's the right answer and you can skip this step; only the sample turns it on. To run it on the sample, set `AnonymousBindEnabled = true` and restart the host.
- **Entries returned from `ou=people`:** The anonymous ceiling broke. Stop the run and report it.

## Step 2: Confirm the cleartext gate

Next, let's make sure nobody can sign in over plain LDAP. BifrostQL refuses a credentialed bind on an open connection before checking any password.

Because the client still sends the password on the wire first, pass a made-up one:

```bash
ldapsearch -x -LLL -H "ldap://127.0.0.1:$LDAP_PORT" \
  -D "uid=ada,ou=people,dc=example,dc=com" -w not-the-real-one \
  -b "dc=example,dc=com" "(uid=ada)"
```

You should get `Confidentiality required (13)` and no entries:

```text
ldap_bind: Confidentiality required (13)
	additional info: a credentialed bind requires a confidential transport (LDAPS or StartTLS)
```

**If it differs:**

- **`Invalid credentials (49)` or the bind succeeds:** The password was checked over an open connection. Turn off development-only `AllowInsecureSimpleBind` and restart.

## Step 3: Bind over StartTLS and check for hashes

Plain LDAP rejected our bind. Now let's upgrade that same `$LDAP_PORT` connection with StartTLS, which wraps the connection in TLS before binding so passwords stay encrypted on the standard port. Pass `-ZZ`, because `-Z` can fall back to cleartext:

```bash
ldapsearch -x -LLL -ZZ -H "ldap://127.0.0.1:$LDAP_PORT" \
  -D "uid=ada,ou=people,dc=example,dc=com" -y <(printf %s "$ADA_PASSWORD") \
  -b "ou=people,dc=example,dc=com" "(uid=ada)"
```

You should get `ada`'s entry, complete with `memberOf`:

```text
dn: uid=ada,ou=people,dc=example,dc=com
objectClass: inetOrgPerson
uid: ada
cn: Ada Lovelace
mail: ada@example.com
memberOf: cn=admins,ou=groups,dc=example,dc=com
```

StartTLS worked and `libldap` trusted our certificate. Now let's check that `policy-read-deny` really keeps password hashes out of responses. A normal search doesn't ask for them, so let's ask for everything, by name too.

Run a second search over LDAPS through `ask` for `*`, `+`, `userPassword`, and `password_hash`, verify `all.txt` holds `ada`, and count any hash matches:

```bash
ask ada -b "dc=example,dc=com" "(uid=ada)" "*" "+" userPassword password_hash | tee all.txt
grep -c '^dn:' all.txt
grep -ciE 'password|AQAAAA|QVFBQUF' all.txt
```

Expect `ada` with no credential fields, `1` from `dn:`, and `0` from the hash check. That second `grep` exits `1` on zero matches, which is the good result here (add `\$2[aby]\$` or `argon2` if you use those hashers).

**If it differs:**

- **`Server is unavailable (52)`:** No certificate is loaded. Check `TlsCertificatePath` and `Certificate__Password`, then restart.
- **`Operations error (1)`:** StartTLS arrived after a bind or on TLS. Send `-ZZ` on `ldap://`.
- **`Confidentiality required (13)`:** The connection stayed cleartext. Pass `-ZZ` instead of `-Z`.
- **`Connect error (-11)`:** The certificate doesn't name the address you connect to, or you used `localhost`. Regenerate it with `IP:127.0.0.1` for the sample, and connect to the matching address instead of `localhost`.
- **`0` from `dn:` or nonzero hash matches:** Either the search failed leaving `all.txt` empty, or a hash leaked. Fix the search error first; stop if a hash leaked.

## Step 4: Bind over LDAPS and test an unsupported operation

StartTLS handles upgrades on `$LDAP_PORT`, while LDAPS wraps `$LDAPS_PORT` in TLS from byte one. Let's run a search through `ask` and confirm `ada` comes back cleanly:

```bash
ask ada -b "ou=people,dc=example,dc=com" "(uid=ada)" uid cn mail
```

Expect `ada`'s entry with the three requested attributes:

```text
dn: uid=ada,ou=people,dc=example,dc=com
uid: ada
cn: Ada Lovelace
mail: ada@example.com
```

Searches work over LDAPS. What happens when a client sends an extended operation BifrostQL doesn't support? Let's run `ldapwhoami` to confirm it fails cleanly instead of hanging:

```bash
ldapwhoami -x -H "ldaps://127.0.0.1:$LDAPS_PORT" \
  -D "uid=ada,ou=people,dc=example,dc=com" -y <(printf %s "$ADA_PASSWORD")
```

Expect `Server is unwilling to perform (53)` and `additional info: extended operation is not supported`.

**If it differs:**

- **`Can't contact LDAP server (-1)`:** Either LDAPS didn't bind or `libldap` rejected the certificate. Check `$LDAPS_PORT`, the startup log since a missing certificate aborts `LdapsPort` registration, and `IP:127.0.0.1` in the certificate.

## Step 5: Verify tenant isolation across two logins

Both encrypted transports work, so let's test the boundary between tenants. Search the tree as `bob` and then as `ada`, skipping the `user*` paging rows so you can read the output:

```bash
ask bob -b "dc=example,dc=com" "(objectClass=*)" dn
ask ada -b "dc=example,dc=com" "(!(uid=user*))" dn
```

The two lists should share no DNs. `bob` sees only `uid=bob,ou=people,dc=example,dc=com`, while `ada` sees `uid=ada` and `uid=grafana`. `ada`'s list has no groups, because a group has no `uid`, so the filter `(!(uid=user*))` doesn't match it.

Listing is only half the check. What if `ada` asks for `bob`'s DN directly? Let's compare `ada`'s lookup of `bob` against a nonexistent RDN (relative distinguished name, the leaf segment). Both answers must match so callers can't tell whether `bob` exists:

```bash
ask ada -s base -b "uid=bob,ou=people,dc=example,dc=com" "(objectClass=*)" > foreign.txt 2>&1
echo "bob exit: $?"
ask ada -s base -b "uid=nobody,ou=people,dc=example,dc=com" "(objectClass=*)" > missing.txt 2>&1
echo "nobody exit: $?"
diff -u foreign.txt missing.txt && echo "same"
wc -c foreign.txt missing.txt
```

Expect exit `0` on both, `same` from `diff`, and `0` bytes. Check exit `0` first, because identical failures also match. When both exit `0` with empty files, tenant isolation is holding.

**If it differs:**

- **Overlapping DNs, or differing files when both exit `0`:** Isolation broke. Confirm `tenant-filter` on all three tables and stop.
- **Nonzero exit on either lookup:** The search failed. Read `foreign.txt` or `missing.txt`, fix the error, and rerun.

## Step 6: Walk paged results

Remember those 120 extra people we added to tenant 1? They're here for this step. Asking for tenant 1's 122 users in pages of `50` forces two continuation cookies and three pages, so we can verify nothing drops or repeats:

```bash
ask ada -E pr=50/noprompt -b "ou=people,dc=example,dc=com" "(objectClass=*)" dn > pages.txt 2>&1
echo "exit: $?"
echo "pages: $(grep -c '^# pagedresults' pages.txt)"
echo "entries: $(grep -c '^dn:' pages.txt)"
echo "duplicates: $(grep '^dn:' pages.txt | sort | uniq -d | wc -l)"
grep '^# pagedresults' pages.txt | cut -c1-45
```

Expect `exit: 0`, `pages: 3`, `entries: 122`, and `duplicates: 0`, along with two non-empty cookies and a final empty `# pagedresults: cookie=`. That empty cookie at the end tells the client there are no more pages.

**If it differs:**

- **Another number of entries:** The sample rows aren't all there, or the login can't read them. Check the insert of the 120 people.
- **`Critical extension is unavailable (12)` mid-walk:** The answering server couldn't read the cookie after a restart or behind a load balancer. Share `PagedResultsCookieSecret` across instances; when unset, BifrostQL logs a startup warning and uses a random per-process secret.

## Step 7: Log in and map roles from Grafana

Command-line checks are green, so let's test a real application. If you aren't running Grafana, you can skip ahead to Step 8.

Follow [Grafana](/BifrostQL/guides/ldap/#grafana) and copy `ca.crt` to `/etc/grafana/bifrost-ca.crt`. Set `GRAFANA_LDAP_BIND_PASSWORD` to `$GRAFANA_PASSWORD` in the Grafana service's own environment. Run Grafana on the host's machine and network, because `127.0.0.1` inside a container is the container.

Put these values in `/etc/grafana/ldap.toml`. Keep `member_of = "memberOf"` in there: `MemberOfEnabled = true` alone maps `ada` to `Viewer`:

```toml
[[servers]]
host = "127.0.0.1"
port = 1636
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
member_of = "memberOf"

[[servers.group_mappings]]
group_dn = "cn=admins,ou=groups,dc=example,dc=com"
org_role = "Admin"

[[servers.group_mappings]]
group_dn = "*"
org_role = "Viewer"
```

Turn on LDAP sign-in in `grafana.ini` under `[auth.ldap]` with `enabled = true` and `config_file = /etc/grafana/ldap.toml`, then restart Grafana.

Before opening a browser, let's check what Grafana's admin API sees. Export `GRAFANA_ADMIN_PASSWORD` (Grafana's admin password) and call all three routes:

```bash
export GRAFANA_ADMIN_PASSWORD="<grafana-admin-password>"

curl -sS -w "\nHTTP %{http_code}\n" -u "admin:$GRAFANA_ADMIN_PASSWORD" \
  http://127.0.0.1:3000/api/admin/ldap/status
curl -sS -w "\nHTTP %{http_code}\n" -u "admin:$GRAFANA_ADMIN_PASSWORD" \
  http://127.0.0.1:3000/api/admin/ldap/ada
curl -sS -w "\nHTTP %{http_code}\n" -u "admin:$GRAFANA_ADMIN_PASSWORD" \
  http://127.0.0.1:3000/api/admin/ldap/bob
```

Expect `/status` to return `200` with `"available":true` on `127.0.0.1` and `$LDAPS_PORT`. `/ada` should return `200` with `cn`, `mail`, and `Admin` via `cn=admins`, and `/bob` should return `404` with `No user was found in the LDAP server(s) with that username`.

Now sign in as both at `http://127.0.0.1:3000/login`. `ada` gets `Admin`, and `bob` gets `401` (`Invalid username or password`). Why can't `bob` sign in? Grafana looks people up with its own login, and that login belongs to tenant 1, so it can't find `bob`.

**If it differs:**

- **`"available": false`:** Grafana can't reach `$LDAPS_PORT` or trust `ca.crt`. Check Grafana's network, `port`, and `/etc/grafana/bifrost-ca.crt`.
- **Every sign-in fails:** A likely cause is a wrong `GRAFANA_LDAP_BIND_PASSWORD` service password in Grafana's environment, and ten failures a minute block the `grafana` login for that minute. Fix it and restart Grafana.
- **`ada` gets `Viewer`:** Check `member_of = "memberOf"` in `ldap.toml` and `MemberOfEnabled = true` in `Program.cs`.

## Step 8: Check groups, size limits, and bind rate limiting

First, check `member` on the group and reverse `memberOf` on the person (`MemberOfEnabled = true` turns on `memberOf` for many-to-many tables):

```bash
ask ada -b "ou=groups,dc=example,dc=com" "(cn=admins)" cn member
ask ada -b "ou=people,dc=example,dc=com" "(uid=ada)" uid memberOf
```

Expect `cn=admins` with `member: uid=ada,ou=people,dc=example,dc=com` and no foreign DN, plus `uid=ada` with `memberOf: cn=admins,ou=groups,dc=example,dc=com`.

Next, let's test size limits by passing `-z 1`, well below `MaxSearchResults` (default `1000`):

```bash
ask ada -z 1 -b "dc=example,dc=com" "(objectClass=*)" dn
```

Expect `dn: cn=admins,ou=groups,dc=example,dc=com` and `Size limit exceeded (4)`. The returned entries are real and partial; page when you need more.

We kept rate limiting for last because it locks `ada` out from your address for a minute (other addresses can still sign in). In versions after NuGet `0.4.1326`, sign-ins that succeed don't count (up to `0.4.1326`, they count too); the refusal in Step 2 doesn't count either, because it happens before the password is checked.

Send ten wrong passwords for `ada` to hit `MaxBindAttemptsPerAccount` (default `10` per 1-minute `BindRateLimitWindow`), then send the real password right after:

```bash
for i in $(seq 1 10); do
  ldapsearch -x -H "ldaps://127.0.0.1:$LDAPS_PORT" \
    -D "uid=ada,ou=people,dc=example,dc=com" -w wrong \
    -s base -b "" >/dev/null 2>&1 || true
done
ask ada -b "dc=example,dc=com" "(uid=ada)" uid
```

Even with the real password, expect `ldap_bind: Invalid credentials (49)` with an empty diagnostic, identical to a wrong password. Case changes won't slip past it either: the limit counts `UID=ADA,ou=people,...` as the same login. Wait a minute, rerun that `ask` command, and confirm `uid: ada` comes back with exit `0`.

<details>
<summary>Other bind rate limits</summary>

Two broader limits also count failures per `BindRateLimitWindow` (default `1 min`): `MaxBindAttemptsPerSource` allows `100` from one address across accounts, and `MaxBindAttemptsPerAccountAcrossSources` (new in versions after NuGet `0.4.1326`) allows `100` for one DN across addresses.

An address that signed in to that same account in the last 24 hours isn't stopped by the limit across addresses. BifrostQL remembers up to 1,000 such addresses per account, in memory, until the host restarts. Clients behind a proxy or NAT share one source address.

</details>

**If it differs:**

- **The 11th bind succeeds:** Fewer than ten failures hit `ada` from one address inside `BindRateLimitWindow`. Rerun the loop and `ask` together.
- **Unexpected `Invalid credentials (49)`:** A rate limit may be active. Register `ILdapBindObserver` to spot `LdapBindOutcome.RateLimited` server-side.

## What to record

If you're keeping a run log, record each step's pass/fail result plus the versions from `ldapsearch -VV` and Grafana. Confirm that Step 2 returned `13`, Step 3 found `1` entry and `0` hash matches, and Step 5 exited `0` with identical output.

Report failures instead of dropping `-ZZ`, and don't set `LDAPTLS_REQCERT=never`, because it hides certificate errors.

## Other search errors and limits

BifrostQL's own tests verify these errors, though this live run doesn't trigger all of them:

| Result | Cause and fix |
| --- | --- |
| `Insufficient access (50)` | The session is anonymous and requested data, the account carries no identity claims, a filter hit a read-denied attribute, or a policy denied access. Check `ILdapCredentialStore` claims and policies. |
| `No such object (32)` | The base DN is malformed, outside `ldap-base-dn`, unmatched by `ldap-dn-template`, or denied by read policy. All four return `32` by design; check mappings and policies. |
| `Success (0)` with zero entries | The row sits outside the caller's tenant or row-scope policy, or the filter uses unsupported `extensibleMatch`, which matches nothing. |
| `Admin limit exceeded (11)` | A group exceeds `MaxMembersPerEntry` (default `1000`), values exceed `MaxMembershipValuesPerSearch` at 10,000, or a read hit `max-query-rows`. BifrostQL refuses instead of truncating; narrow the filter or page smaller. |

## Related

- [LDAP endpoint guide](/BifrostQL/guides/ldap/): Server options, credential stores, table mappings, and Grafana setup live here.
- [pgwire BI-Tool Smoke Runbook](/BifrostQL/guides/pgwire-bi-smoke/): This runbook checks the PostgreSQL wire front door.
- [RESP (Redis) Smoke Runbook](/BifrostQL/guides/resp-smoke/): This runbook checks the Redis front door.
