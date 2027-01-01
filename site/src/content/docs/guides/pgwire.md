---
title: "PostgreSQL Wire Protocol (pgwire) Endpoint"
description: "Point psql, JDBC, Grafana, or Metabase at BifrostQL as a read-only PostgreSQL server: setup, SCRAM login mapping, the supported SELECT subset, and errors."
---

BifrostQL can answer the PostgreSQL frontend/backend protocol on a TCP port, so any
tool that speaks postgres — `psql`, a JDBC/`libpq` client, Grafana's postgres
datasource, Metabase's postgres driver — can **read** your tables as though
BifrostQL were a postgres server. It is a
[protocol adapter](/BifrostQL/concepts/protocol-adapters/): the wire is postgres,
but every read still executes through the same transformer pipeline as GraphQL, so
tenant isolation, soft-delete, and policy read guards are enforced on the wire.

This is a read-only front door. It is not a general PostgreSQL server: it accepts a
supported subset of `SELECT` and rejects everything outside it with a SQLSTATE error
that names the unsupported feature.

> Already have a running endpoint and want to validate a real BI tool end to end?
> Jump to the [pgwire BI-Tool Smoke Runbook](/BifrostQL/guides/pgwire-bi-smoke/).

## Enabling the front door

Register the adapter with `AddBifrostPgwire`. Two settings are required and checked
fail-fast at startup, so the port does not start without an identity source or a TLS
certificate:

- an `IPgCredentialStore` — the identity source pg logins authenticate against;
- `PgWireOptions.ServerCertificate` — the cert presented on `SSLRequest`.

```csharp
builder.Services.AddBifrostPgwire(o =>
{
    o.Port = 5432;                                 // default 5432 (the postgres port)
    o.AuthMethod = PgAuthMethod.ScramSha256;       // default; the secret never crosses the wire
    o.MaxConnections = 100;                        // default; N+1th refused with 53300
    o.Endpoint = "/graphql";                       // which BifrostQL endpoint to read; null = the only one
    o.ServerCertificate = LoadServerCertificate(); // REQUIRED — no cert, no start
});

// REQUIRED — the identity source; there is no default registration.
builder.Services.AddSingleton<IPgCredentialStore, MyCredentialStore>();
```

By default, `BindAddress` is `IPAddress.Loopback` (`127.0.0.1`), so only local clients
can reach the port. Set `o.BindAddress = IPAddress.Any;` (or a specific interface
address) to accept remote clients such as Grafana or Metabase running on another host
or inside Docker. Your hosting URLs (`UseUrls`, `ASPNETCORE_URLS`, `--urls`) continue to bind alongside it. See [Authentication and identity mapping](#authentication-and-identity-mapping)
for a complete `MyCredentialStore` and `LoadServerCertificate` implementation.

`PgWireOptions` (`ScramIterations`, `ScramSaltLength`, `DecoySaltSecret` and `MaxAuthAttemptsPerAccountAcrossSources` are in
versions after NuGet `0.4.1326`, and the other two `MaxAuthAttempts…` limits count as described here from there on):

| Option | Type | Default | Meaning |
|--------|------|---------|---------|
| `Port` | `int` | `5432` | TCP port the front door listens on. |
| `BindAddress` | `IPAddress` | `IPAddress.Loopback` (`127.0.0.1`) | IP address the listener binds to. Reachable only from the host until widened; set `IPAddress.Any` or a specific interface to accept remote clients. |
| `AuthMethod` | `PgAuthMethod` | `ScramSha256` | Authentication challenge. `PgAuthMethod` has two values: `ScramSha256` (secret never sent on the wire) and `Cleartext` (password sent over the TLS-wrapped socket). |
| `AllowCleartextPasswordWithoutTls` | `bool` | `false` | Development-only override that permits `PgAuthMethod.Cleartext` over a non-TLS connection. Logs a startup warning when enabled. Ignored unless `AuthMethod` is `Cleartext`. |
| `MaxConnections` | `int` | `100` | Concurrent admitted connections (reserved at accept, before TLS and auth); the next is refused with `53300 too_many_connections`. Must be at least `1`. |
| `ServerCertificate` | `X509Certificate2?` | *(none — required)* | Cert presented on `SSLRequest`. The port refuses to start without it. |
| `HandshakeTimeout` | `TimeSpan` | `30s` | Pre-auth deadline from accept to `ReadyForQuery`; a silent or slow peer is cut off. |
| `WriteTimeout` | `TimeSpan` | `60s` | Deadline for each write once the session is authenticated. Reads may wait forever (an idle pooled connection is normal), but a client that stops reading its results is disconnected when a write stalls this long, and its connection slot is released. Must be positive. |
| `MaxPreparedStatements` | `int` | `200` | Named prepared statements one session may hold. Over the cap, `Parse` returns `54000 program_limit_exceeded` and the session survives. The unnamed statement is exempt. |
| `MaxPortals` | `int` | `200` | Named portals one session may hold. Over the cap, `Bind` returns `54000 program_limit_exceeded` and the session survives. The unnamed portal is exempt. |
| `MaxSessionStatementBytes` | `long` | `8 MiB` (`8388608`) | Total bytes a session's named prepared statements hold: each statement's SQL text, its cached parse and its parameter-type OIDs, estimated conservatively (a long `IN` list costs far more than its text). A `Parse` that would cross it gets `54000`. The unnamed statement is exempt. Must be positive. |
| `MaxSessionPortalBytes` | `long` | `32 MiB` (`33554432`) | Total bytes open portals may hold: each portal's received `Bind` parameter bytes and what the statement it was bound from holds, the translated plan a portal keeps once it is described or executed, the rows a catalog-query portal keeps, and the result rows suspended portals (row-limited `Execute`) keep for resume. Portals close at `Sync` or `Close('P')`. A `Bind` that would cross it gets `54000`, and so does a `Describe` or `Execute` whose plan, catalog rows or suspension would cross it, before any row is sent. Must be positive. |
| `ScramIterations` | `int` | `4096` | PBKDF2 iteration count of every verifier in the credential store. A login whose verifier has another is refused with `28P01`, and the log names it. |
| `ScramSaltLength` | `int` | `16` | Salt length, in bytes, of every verifier in the credential store, from 1 to 1024. A login that differs is refused the same way. |
| `DecoySaltSecret` | `string?` | `null` | Secret the SCRAM salt for an unknown login name is derived from. Set the same long random value on every instance, and the salt stays the same across instances and restarts. Unset, each instance makes a random key at start and logs a warning. |
| `MaxAuthAttemptsPerSource` | `int` | `100` | Failed authentication attempts (SCRAM or cleartext) admitted from one client IP per `AuthRateLimitWindow`, over all login names. Over the limit, the refusal is issued before any credential lookup or PBKDF2 work, with the same `28P01 invalid_password` shape as a wrong password. Must be at least `1`. |
| `MaxAuthAttemptsPerAccount` | `int` | `10` | Failed authentication attempts admitted from one client IP to one login name per `AuthRateLimitWindow`. Must be at least `1`. |
| `MaxAuthAttemptsPerAccountAcrossSources` | `int` | `100` | Failed authentication attempts admitted to one login name per `AuthRateLimitWindow`, from all addresses together. An address that signed in to the login in the last 24 hours is not refused by it. Must be at least `1`. |
| `AuthRateLimitWindow` | `TimeSpan` | `1m` | Fixed window for the three authentication limits. Must be positive. |
| `Endpoint` | `string?` | `null` | Registered BifrostQL endpoint path to read against; `null` selects the single endpoint. Unset with several endpoints registered, or a path none is registered under, refuses to start. |

## Authentication and identity mapping

A pg client presents a **startup username**. `IPgCredentialStore.FindAsync(username, cancellationToken)`
resolves it to a `PgLogin(Verifier, Principal)`:

- **`Verifier`** — a SCRAM-SHA-256 verifier (`PgScramVerifier`: salt, iterations,
  StoredKey, ServerKey per RFC 5802 §3) derived from the shared secret with
  `PgScramVerifier.Derive(password)`. The store never holds the plaintext secret:
  under SCRAM the server verifies the client proof against the StoredKey directly and
  the secret never crosses the wire; under `Cleartext` the supplied password is
  re-derived against the stored salt and compared in constant time
  (`PgScramVerifier.VerifyPassword`).
- **`Principal`** — the `ClaimsPrincipal` that login maps to. This is the *candidate*
  identity only: it is still projected through
  [`IBifrostAuthContextFactory`](/BifrostQL/guides/protocol-adapters/#identity-the-auth-context-factory),
  the same fail-closed seam the HTTP GraphQL and binary WebSocket gates use. A
  subject-less or unmapped-issuer principal is rejected there with `28000 invalid_authorization_specification`.

Minimal `IPgCredentialStore` and PEM certificate loader:

```csharp
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Pgwire;

static X509Certificate2 LoadServerCertificate() =>
    X509Certificate2.CreateFromPemFile("server.crt", "server.key");

public sealed class MyCredentialStore : IPgCredentialStore
{
    // Derive and persist PgScramVerifier when provisioning a login; never store plaintext passwords.
    private readonly Dictionary<string, PgLogin> _logins = new(StringComparer.Ordinal)
    {
        ["analyst_a"] = new PgLogin(
            PgScramVerifier.Derive("replace-with-strong-secret"),
            new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "user-a"),
                new Claim(LocalAuthClaims.Tenant, "tenant-a"),
            }, authenticationType: "pgwire"))),
    };

    public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken) =>
        Task.FromResult(_logins.TryGetValue(username, out var login) ? login : null);
}
```

Authentication fails closed. An unknown username resolves to `null` and authentication
fails — a store must never hand back an ambient or anonymous identity to stand in for
a failed lookup. There is no default `IPgCredentialStore` registration, so a deployment
without a credential store does not start. The tenant/policy claims on the mapped
principal are what scope every subsequent read.

An unknown username still runs the full exchange against a decoy verifier with the
same iteration count and a salt derived from the username (stable across
connections, as RFC 5802 §5.1 requires, and, in versions after NuGet `0.4.1326`, across restarts
and instances once `DecoySaltSecret` is set), so it fails at the proof step with the same
work and the same wire shape as a wrong password — no user-existence oracle by
timing, by error, or by salt change.

TLS is client-initiated per the protocol: the front door answers `SSLRequest` by
upgrading to TLS 1.2 or 1.3 with `ServerCertificate` (STARTTLS-style, not Kestrel
HTTPS). TLS is not enforced for `PgAuthMethod.ScramSha256` sessions: a client that
skips `SSLRequest` (for example `sslmode=disable`) is still authenticated with SCRAM
and served rows over the unencrypted TCP socket, so configure clients with
`sslmode=require` (or stricter) whenever queries or results cross an untrusted network.
Under `PgAuthMethod.Cleartext`, a client that skips `SSLRequest` is refused before any
credential lookup or password challenge (`08P01 protocol_violation`) unless the
development-only `AllowCleartextPasswordWithoutTls` option is set to `true`.

### Limits on failed sign-ins

This section describes versions after NuGet `0.4.1326`.

Only failed attempts count toward the three limits. A sign-in does not, and neither does an attempt the credential
store gave no answer for. A client that connects, sees the password request and hangs up counts as failed; `psql`
does this once before it prompts for a password.

An attempt in progress holds its place until it ends. Until an address has signed in to a login, that includes its
place in `MaxAuthAttemptsPerAccount`, so a connection pool that opens more than 10 connections at the same moment as
its very first has the rest refused. Open one connection first, or set the option above the pool's size. Once the
address has signed in, `MaxAuthAttemptsPerSource` alone bounds how many attempts it can have in progress. The server
remembers an address for 24 hours, in memory, so this starts again after a restart.

## The supported SQL subset

The read path accepts an **allowlist** grammar: it recognizes only the shapes below and
rejects everything else. It never rebuilds or forwards your SQL text — it parses to a
typed AST and maps that onto a programmatic `GqlObjectQuery` with every literal bound as
a parameter, so a hostile string is data, never SQL.

Table, schema, and column identifiers match case-insensitively against either database
names or GraphQL names; double-quoted identifiers are accepted and matched the same
way. When a bare table name exists in more than one readable schema, the query is
rejected with `42601` (`pgwire: relation "<name>" is ambiguous: qualify it with its schema
(e.g. schema.<name>).`), so qualify it as `schema.table`. A table in another schema
that the caller may not read is invisible and does not make a readable bare name
ambiguous.

**Accepted:**

| Feature | Detail |
|---------|--------|
| Statement | A single `SELECT` (one statement; no trailing `;` second statement). |
| Projection | `SELECT *` or an explicit column list. |
| `FROM` | One table (`schema.table` or bare `table`), optional alias. |
| `JOIN` | **One** `INNER JOIN` on a single equality (`a.x = b.y`), and only where it maps to a **forward (many-to-one), single-column FK, single-link** schema relationship. Joined columns are returned under `<joinTable>.<column>`. |
| `WHERE` | Predicates combined with `AND` / `OR` and parentheses, up to 64 levels of parenthesized nesting. |
| Operators | `=`, `<>`, `!=`, `<`, `<=`, `>`, `>=`, `LIKE`, `IN (…)`, `BETWEEN … AND …`, `IS NULL`, `IS NOT NULL`. |
| Literals | Quoted strings, numbers (incl. a leading `+`/`-` sign), `TRUE`/`FALSE`/`NULL`. |
| `ORDER BY` | One or more columns, `ASC`/`DESC`. |
| `LIMIT` / `OFFSET` | Non-negative integers. No `LIMIT` means every row, up to the server row ceiling (see [Row limit](#row-limit)). |
| Parameters | Extended-protocol `$1` through `$32767` placeholders in value positions (prepared statements). |

**Rejected** — each returns a SQLSTATE error so the client can tell an unsupported feature
from a syntax error (see [Query errors and SQLSTATE codes](#query-errors-and-sqlstate-codes)):

| Rejected | Error |
|----------|-------|
| Anything that isn't `SELECT` (INSERT/UPDATE/DELETE and other writes) | `42601 syntax_error` — `"pgwire: unsupported SQL — only SELECT statements are supported."` |
| CTEs (`WITH …`) | `42601 syntax_error` — `"pgwire: unsupported SQL — only SELECT statements are supported."` |
| Multiple statements after `;`, trailing tokens, a second `JOIN`, SQL comments | `42601 syntax_error` |
| Non-integer / negative `LIMIT`/`OFFSET`, malformed literal, bad `$N` placeholder (outside `$1`..`$32767`), `WHERE` nesting deeper than 64 | `42601 syntax_error` |
| `SELECT DISTINCT` / `ALL` | `0A000 feature_not_supported` |
| Function calls (e.g. `count(*)`, `now()`) | `0A000 feature_not_supported` |
| `IN (SELECT …)` subqueries | `0A000 feature_not_supported` |
| Other subqueries (a derived table in `FROM`, `= (SELECT …)`) | `42601 syntax_error` |
| `GROUP BY`, `HAVING` | `0A000 feature_not_supported` |
| `UNION` / `INTERSECT` / `EXCEPT` | `0A000 feature_not_supported` |
| Non-`INNER` joins, multi-condition `ON` | `0A000 feature_not_supported` |
| Composite-FK joins, one-to-many (collection) joins | `0A000 feature_not_supported` |
| Referencing a joined-table column in `WHERE`/`ORDER BY` (joined columns are readable in the `SELECT` list only) | `0A000 feature_not_supported` |

Writes are **not supported at all** — this is a read-only surface. There is no
`INSERT`/`UPDATE`/`DELETE` path; the parser rejects them with `42601 syntax_error`.

### Examples

Accepted queries. In order: a multi-predicate `WHERE` with `IN`, `BETWEEN`, `ORDER BY` and `LIMIT`; a forward (many-to-one) single-column FK `INNER JOIN`; and a `$1` placeholder, which needs the extended protocol (a JDBC or libpq prepared statement, psql `\bind`, or an Npgsql command configured as in [Npgsql (.NET)](#npgsql-net)). The block has no `--` annotations because SQL comments are rejected with `42601`:

```sql
SELECT id, status, total
FROM dbo.orders
WHERE status IN ('open', 'pending') AND total BETWEEN 100 AND 500
ORDER BY total DESC
LIMIT 25;

SELECT o.id, o.total, c.name
FROM orders o
INNER JOIN customers c ON o.customer_id = c.id
WHERE o.total >= 100
ORDER BY o.id ASC
LIMIT 10;

SELECT id, name FROM customers WHERE status = $1 LIMIT 10;
```

Joined columns are qualified in the result header with the joined table's database name
(`<joinTable>.<column>`) to avoid colliding with base columns:

```text
 id  | total  | customers.name
-----+--------+----------------
 101 | 249.50 | Acme Corp
(1 row)
```

Rejected queries return a non-fatal `ERROR` and leave the session usable:

```text
bifrost=> SELECT count(*) FROM orders;
ERROR:  pgwire: unsupported SQL — function calls are not supported ('count').

bifrost=> SELECT status FROM orders GROUP BY status;
ERROR:  pgwire: unsupported SQL — GROUP BY is not supported.

bifrost=> WITH recent AS (SELECT id FROM orders) SELECT id FROM recent;
ERROR:  pgwire: unsupported SQL — only SELECT statements are supported.
```

### Value formats (extended protocol)

Prepared statements and their parameters/results are **TEXT format only**. JDBC and
libpq use text by default. Npgsql does not: it asks for binary results and sends typed
parameters in binary, so it needs the settings in [Npgsql (.NET)](#npgsql-net). A
**BINARY** parameter or result format code in a `Bind` message is rejected with
`0A000 feature_not_supported` (binary format is not implemented). `CancelRequest` is honored, and the connection cap
returns `53300 too_many_connections`.

### Row limit

A `SELECT` without `LIMIT` means every row, as it does in PostgreSQL. The endpoint's
[`max-query-rows`](/BifrostQL/reference/configuration/) ceiling (default 10000) still
bounds every read, and pgwire never cuts a result short quietly:

- **No `LIMIT`:** you get every row while the result fits under the ceiling. A single
  statement returns at most `max-query-rows` − 1 rows, because the server fetches one
  extra row to detect a result the ceiling would cut.
- **`LIMIT n`:** you get at most `n` rows. A `LIMIT` at or above the ceiling behaves
  like no `LIMIT`.
- **Over the ceiling:** when the table has more rows than the ceiling allows, the query
  fails with `54000 program_limit_exceeded` ("result exceeds the server row limit; add
  a LIMIT clause") and sends no rows. The session stays usable. Narrow the query with
  `WHERE`, or page it with `LIMIT`/`OFFSET`.

The check runs on the whole result before the first `DataRow`, in both the simple and
the extended protocol. An extended-protocol `Execute` with a `max_rows` count pages
through a result that already passed the check; it never sees a partial one.

## Query errors and SQLSTATE codes

Query-phase errors map to one of five outcomes, and in all five cases the server keeps
the session so you can issue another query on it:

1. **Out-of-subset and validation errors** — a query outside the grammar, or a missing
   relation, column, statement, portal, or session limit, yields a curated `ERROR`
   `ErrorResponse` with the SQLSTATE and message naming the syntax or unsupported feature.
2. **Authorization denials** — a pipeline policy denial (`ACCESS_DENIED`) maps to
   `42501 insufficient_privilege` with the fixed message `permission denied.`. The
   message omits table and column identifiers so it cannot be used to enumerate denied
   schema objects, and the SQLSTATE tells drivers not to retry.
3. **Query cancellation** — a matched out-of-band `CancelRequest` aborts the in-flight
   query with `57014 query_canceled` (`canceling statement due to user request`). A
   statement the backing database cancels at its own time limit (PostgreSQL
   `statement_timeout`, a driver command timeout) also answers `57014`, with
   `canceling statement due to statement timeout`.
4. **Database errors** — a statement the backing database refused (for example, a
   column dropped in the database before a schema reload) yields `HV000 fdw_error` with
   the fixed message `the database could not run the statement.`. It is a statement
   error: the session stays usable for the next statement. A value the database could
   not read as its column's type (a malformed uuid or date) yields `22000 data_exception`
   with the fixed message `a value could not be read as its column's type.`.
5. **Internal execution faults** — any other exception deeper in the pipeline is
   sanitized to `XX000 internal_error` with the fixed message
   `internal error during query execution.`. Its real text is **never** put on the wire,
   because it could carry raw driver or database detail. The full exception is logged
   server-side; only the sanitized string crosses the wire. Npgsql treats class `XX` as
   connection-fatal and closes its side of the session on this code.

If a chart query fails with `internal error during query execution.`, check the server
logs for the underlying exception.

All SQLSTATE codes pgwire emits:

| SQLSTATE | Condition | Severity | When emitted |
|----------|-----------|----------|--------------|
| `08P01` | `protocol_violation` | `FATAL` / `ERROR` | Handshake or wire-framing violation (missing `user`, cleartext without TLS, repeat `SSLRequest`, malformed SCRAM or frame length) closes the connection; a malformed extended-protocol message (a `Bind` format-code count that matches neither 0, 1 nor the parameter count, an invalid `Describe` target, an unexpected message type) returns `ERROR` and the server keeps the session. PostgreSQL answers these the same way, and Npgsql, which never sends them, closes its side of the connection on `08P01`. |
| `22P02` | `invalid_text_representation` | `ERROR` | A `Bind` parameter's text that its declared type cannot read (`not-a-number` for an `int8`). The session stays usable. |
| `22003` | `numeric_value_out_of_range` | `ERROR` | A `Bind` parameter's number that its declared type cannot hold. The session stays usable. |
| `22000` | `data_exception` | `ERROR` | The backing database could not read a value in the statement as its column's type, such as a malformed uuid or date (`a value could not be read as its column's type.`). The value is not echoed. The session stays usable. |
| `28000` | `invalid_authorization_specification` | `FATAL` | Credentials verified, but `IBifrostAuthContextFactory` could not project an authorized identity (for example, missing subject or unmapped OIDC issuer). |
| `28P01` | `invalid_password` | `FATAL` | Unknown username, wrong password, or authentication rate limit exceeded. |
| `53300` | `too_many_connections` | `FATAL` | `MaxConnections` reached at accept. |
| `42601` | `syntax_error` | `ERROR` | Unrecognized SQL, non-`SELECT` statement, comments, multiple statements, invalid literal or `$N` placeholder, `WHERE` nesting over 64, or unknown/ambiguous relation. |
| `0A000` | `feature_not_supported` | `ERROR` | Recognized out-of-subset SQL, unemulated catalog relation or catalog join, unsupported frontend message type, or binary format code in `Bind`. |
| `42703` | `undefined_column` | `ERROR` | Unknown column or a column denied by read policy on a user table. An unknown column on an emulated catalog relation (`pg_catalog.*`, `information_schema.*`) returns `42601` instead. |
| `42501` | `insufficient_privilege` | `ERROR` | Pipeline authorization policy denial (`permission denied.`). |
| `40001` | `serialization_failure` | `ERROR` | A [schema reload](/BifrostQL/concepts/schema-generation/) overtook the statement (`The schema was reloaded while this request ran; send the request again.`). Nothing ran and the session stays usable; send the statement again. Drivers and ORMs already treat `40001` as retryable. `57P01` is not used because it tells a driver the connection is ending. |
| `26000` | `invalid_sql_statement_name` | `ERROR` | Unknown prepared statement or portal in `Bind`, `Describe`, or `Execute`. |
| `54000` | `program_limit_exceeded` | `ERROR` | Result exceeds the endpoint's `max-query-rows` ceiling, or a per-session `MaxPreparedStatements`, `MaxPortals`, `MaxSessionStatementBytes` or `MaxSessionPortalBytes` cap is exceeded. The message names which. The session stays usable. Not `53400`, which Npgsql treats as connection-fatal (and as transient, so a retry policy would repeat it). |
| `57014` | `query_canceled` | `ERROR` | In-flight query aborted by a matching `CancelRequest` (`canceling statement due to user request`), or cancelled by the backing database at its own time limit (`canceling statement due to statement timeout`). The session stays usable. |
| `HV000` | `fdw_error` | `ERROR` | The backing database refused the statement (`the database could not run the statement.`). The session stays usable. Not `XX000`, which drivers such as Npgsql treat as connection-fatal. |
| `XX000` | `internal_error` | `ERROR` | Unhandled execution fault sanitized to `internal error during query execution.`. |

## Catalog introspection

`psql \dt` (and bare `\d`), along with schema-discovery queries BI tools issue at
connect, are answered from a `DbModel`-derived, **identity-filtered** projection of
`pg_catalog` and `information_schema`. You only see the tables and columns your
identity may READ: the catalog is filtered by the **same** `PolicyEvaluator` read check
the query path enforces, and **fails closed** — a table whose policy cannot be evaluated
is omitted, and a read-denied column is absent from the emulated `pg_attribute` /
`information_schema.columns`. The catalog can never leak the existence of a table you
cannot query. A query naming such a table, in `FROM` or `JOIN`, answers
`pgwire: relation "<name>" does not exist.` (`pgwire: relation "<schema>.<name>" does not exist.` when
schema-qualified) exactly like a table that is not there.

Emulated catalog relations (single-relation `SELECT` only):

- `pg_catalog.pg_namespace` (or bare `pg_namespace`)
- `pg_catalog.pg_class` (or bare `pg_class`)
- `pg_catalog.pg_attribute` (or bare `pg_attribute`)
- `pg_catalog.pg_type` (or bare `pg_type`)
- `information_schema.tables`
- `information_schema.columns`

Other `pg_catalog.*` and `information_schema.*` relations (such as `pg_index`,
`pg_constraint`, and `pg_attrdef`) and catalog joins outside `psql`'s `\d`/`\dt`
relation-listing query are rejected with `0A000 feature_not_supported`. Because
`psql \d <table>` issues catalog joins and reads relations that are not emulated, it fails; inspect columns with a single-table
`SELECT` against `information_schema.columns` instead.

Supported scalar introspection queries:

| Query | Value returned |
|-------|----------------|
| `SELECT version()` | `PostgreSQL 16.0 (BifrostQL)` |
| `SELECT current_schema()` / `SELECT current_schema` | `public` |
| `SELECT current_database()` / `SELECT current_database` / `SELECT current_catalog` | `bifrost` |
| `SELECT current_user` / `SELECT session_user` / `SELECT user` | Authenticated `user_id` (or `bifrost` if unset) |

### Advertised PostgreSQL type OIDs

Column data types (after stripping length/precision suffixes such as `varchar(50)`) map
to fixed PostgreSQL type OIDs in both `RowDescription` and the emulated `pg_type` /
`information_schema.columns` views (`typmod` is always `-1`):

| SQL column types | PostgreSQL type | OID |
|------------------|-----------------|-----|
| `bool`, `boolean`, `bit` | `bool` | `16` |
| `smallint`, `int2`, `tinyint` | `int2` | `21` |
| `int`, `integer`, `int4`, `int32` | `int4` | `23` |
| `bigint`, `int8`, `long` | `int8` | `20` |
| `real`, `float4`, `single` | `float4` | `700` |
| `float`, `float8`, `double`, `double precision` | `float8` | `701` |
| `decimal`, `numeric`, `money` | `numeric` | `1700` |
| `varchar`, `nvarchar`, `char`, `nchar`, `character varying`, `character`, `bpchar` | `varchar` | `1043` |
| `date` | `date` | `1082` |
| `time`, `time without time zone` | `time` | `1083` |
| `datetime`, `datetime2`, `smalldatetime`, `timestamp`, `timestamp without time zone` | `timestamp` | `1114` |
| `timestamptz`, `timestamp with time zone`, `datetimeoffset` | `timestamptz` | `1184` |
| `uuid`, `uniqueidentifier`, `guid` | `uuid` | `2950` |
| `json` | `json` | `114` |
| `jsonb` | `jsonb` | `3802` |
| `bytea` | `bytea` | `17` |
| `text`, `ntext`, `clob`, `xml`, and any unrecognized type | `text` | `25` |

A PostgreSQL backing database reports its column types in the long form
(`character varying`, `timestamp with time zone`); both the long and short spellings map.

## Security guarantees

- **Bounded sessions.** Portals close at `Sync` and on a simple query (the end of the
  implicit transaction, as in PostgreSQL), so a row-limited `Execute` can only be resumed
  inside one `Sync` batch. Retained SQL text and suspended rows are capped by bytes per
  session, and a stalled post-auth write ends the session after `WriteTimeout`.
- **Hidden columns are absent.** `SELECT *` omits columns your read policy denies, and naming
  one answers `42703 undefined_column`, exactly as for a column that does not exist.
- **Strict framing.** A length field that runs past its message (1 MiB maximum), a repeat `SSLRequest` after
  TLS is up, or a SCRAM exchange whose GS2 header or channel-binding echo (`c=`) is not the
  plain `n,,` / `y,,` form is refused as `08P01 protocol_violation`. A bad length on a
  packet before `StartupMessage` closes the connection without an error response.

## Connecting clients

At startup, pgwire requires the `user` parameter and ignores the client's `database`
parameter for routing — the target BifrostQL endpoint is configured server-side through
`PgWireOptions.Endpoint`. The examples below pass `dbname=bifrost` to match the name
reported by `current_database()` and `information_schema.tables`.

### psql

```bash
psql "host=localhost port=5432 user=<login> dbname=bifrost sslmode=require"
```

List the tables you may read, then a table's columns and types (both policy-filtered), then rows (only your tenant's):

```sql
\dt
SELECT column_name, data_type
FROM information_schema.columns
WHERE table_name = '<table>';
SELECT * FROM <table> LIMIT 10;
```

### JDBC / libpq

Standard postgres connection strings work. Keep SSL on and use TEXT-format prepared
statements (the driver default):

```text
jdbc:postgresql://localhost:5432/bifrost?user=<login>&password=<secret>&ssl=true&sslmode=require
```

`libpq`:

```text
postgresql://<login>:<secret>@localhost:5432/bifrost?sslmode=require
```

### Npgsql (.NET)

Npgsql works with three settings, all needed because pgwire is text-format only and
emulates only part of the catalog:

- **`EnableTypeLoading(false)`** on the data source. Npgsql otherwise loads the server's
  type catalog when a connection opens, with queries outside the read-only subset.
- **`AllResultTypesAreUnknown = true`** on every command. Npgsql otherwise requests
  binary results and the `Bind` is refused with `0A000`. Every column then arrives as a
  string (`reader.GetString(i)`); convert it yourself.
- **`NpgsqlDbType.Unknown`** on every parameter. A typed parameter (`int`, `DateTime`,
  even `string` through `AddWithValue`) is sent in binary and refused with `0A000`; an
  `Unknown` parameter goes as text and the server types it against its column.

```csharp
using Npgsql;
using NpgsqlTypes;

var builder = new NpgsqlDataSourceBuilder(
    "Host=localhost;Port=5432;Database=bifrost;Username=<login>;Password=<secret>;SSL Mode=Require");
builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
await using var dataSource = builder.Build();

await using var conn = await dataSource.OpenConnectionAsync();
await using var cmd = new NpgsqlCommand("SELECT id, name FROM orders WHERE status = $1 LIMIT 10", conn)
{
    AllResultTypesAreUnknown = true,
};
cmd.Parameters.Add(new NpgsqlParameter { Value = "open", NpgsqlDbType = NpgsqlDbType.Unknown });

await using var reader = await cmd.ExecuteReaderAsync();
while (await reader.ReadAsync())
    Console.WriteLine($"{int.Parse(reader.GetString(0))} {reader.GetString(1)}");
```

Npgsql splits a command holding several `;`-separated statements into separate
statements on the client before sending them, so each one is judged on its own.

### Grafana / Metabase

Both connect via their PostgreSQL datasource/driver with SSL enabled, introspect the
schema through the emulated catalog, and chart a table within the read-only subset. The
full click-by-click walkthrough — including confirming tenant isolation with a second
login — is the [pgwire BI-Tool Smoke Runbook](/BifrostQL/guides/pgwire-bi-smoke/).

## See also

- [Protocol Adapters (concept)](/BifrostQL/concepts/protocol-adapters/) — why an adapter owns only its wire and codec.
- [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/) — the intent APIs and conformance kit pgwire is built on.
- [Host Options Reference](/BifrostQL/reference/host-options/) — full `PgWireOptions` property reference.
- [pgwire BI-Tool Smoke Runbook](/BifrostQL/guides/pgwire-bi-smoke/) — validate real Grafana/Metabase end to end.
- [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/) — the sibling front door that reads rows as key-addressed values.
- [Authentication](/BifrostQL/guides/authentication/) — how principals and claims are mapped.
