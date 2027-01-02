---
title: "BifrostQL Configuration & Metadata Syntax Reference"
description: "Configure BifrostQL via appsettings.json: connection strings, provider detection, query limits, HTTP/3, and CSS-like metadata selector syntax."
---

This page covers the core `appsettings.json` keys and the metadata rule syntax. BifrostQL reads configuration from `appsettings.json` or any ASP.NET Core configuration source, mostly under the `BifrostQL` section alongside root sections such as `ConnectionStrings`, `JwtSettings`, `Cors`, and `Cdc`. For every built-in metadata key see [Metadata Key Reference](/BifrostQL/reference/metadata-keys/); for C# registration methods, multi-database hosting (`AddBifrostEndpoints`), and protocol adapter options classes see [Host Options Reference](/BifrostQL/reference/host-options/).

## Full example

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=mydb;User Id=sa;Password=xxx"
  },
  "BifrostQL": {
    "Path": "/graphql",
    "Playground": "/graphiql",
    "DisableAuth": false,
    "Provider": "sqlserver",
    "Metadata": [
      "dbo.sys* { visibility: hidden; }",
      "dbo.*|has(tenant_id) { tenant-filter: tenant_id; }",
      "dbo.orders { soft-delete: deleted_at; soft-delete-by: deleted_by_user_id; }",
      "dbo.*.createdOn { populate: created-on; }",
      "dbo.*.updatedOn { populate: updated-on; }",
      ":root { raw-sql: disabled; generic-table: disabled; }"
    ]
  },
  "JwtSettings": {
    "Authority": "https://your-idp.com",
    "Audience": "your-api"
  }
}
```

## Settings reference

| Setting | Type | Default | Description |
|---------|------|---------|-------------|
| `ConnectionStrings:bifrost` | string | *required* | Database connection string |
| `BifrostQL:Path` | string | `/graphql` | GraphQL endpoint path |
| `BifrostQL:Playground` | string | `/` | GraphiQL playground path. The example above overrides it to `/graphiql`. |
| `BifrostQL:DisableAuth` | bool | `false` | Disable authentication checks |
| `BifrostQL:Provider` | string | detected | Database provider: `sqlserver` (also `mssql`), `postgresql` (also `postgres`, `npgsql`, `pgsql`), `mysql` (also `mariadb`), `sqlite`. When unset, the provider is detected from the connection string's keys (`Host=` → PostgreSQL, `Data Source=*.db` → SQLite, `Uid=` → MySQL, `Server=` → SQL Server, ...); a string it cannot classify stops startup. The provider's dialect package must be registered either way |
| `BifrostQL:MaxQueryDepth` | int | `20` | Deepest selection-set nesting a request may use. `0` or a negative value means the default, not unlimited |
| `BifrostQL:MaxQueryComplexity` | int | off | GraphQL.NET complexity ceiling for one request. Unset, `0` or negative leaves it off |
| `BifrostQL:Profiles` | object | none | Named request profiles: `modules`, `requireRole`, `label`, `metadata`, `allowWidening` per profile. An unknown setting stops startup, and so does a `metadata` overlay without `allowWidening: true` that does more than set labels and other presentation keys, add chat tables, connectors, `polymorphic-*` links or a `concurrency-token`, or tighten the tenant, soft-delete, visibility and policy rules. Every other key (audit, history, approval, encryption, raw SQL, row ceilings, storage and so on) must keep its base value. See [Request Profiles](/BifrostQL/guides/profiles/) |
| `BifrostQL:Metadata` | string[] | `[]` | Array of metadata configuration rules; a scalar or object entry fails startup. See [Metadata rule syntax](#metadata-rule-syntax) |
| `BifrostQL:Logging:EnableQueryLogging` | bool | `true` | Emit structured query lifecycle logs |
| `BifrostQL:Logging:SlowQueryThresholdMs` | int | `1000` | Query duration in milliseconds at which a slow-query warning is logged |
| `BifrostQL:Logging:LogSql` | bool | `false` | Include generated SQL text in debug and slow-query logs |
| `BifrostQL:Http3:Enabled` | bool | `false` | Enable HTTP/3 (QUIC) support |
| `BifrostQL:Http3:HttpsPort` | int | `5001` | HTTPS port for HTTP/3 |
| `BifrostQL:Http3:HttpPort` | int | `5000` | Plaintext HTTP/1.1 + HTTP/2 port. In C# `UseBifrostHttp3`, setting `BifrostHttp3Options.HttpPort` to `null` disables the plaintext listener (`BifrostQL.Host` config binding applies integer values only) |
| `BifrostQL:Http3:ListenAddress` | IP address | `127.0.0.1` | Address both HTTP/3 endpoints bind to. Set `0.0.0.0` to expose them beyond loopback (the plaintext port too) |
| `BifrostQL:Mcp:Http:Enabled` | bool | `false` | Enable the Streamable HTTP MCP endpoint in `BifrostQL.Host`. See [MCP Server](/BifrostQL/guides/mcp-server/) |
| `BifrostQL:Mcp:Http:Path` | string | `/mcp` | Route path for the Streamable HTTP MCP endpoint when enabled |
| `BifrostQL:Mcp:Http:Profile` | string | none | A registered profile (`BifrostQL:Profiles`) every MCP tool call runs under; the client cannot choose another. An unregistered name stops startup. See [MCP Server](/BifrostQL/guides/mcp-server/) |
| `BifrostQL:Chat:Enabled` | bool | `false` | Enable the LLM chat endpoints in `BifrostQL.Host`; startup fails without an API key. See [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/) |
| `BifrostQL:Chat:ApiKey` | string | none | Anthropic API key for the built-in chat completion service. Falls back to the `ANTHROPIC_API_KEY` environment variable |
| `BifrostQL:Chat:Model` | string | `claude-opus-4-8` | Default model ID for chat completions |
| `BifrostQL:Chat:MaxTokens` | int | `64000` | Default maximum output tokens for chat completions; must be a positive integer |
| `BifrostQL:Chat:BaseUrl` | string | none | Optional absolute `https` base URL for Anthropic-Messages-compatible gateways |
| `BifrostQL:Chat:SystemPrompt` | string | none | Optional system prompt prepended to every chat completion |
| `BifrostQL:Chat:Profile` | string | none | A registered profile (`BifrostQL:Profiles`) every chat request runs under; the client cannot choose another. An unregistered name stops startup. See [Pin a profile](/BifrostQL/guides/llm-chat/#pin-a-profile) |
| `BifrostQL:DevIdentity` | string | none | Development/demo-only subject stamped on every request in `BifrostQL.Host`. Refuses to start outside the `Development` and `ChatDemo` environments |
| `JwtSettings` | object | *required when auth is on* | JWT bearer and OIDC settings (`Authority`, `Audience`, `ClientId`, `ClientSecret`, `Scopes`, `Callback`, `ClaimsIssuer`, `Mapper`, `SignOutPath`, `SignOutOfProvider`, `RetainRequestUrl`, `Bearer`). When `BifrostQL:DisableAuth` is `false` and `JwtSettings` is absent, startup throws `ArgumentOutOfRangeException` |
| `JwtSettings:Mapper` | string | none | OIDC claim mapper for the issuer `JwtSettings:Authority` names: `google` or `microsoft365` (case-insensitive). Any other value, or a `Mapper` with no `Authority`, stops startup with `InvalidOperationException`. See [OIDC providers](/BifrostQL/guides/authentication/#oidc-providers-microsoft-365-and-google) |
| `JwtSettings:SignOutPath` | string | `/auth/logout` | Path of the OIDC login's sign-out route that `UseBifrostQL` maps when auth is on: `POST` with `Content-Type: application/json` ends the login cookie. Must start with `/`. Not mapped when local auth's `LogoutPath` is the same path. See [Signing out](/BifrostQL/guides/authentication/#3-signing-out) |
| `JwtSettings:SignOutOfProvider` | bool | `false` | Sign-out also ends the session at the OpenID provider: the route answers `200` with `{"redirect": "<end-session URL>"}` instead of `204`. `true` with a `SignOutPath` that is also local auth's `LogoutPath` stops startup |
| `JwtSettings:RetainRequestUrl` | bool | `false` | The login gate returns a browser to the local path and query it asked for after the OIDC sign-in, rather than to `/`. Only a `GET` whose address is a local path (one leading `/`, no scheme or host, no control characters) and is not a sign-in route is retained; anything else returns to `/`. Any value other than `true` or `false` stops startup. See [Returning to the requested screen](/BifrostQL/guides/authentication/#4-returning-to-the-requested-screen-after-sign-in) |
| `JwtSettings:Bearer:Authority` | string | none | OpenID provider whose discovery document supplies the bearer-token signing keys and issuer. Absolute `https` URL. Set this or `SigningKey`. The `Bearer` section makes `AddBifrostQL` register bearer-token validation and a bearer-or-cookie selector. See [JWT bearer tokens](/BifrostQL/guides/authentication/#from-configuration-jwtsettingsbearer) |
| `JwtSettings:Bearer:Issuer` | string | from `Authority` | The `iss` a bearer token must carry. Required with `SigningKey` |
| `JwtSettings:Bearer:Audience` | string | *required in the section* | The `aud` a bearer token must carry |
| `JwtSettings:Bearer:SigningKey` | string | none | Tests and development only: shared HS256 key, at least 32 bytes, instead of `Authority`. Logs a startup warning |
| `JwtSettings:Bearer:Mapper` | string | none | `google` or `microsoft365`: claim mapper for the bearer issuer. Omit when the bearer issuer is `JwtSettings:Authority` and `JwtSettings:Mapper` is set |
| `Cors:AllowedOrigins` | string[] | none | Allowed CORS origins in non-Development environments in `BifrostQL.Host` |
| `Cdc:NatsUrl` | string | none | NATS server URL for the CDC outbox dispatcher; takes precedence over `Cdc:WebhookUrl` when both are set. See [Delivery](/BifrostQL/guides/cdc-events/#delivery) |
| `Cdc:WebhookUrl` | string | none | Absolute HTTP(S) webhook URL for the CDC outbox dispatcher |
| `Cdc:Delivery:RetryFor` | duration | `72h` | How long the CDC dispatcher retries a transiently failing outbox row, from its `created_at` (it is dead-lettered after that, once it has failed 10 times itself). `0` turns the age limit off. See [Delivery](/BifrostQL/guides/cdc-events/#delivery) |
| `Cdc:Delivery:MaxAttempts` | int | `0` (none) | Attempt cap for a transiently failing outbox row |
| `Cdc:Delivery:BaseBackoff` | duration | `1s` | First retry back-off step; doubles per attempt |
| `Cdc:Delivery:MaxBackoff` | duration | `5m` | Back-off ceiling; also caps a downstream's `Retry-After` |
| `Cdc:Delivery:MaxConcurrency` | int | `4` | Outbox keys one dispatcher pass delivers at once; each key's events stay in `id` order. `1` delivers one at a time |
| `Cdc:Postmark:ServerToken` | string | none | Postmark server API token; turns on the Postmark email sink for outbox rows whose `aggregate` starts with `Cdc:Postmark:AggregatePrefix`. Required, with `From`, when the `Cdc:Postmark` section is present (startup fails otherwise). See [Postmark email sink](/BifrostQL/guides/cdc-events/#postmark-email-sink) |
| `Cdc:Postmark:From` | string | none | Sender address for Postmark emails (a confirmed sender signature) |
| `Cdc:Postmark:AggregatePrefix` | string | `email.` | Outbox `aggregate` prefix routed to Postmark; the rest of the aggregate is the template alias. Other rows go to the NATS or webhook sink |
| `Cdc:Postmark:MessageStream` | string | Postmark default | Message stream used when the row's payload names none |
| `Cdc:Postmark:BaseAddress` | string | `https://api.postmarkapp.com/` | Postmark API base address; point it at a local stand-in for tests. Absolute `https`, or `http` to a loopback host only (startup fails otherwise) |
| `Cdc:Http:ResultFunction` | string | none | `schema.function` called with `(payload jsonb, status int, headers jsonb, body text)` for every final outcome; turns on the HTTP connector sink for outbox rows whose `aggregate` starts with `Cdc:Http:AggregatePrefix`. See [HTTP connector sink](/BifrostQL/guides/cdc-events/#http-connector-sink) |
| `Cdc:Http:AggregatePrefix` | string | `http.` | Outbox `aggregate` prefix sent as HTTP requests |
| `Cdc:Http:TimeoutSeconds` | int | `30` | Per-request timeout, 1 to 300 |
| `Cdc:Http:AllowedHosts` | string or array | any public host | Hosts a request with an absolute `url` may reach (`*.example.com` for subdomains) |
| `Cdc:Http:AllowPrivateNetworks` | bool | `false` | Lets a request with an absolute `url` connect to loopback, private and link-local addresses |
| `ApiTokens:Table` | string | none | Turns on personal API tokens looked up in this table; requires auth on. See [API tokens from a table](/BifrostQL/guides/authentication/#api-tokens-from-a-table) |
| `ApiTokens:Prefix` | string | *required in the section* | Prefix every token starts with (3 to 32 letters, digits or `_`, starting with a letter) |
| `ApiTokens:People:Table`, `ApiTokens:People:Key` | string | the target of `person_id`'s foreign key | People table and key column, when `person_id` has no foreign key |
| `ApiTokens:People:SubjectColumn` | string | `auth_subject` | The person's stored sign-in subject |
| `ApiTokens:People:EmailColumn` | string | `email` | The person's email |
| `ApiTokens:PersonContextKey` | string | `person_id` | User-context key the `user-context-function` returns the person's id under |
| `ApiTokens:Path` | string | `/auth/api-tokens` | The mint endpoint (`POST`, signed-in session only) |
| `ApiTokens:Endpoint` | string | the single endpoint | GraphQL endpoint whose database holds the table |
| `OData:Enabled` | bool | `false` | Mount the OData endpoint from configuration (`UseBifrostQL` mounts it). Every other `OData:*` key binds to the `ODataOptions` property of the same name. See [Enabling the endpoint by configuration](/BifrostQL/guides/odata/#enabling-the-endpoint-by-configuration) |
| `OData:BasicFromApiTokens` | bool | `false` | Accept Basic `<email>:<API token>` on OData; needs an `ApiTokens` section |
| `Connectors:ConnectionsTable` | string | `Cdc:Http:ConnectionsTable` | `schema.table` of connection rows (`id`, `provider`, `access_token`, `refresh_token`, `token_expires_at`, `external_account_id`, `api_key`, `api_secret`). The HTTP connector sink reads a request's credentials from it, and naming it turns on the provider connect endpoints (requires auth on). See [HTTP connector sink](/BifrostQL/guides/cdc-events/#http-connector-sink) and [Provider Connections](/BifrostQL/guides/provider-connections/) |
| `Connectors:PublicBaseUrl` | string | *required with an OAuth provider* | Public origin the OAuth redirect URI is built on |
| `Connectors:PathPrefix` | string | `/connect` | Where the connect endpoints are mounted |
| `Connectors:ConnectRequires` | string | none | Grant an account connection needs; with none, no account connection can be made |
| `Connectors:PersonContextKey` | string | `person_id` | User-context key holding the caller's person id (person connections) |
| `Connectors:OnConnectedFunction` | string | none | `schema.function(connection_id)` called after a connect |
| `Connectors:Providers:<name>` | object | none | A provider's connect flow: `OAuth` (`AuthorizeUrl`, `TokenUrl`, `ClientId`, `ClientSecret`, `Scopes`, `RevokeUrl`, `Pkce`, `ClientAuth`, `Extra`, `AccountIdField`, `AccountNameField`, `AccountIdParam`, `AccountIdFrom`), `Credentials`, `Scope`, `ConnectRequires`, `OnConnectedFunction` |
| `Connectors:Providers:<name>:BaseUrl` | string | none | A provider's https base address; requests name a `path` under it |
| `Connectors:Providers:<name>:Auth` | string | `none` | `oauth2`, `platform-bearer`, `client-credentials`, `credentials` or `none`, with `TokenUrl`/`TokenPath`, `ClientId`, `ClientSecret`, `ApiKey`, `AccountHeader` and `TenantHeader` as the mode needs. See [Authentication modes](/BifrostQL/guides/cdc-events/#authentication-modes) |
| `Encryption:RootKey` | string | none | Base64 32-byte root key that wraps field-encryption data keys, for a host configured without code. Keep it in a secret store. Needs `KeyDirectory`. See [Encryption keys](/BifrostQL/guides/provider-connections/#encryption-keys) |
| `Encryption:KeyDirectory` | string | none | Directory the wrapped data keys are kept in (`FileDataEncryptionKeyStore`) |
| `Hooks:Path` | string | `/hooks` | Where the inbound hook routes are mounted. See [Inbound Hooks](/BifrostQL/guides/inbound-hooks/) |
| `Hooks:Endpoint` | string | the only endpoint | GraphQL endpoint path whose database the hooks use, when the host serves several |
| `Hooks:Inbox:Table` | string | none | The inbox table `inbox` routes insert into (PostgreSQL; columns `source`, `received_at`, `delivery_id`, `payload`, `processed_at`, `error`, a unique `(source, delivery_id)`, optional `headers`). In versions after NuGet 0.4.1326 it is closed to API callers until a metadata rule that names it sets `visibility: visible`, and then it is read only |
| `Hooks:AwaitChannel` | string | `bifrost_await` | `NOTIFY` channel an awaiting `function` route waits on |
| `Hooks:MaxWaiters` | int | `500` | Most calls waiting on a notification at once; past it, `503` |
| `Hooks:MaxWaitersPerCaller` | int | `10` | Most waiting calls one caller (a signed-in user, else a client address) holds at once |
| `Hooks:Routes` | object[] | none | Route table: `Name`, `Methods`, `Auth` (`anonymous`, `session`, `basic` with `Username`/`Password`), `RateLimitPerMinute`, `Signature` (`Scheme` `hmac-sha256`, `timestamped-hmac-sha256` or `slack-v0`; `Header`; `Secrets`, comma-separated; `ToleranceSeconds`), `Handler` (`inbox` with `Source`, `DeliveryIdPath`, `DeliveryIdHeader`; `function` with `Function`, `ResumeFunction`, `MaxAwaitSeconds`), `MaxBodyBytes`. An invalid table stops startup, naming every problem. See [Inbound Hooks](/BifrostQL/guides/inbound-hooks/#configuration) |

### Environment variables

Any ASP.NET Core configuration key can be overridden through environment variables using `__` in place of `:` (for example `BifrostQL__Path=/api/graphql` or `ConnectionStrings__bifrost=...`). Two standalone environment variables are also read directly:

- `BIFROST_EXPOSE_DB_ERRORS`: set to `1` or `true` (local debugging only) to return raw database driver error text instead of the generic message `"A database error occurred while processing the request."`.
- `ANTHROPIC_API_KEY`: fallback API key for the built-in chat service when `BifrostQL:Chat:ApiKey` is unset.

For hosts serving more than one database, register each database endpoint with `AddBifrostEndpoints` and `UseBifrostEndpoints` in C# (see [Host Options Reference](/BifrostQL/reference/host-options/)).

## Metadata rule syntax

Metadata rules use a CSS-like selector syntax to target tables and columns. Each rule has a selector and a block of properties:

```text
"selector { property: value; property: value; }"
```

### Grammar and reserved characters

Seven characters have a fixed meaning in a rule:

- **`{` and `}`** delimit the property block. The block runs from the first `{`
  to the last `}`. Selectors may not contain braces, while property values may —
  a value like `policy-row-scope: user_id = {user_id}` is preserved verbatim,
  so `{placeholder}` expressions are legal.
- **`;`** separates one property from the next inside the block. A value that
  must contain `;` (a multi-setting `storage` or `file` value, a multi-column
  `computed-sql`) is wrapped in backticks: `` storage: `bucket:uploads;prefix:avatars` ``.
- **`:`** separates a property key from its value. The first `:` splits key from
  value, so values may contain `:` (e.g. `many-to-many: Target:Junction`,
  `computed-sql: name:Type:expr`).
- **`,`** separates multiple selectors sharing one property block.
- **`.`** splits selector segments (`schema.table` for tables, `schema.table.column`
  for columns). Because the parser splits on `.` before matching each segment,
  a `.` inside a table or column name splits into extra segments and does not
  match literally.
- **`*`** is a wildcard in selectors. Every other character inside a segment is
  matched literally, including regex metacharacters (`+`, `(`, `)`), so a table
  named `data(2024)` is matched as written.

A malformed rule stops model load with an `ArgumentException` that names the
rule: a missing brace, an empty selector, a property with no `:`, an empty key,
a duplicate key, an unbalanced backtick, or a `:`-prefixed selector other than
`:root` (such as a `:roots` typo).

### Verbatim values for complex properties

A value that itself needs `;` (its only otherwise-reserved character) can be
wrapped in backticks. The interior is taken verbatim: no `;` splitting and no
trimming:

```text
"dbo.orders { computed-sql: `full:String:{first} + {last}; other:String:{a} || {b}` }"
```

Without backticks, the parser splits the value at the internal `;`. For very
large expressions, keep the rule in its own JSON file and rely on standard
`IConfiguration` layering rather than inlining a huge string.

### Repeated properties

Most properties are last-writer-wins when several rules target the same element.
Two exceptions accumulate instead, comma-joined across rules, because they carry
list values: `join` and `many-to-many`. For example, two `many-to-many` rules on
`dbo.posts` combine into a single `Roles:UserRoles, Tags:PostTags` declaration.

### Key spelling

Keys are kebab-case. A few validation keys have a legacy glued spelling still
stored internally (`minlength`, `maxlength`); the kebab forms `min-length` and
`max-length` are accepted and normalized to them, so a config can use kebab-case
consistently.

### Selectors

| Pattern | Matches |
|---------|---------|
| `:root` | The model (database-level keys); the only `:`-prefixed selector |
| `dbo.orders` | The `orders` table in the `dbo` schema |
| `dbo.orders.total` | The `total` column on `dbo.orders` |
| `dbo.*` | All tables in the `dbo` schema |
| `dbo.*.createdOn` | The `createdOn` column on every table in `dbo` |
| `*.*` | All tables in all schemas |
| `dbo.sys*` | Tables starting with `sys` in `dbo` |
| `dbo.*.__*` | Columns starting with `__` on all `dbo` tables |
| `dbo.*\|has(tenant_id)` | Tables in `dbo` that have a `tenant_id` column |

The `|has(<column-pattern>)` filter attaches to the table segment of a table or column selector (`<schema>.<table-glob>|has(<column-glob>)`). Both `<table-glob>` and `<column-glob>` are case-insensitive globs where `*` matches any sequence of characters; the table matches when its name matches `<table-glob>` and at least one of its columns matches `<column-glob>`.

### Properties

| Property | Values | Applies to | Description |
|----------|--------|-----------|-------------|
| `tenant-filter` | column name | table | Enable tenant isolation on this column |
| `tenant-context-key` | claim key | model | User-context key for tenant ID (default: `tenant_id`) |
| `auto-filter` | `column:claim[,column:claim]` | table | Inject filters from user-context claims. Missing or null claims fail closed (`ACCESS_DENIED`); array claims generate `IN` filters, and an empty array claim matches no rows |
| `auto-filter-bypass-role` | role name | model | Role in `UserContext["roles"]` that bypasses `auto-filter` rules |
| `policy-admin-role` | role name | model | Role that bypasses policy grants ([authorization](/BifrostQL/guides/authorization/#the-admin-role)). Absent: no role does. A table-level value that differs fails model load |
| `soft-delete` | column name | table | Soft-delete timestamp column |
| `soft-delete-by` | column name | table | Column recording who deleted: the claim `user-audit-key` names, the same actor the audit columns and history trail record. Without `user-audit-key`, model load fails. |
| `populate` | `created-on`, `created-by`, `updated-on`, `updated-by`, `deleted-on`, `deleted-by`, `host` | column | Auto-populate on writes (see [Populate values](#populate-values)); unknown values fail model load |
| `visibility` | `hidden` | table/column | Hide from the published GraphQL schema (absent: visible). Hidden tables leave the exposed model; hidden columns stay in the model for joins and internal modules |
| `label` | column name (table) / text (column) | table/column | On a table, the column whose value labels each row; on a column, the heading shown for it |
| `title` | text | table/column | On a table, the name shown for it in the desktop app and the editor; on a column, the sentence a `pattern` refusal falls back to |
| `description` | free text | table/column | What the table or column holds; the LLM chat tools and MCP's `bifrost_describe_table` show it to the model ([chat connectors](/BifrostQL/guides/chat-connectors/#describing-tables-and-columns)). Present but blank fails model load |
| `join` | join declaration | table/column | Accepted by model load (values accumulate across rules) but has no effect: no relationship is built from it. Relationships come from foreign keys, name matching, `many-to-many`, and `polymorphic-*` keys |
| `many-to-many` | `TargetTable:JunctionTable` | table | Declare a many-to-many relationship (accumulates across rules) |
| `max-query-rows` | integer ≥ `2` | model | Server-side row ceiling (default `10000`, minimum `2`); see details below |
| `mutation-forms` | comma list | model | Restrict generated mutation forms across all tables (absent: all forms offered); see details below |
| `batch-max-size` | number | table | Maximum batch mutation size (default 100): the actions of a `<table>_batch` or `delta`, and the writes of a `save` or `sync` rooted at the table. An operation's `DeltaAsync` is not bounded by it |
| `bulk-batch-threshold` | number | table | Batch size at which SQL Server, PostgreSQL, and MySQL batches switch to the set-based fast path (temp-table staging + set-based DML in one SQL-level transaction). Default 50; `0` or negative disables the fast path. Batches with per-row hooks (approval, CDC) or upserts use the per-row path. Tables with change history, a write scope or a state machine take the fast path on PostgreSQL only; SQLite keeps the per-row path (a single in-process writer gains nothing from staging). Measured throughput: see [Bulk Batch Performance](/BifrostQL/reference/bulk-batch-performance/) |
| `batch-duplicate-policy` | `last-wins`/`reject` | table | How a batch with multiple update/delete actions for one key resolves — always deterministically, in the pipeline, before any SQL. `last-wins` (default) collapses to the sequential net effect (collapsed intermediates never execute, so hooks/history never record them; an insert naming the key starts a new chain); `reject` refuses the batch with a clean error |
| `filtered-update` | `enabled` | table | Opt-in for the `updateWhere` filtered set-update; without it the argument does not exist in the schema |
| `filtered-update-max-affected` | number | table | Cap on rows one filtered update may affect (default 100); a COUNT precheck in the update's own transaction throws and rolls back on breach |

**`max-query-rows` details:** Clamps the no-limit sentinel (`limit: -1`), any explicit limit above the ceiling, and the default 100-row window an unspecified `limit` resolves to — on the root query, on nested collections (per parent for paged collections), and on the group window of `<table>Aggregate`. Any value below `2` fails model load, because a paged read spends one row of the ceiling on its truncation sentinel and a ceiling of `1` would return empty pages.

**`mutation-forms` details:** Valid tokens are `insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, `_primaryKey`, and `batch`. An unlisted form's argument and input types are omitted from the schema, and `<table>_batch` exists only when `batch` is listed, so requests naming an unlisted form fail GraphQL validation before anything runs. `insert` covers `insertWithFiles` on a table with a file column. A `batch` or `delta` carries only the listed row forms. Server-side writes (an operation's context, `IMutationIntentExecutor`) are unaffected. An unknown form, a list naming no write form, or a `batch`/`delta` with none of its row forms fails model load. Example: `:root { mutation-forms: insert, update, delete, batch }`.

### Optional feature metadata

| Property | Values | Applies to | Description |
|----------|--------|-----------|-------------|
| `raw-sql` | `enabled`/`disabled` | model | Expose `_rawQuery(sql:, params:, timeout:)`: one `SELECT`, run in a rolled-back transaction (read-only on PostgreSQL and MySQL, `query_only` on SQLite). A value that is neither an on nor an off token fails model load |
| `raw-sql-role` | role name | model | Role required for `_rawQuery` (default: `bifrost-raw-sql`) |
| `raw-sql-timeout` | positive integer (seconds) | model | Maximum `_rawQuery` timeout in seconds (default: `30`); caller-supplied `timeout` values above this are clamped |
| `raw-sql-max-rows` | positive integer | model | Maximum rows returned by `_rawQuery` (default: `1000`); a query matching more fails instead of being cut |
| `generic-table` | on/off switch | model | Expose `_table(name:, limit:, offset:, filter:)`. Any switch token works (`enabled`, `true`, `on`, ...); another value fails model load |
| `generic-table-role` | role name | model | Role required for `_table` (default: `bifrost-admin`) |
| `generic-table-max-rows` | positive integer | model | Maximum rows returned by `_table` (default: `1000`); `max-query-rows` also binds it, and `limit: 0` returns an empty page |
| `generic-table-allowed` | comma list | model | Allow-list for generic table names |
| `generic-table-denied` | comma list | model | Deny-list for generic table names |
| `schema-prefix` | `enabled`/`disabled` | model | Prefix GraphQL table names outside the default schema with their schema name; only `enabled` turns it on (default: off) |
| `schema-prefix-default` | schema name | model | Schema left unprefixed when `schema-prefix` is `enabled` (default: `dbo`) |
| `schema-prefix-format` | `camelcase` | model | Joining style when `schema-prefix` is `enabled`: `camelcase` produces `salesOrders`; absent or any other value uses the default underscore form `sales_orders` |
| `schema-excluded` | comma-separated schema names | model | Leave every table in the listed database schemas out of the API, as if each carried `visibility: hidden`; names match case-insensitively |
| `operations` | `name[grant,list]`, comma list | model | [Server operations](/BifrostQL/guides/server-operations/) this endpoint exposes, each with an optional grant list |
| `operations-tenant` | `required`/`optional` | model | Refuse operation callers with no tenant claim (default: `required` when any table has `tenant-filter`) |
| `auto-detect-app` | `disabled` | model | Control built-in app-schema detection (WordPress, Drupal); detection runs unless set to `disabled` |
| `app-schema` | `wordpress` / `drupal` | model | Force a specific app-schema detector instead of running all detectors; ignored when `auto-detect-app: disabled` |
| `detected-app` | detector name | model | Written at model build with the detected application name; hand-set values have no effect |

:::caution[`_rawQuery` reaches every table the connection can read]
`_rawQuery` runs the caller's SQL as written. The table-level controls of the served model do not
apply to it: tenant filters, soft delete, policies and the always-hidden Bifrost tables
(`_bifrost_auth_*` sessions, lockouts and audit trail, `_bifrost_saved_objects`, `_bifrost_config`,
`_bifrost_app_metadata`) are all readable with a plain `SELECT`. Enable `raw-sql` only on a model whose
database user may read everything it can see, and grant `raw-sql-role` only to operators.
:::

### EAV, file, and storage metadata

| Property | Values | Applies to | Description |
|----------|--------|-----------|-------------|
| `eav-parent` | table name | table | Parent table for an EAV meta table |
| `eav-fk` | column name | table | FK from EAV table to parent |
| `eav-key` | column name | table | EAV attribute-name column |
| `eav-value` | column name | table | EAV attribute-value column |
| `file` | config string | column | Mark column as a file-storage column. The value is `;`-separated `name:value` settings: `type`, `maxSize` (bytes), `accept` (MIME patterns), `thumbnails`, `public`, `path`. Wrap a value that has more than one setting in backticks, since a bare `;` ends the metadata property: ``dbo.users.avatar { file: `type:image;maxSize:5242880;accept:image/*` }`` |
| `file-pointer-input` | `caller` | column | Accept any file pointer a caller writes into the file column, for an import through the API. Unset, a write may only clear the column or send back the pointer its row holds. [What it opens](/BifrostQL/guides/file-storage/#only-the-server-writes-a-pointer). |
| `storage` | config string | model/table/column | Storage bucket configuration, as `;`-separated `name:value` settings (quote with backticks). Resolves column, then table, then model. A model-scope bucket is the default store for file columns; it does not make other columns file columns. An unknown setting fails model load |

### Feed metadata

Opts a table into the syndicated feed surface. A table is not published unless it
sets `feed-timestamp`; feed metadata without that required opt-in is rejected at
model load. The table must have one or more primary-key columns (composite keys
are supported) so every item has a stable GUID and ordering identity.

| Property | Values | Applies to | Description |
|----------|--------|------------|-------------|
| `feed-timestamp` | date/time column name | table | Required opt-in. Existing date/time column used to order feed items |
| `feed-title` | column name or `{column}` template | table | Required. Title source; referenced columns must exist and be unencrypted |
| `feed-body` | column name | table | Required. Body source; the column must exist and be unencrypted |
| `feed-link` | `{column}` template | table | Optional item-link template. Placeholders must name schema-derived, unencrypted columns |

For example: `dbo.posts { feed-timestamp: published_at; feed-title: {title}; feed-body: body; feed-link: /posts/{slug}; }`.
Malformed placeholders, unknown `feed-*` keys, empty configuration, and a
timestamp that is missing or not date/time-typed all fail at model load.

### Chat metadata

Declares a chat schema over user-supplied tables — exactly one conversations table
paired with exactly one messages table per model. Both tables must be published, and
must not be change-history *targets* (they may themselves record history). See
[Chat over your tables](/BifrostQL/concepts/chat/).

| Property | Values | Applies to | Description |
|----------|--------|-----------|-------------|
| `chat-conversations` | `enabled` | table | Mark the table as the chat conversations table |
| `chat-title` | column name | table | Optional conversation title column (conversations table only) |
| `chat-messages` | `enabled` | table | Mark the table as the chat messages table (requires the full column mapping below) |
| `chat-role` | column name | table | Message role column; must be string-typed |
| `chat-content` | column name | table | Message content column; must be string-typed |
| `chat-conversation-fk` | column name | table | Column referencing the conversations table's single-column primary key (a declared foreign key or a name-matched relationship; a `join` rule builds no relationship) |
| `chat-created-at` | column name | table | Message timestamp column; must be date/time-typed |

### Chat connector metadata

Exposes a table to the chat LLM as a Claude tool. A table opts in with
`chat-connector`, naming one or more connector types: `explore` (read/query),
`media` (serve an image/file column), `plan` (gated writes). Any number of tables
may be connectors. A connector table must be published (not `visibility: hidden`)
and must not be a change-history *target* (it may itself record history). See
[Chat over your tables](/BifrostQL/concepts/chat/#chat-connectors).

| Property | Values | Applies to | Description |
|----------|--------|-----------|-------------|
| `chat-connector` | comma list of `explore`/`media`/`plan` | table | Connector types the table exposes; unknown tokens and empty values are rejected |
| `chat-media-column` | column name | table | Image/file column a `media` connector serves (required with the `media` token). The serving mode is derived from the column type: binary-typed columns serve bytes, string-typed columns serve URLs |
| `chat-media-vision` | `enabled` | table | Send the media content to the model as vision input (`media` token required) |
| `chat-media-caption` | column name | table | Optional caption/alt-text column; must be string-typed (`media` token required) |
| `chat-plan-operations` | comma list of `insert`/`update`/`delete` | table | Write allow-list for a `plan` connector (required with the `plan` token). `delete` is never implied — it must be listed explicitly. The table must have a primary key |
| `chat-tool-description` | free text | table | Optional description feeding the generated Claude tool (any connector type); present-but-empty is rejected |

Model load rejects invalid chat connector metadata: unknown type tokens or operations, media/plan
keys without their type token, a media column that does not exist or is neither
binary- nor string-typed, a non-string caption column, a plan connector on a
keyless table, and any unrecognized `chat-connector-*`/`chat-media-*`/`chat-plan-*`
key are all rejected before the first chat request. An `explore` connector needs no
extra columns — any published table qualifies.

### CDC / outbound-events metadata

Opts tables into emitting insert/update/delete domain events through a
transactional outbox, and (optionally) filters what a delivery sink receives. See
[Change Data Capture & Outbound Events](/BifrostQL/concepts/cdc-outbound-events/) for the
concept and [Emitting Change Events](/BifrostQL/guides/cdc-events/) for the walkthrough. Every
key below is defined in `MetadataKeys.Cdc`.

| Property | Values | Applies to | Description |
|----------|--------|-----------|-------------|
| `emit-events` | comma list of `insert`/`update`/`delete` | table | Operations that emit an event. Presence of this key opts the table in; a subset is allowed |
| `event-sink` | `outbox` | table | Durable sink. Only `outbox` is recognized; defaults to `outbox` when omitted |
| `event-payload` | `full`/`changed`/`keys` | table | How much of the row is captured in `payload`. Defaults to `full` |
| `outbox-table` | qualified table name | model | The transactional outbox table events are written to. Required once any table sets `emit-events`; the table must exist and carry the outbox column contract |
| `outbox-wake-channel` | channel name | model | PostgreSQL notification channel that wakes the dispatcher when an outbox row commits, instead of its 5-second idle poll. The database sends it from a trigger on the outbox. See [Waking the dispatcher on commit](/BifrostQL/guides/cdc-events/#waking-the-dispatcher-on-commit) |
| `webhook-secret` | comma list of secrets | model | HMAC signing secret(s) for the webhook sink. Multiple values enable zero-downtime secret rotation |
| `subscription-tables` | comma list of qualified tables | model | Fail-closed delivery allow-list: an event delivers only if its `aggregate` is listed. Presence of any `subscription-*` key activates the subscription; an empty allow-list delivers nothing |
| `subscription-tenant` | tenant id | model | Binds the subscription to one tenant — only outbox rows whose `tenant` equals it are delivered; null/unknown-tenant rows never are |
| `subscription-redact` | comma list of column names | model | Columns stripped from the payload before any sink sees it. Primary-key columns are never stripped |

With no `subscription-*` key every event is delivered (deliver-all). Unknown
`subscription-*` keys and a `subscription-tables` entry naming a non-existent
table fail at model load. The delivery-sink host settings (`Cdc:WebhookUrl`,
`Cdc:NatsUrl`, `Cdc:Postmark`, `Cdc:Http`, `Connectors`) live in application configuration, not metadata — see the
[guide](/BifrostQL/guides/cdc-events/#delivery).

```json
{
  "Metadata": [
    "dbo.orders { emit-events: insert,update,delete; event-payload: changed }",
    "dbo.widgets { emit-events: insert,update }",
    ":root { outbox-table: dbo.__outbox; webhook-secret: old-secret,new-secret; subscription-tables: dbo.orders, dbo.widgets; subscription-tenant: acme; subscription-redact: ssn,card_number }"
  ]
}
```

### Operation-id metadata

Records writes that carry a caller operation id. See
[Operation ids](/BifrostQL/guides/mutations/#operation-ids). Every key is defined in
`MetadataKeys.OperationId`.

| Property | Values | Applies to | Description |
|----------|--------|-----------|-------------|
| `operation-id` | `optional`, `required`, `none` | table | Record writes carrying `_operationId` or `Idempotency-Key`. `required` refuses writes without an id with `OPERATION_ID_REQUIRED`; `none` opts a table out of a wildcard rule |
| `operation-id` | `optional`, `required`, `none` | model | Mode for every mutation server operation, recorded under `Idempotency-Key`. `required` refuses calls without one with `OPERATION_ID_REQUIRED` before running. Needs `operation-id-store` |
| `operation-id-store` | qualified table name | model | Store table for operation records. Required once any table or `:root` sets `operation-id`; must exist, be `visibility: hidden`, and carry the store columns and key |

**Constraints and store contract:**

- Any `operation-id` value outside `optional`, `required`, and `none` fails model load.
- Model load rejects combining `operation-id` with `approval`, setting `operation-id` to anything other than `none` on a hidden table, or combining `required` with `retain`, `ttl`, `deferrable`, an `encrypt` column, `chat-conversations`, or `chat-messages`.
- `operation-id-store` must carry `tenant`, `caller`, `operation_id`, `field_name`, `table_name`, `action`, `target_key`, `input_hash`, `result`, and `created_at`, with a primary key or unique index over exactly `(tenant, caller, operation_id, field_name)`.

```json
{
  "Metadata": [
    ":root { operation-id-store: public.operation_ids }",
    "public.operation_ids { visibility: hidden }",
    "public.invoices { operation-id: optional }"
  ]
}
```

### Populate values

| Value | Description |
|-------|-------------|
| `created-by` | User audit key (on insert only) |
| `updated-by` | User audit key (on insert and update) |
| `created-on` | Current timestamp (on insert only) |
| `updated-on` | Current timestamp (on insert and update) |
| `deleted-on` | Current timestamp (on soft-delete) |
| `deleted-by` | User audit key (on soft-delete) |
| `host` | Stamped by the host's own mutation transformer; the audit module leaves it alone. A `NOT NULL` column is optional in the insert input |

### Rule ordering

Rules are applied in order. Later rules override earlier ones for the same target. Use broad rules first, then specific overrides:

```json
{
  "Metadata": [
    "dbo.* { batch-max-size: 50; }",
    "dbo.audit_log { batch-max-size: 500; }"
  ]
}
```

Every table in `dbo` gets a batch cap of `50` actions, while `dbo.audit_log` overrides that cap to `500`.

### Accepted but ignored keys

Model load accepts the keys below for backward compatibility, but nothing in BifrostQL reads them at runtime.

| Property | Use instead | Scope |
|----------|-------------|-------|
| `delete-type` | `soft-delete` (setting `soft-delete` turns soft delete on) | table |
| `auto-join` | None — joins always come from foreign keys, name matching, and `many-to-many` / `polymorphic-*` declarations | model |
| `foreign-joins` | None — joins always come from foreign keys, name matching, and `many-to-many` / `polymorphic-*` declarations | model |
| `default-limit` | None — an omitted `limit` returns 100 rows, capped by `max-query-rows` ([GraphQL API Contract](/BifrostQL/reference/graphql-api/#limits)) | model |
| `de-pluralize` | None | model |
| `audit-table` | `populate` for audit columns, `history` for change history | model |
| `schema-display` | `schema-prefix` | model |
| `schema-default` | `schema-prefix-default` | model |
| `file-storage` | `file` | column |
| `max-size` | `maxSize` inside the `file` value | column |
| `content-type-column` | None | column |
| `file-name-column` | None | column |
| `accept` | `accept` inside the `file` value | column |
| `readonly` | None (reaches clients only as a raw pair in admin-only `_dbSchema` metadata) | column |

## Validating configuration

Validate a configuration file before starting the server with the `bifrost` CLI (`bifrost config-validate`):

```bash
# Parse JSON shape and every metadata rule without connecting to a database
bifrost config-validate --config appsettings.json

# Also load the live schema, run ModelConfigValidator and refuse a selector that matches no table or column
bifrost config-validate --config appsettings.json --connection-string "Server=localhost;Database=mydb;User Id=sa;Password=xxx"
```

Without `--config`, the command reads `bifrostql.json` from the current directory. It exits `0` when all checks pass and `1` on any failure.

At host startup and model load, misconfiguration raises an exception instead of falling back:

- Missing `JwtSettings` when `BifrostQL:DisableAuth` is `false` throws `ArgumentOutOfRangeException`: `GraphQL auth is enabled and JwtSettings is missing from config`.
- A `JwtSettings:Bearer` section that cannot validate tokens safely (no `Audience`, neither or both of `Authority` and `SigningKey`, an `http` authority, a key under 32 bytes or with no `Issuer`, an unknown `Mapper`) throws `InvalidOperationException` naming the key.
- A malformed metadata rule string throws `ArgumentException` naming the offending rule.
- An unrecognized key, wrong scope, missing column, or invalid value throws `ModelConfigValidationException` listing every problem under `Invalid BifrostQL metadata configuration:`.

## Connection string formats

### SQL Server

```text
Server=localhost;Database=mydb;User Id=sa;Password=xxx
```

Modern SqlClient encrypts this connection by default and validates the server's
certificate. See [TrustServerCertificate](#trustservercertificate) before adding
that keyword.

#### TrustServerCertificate

`TrustServerCertificate=True` tells the client to accept whatever certificate the
server presents — expired, self-signed, or issued by anyone at all — without
checking it. The connection is still encrypted, but encryption without identity
is not a secure channel: anyone able to sit on the network path to the database
can terminate the TLS session themselves, read the credentials in the connection
string, and read every query and result that follows. Nothing in the client will
report that this happened.

It is legitimate in exactly one situation: a server whose certificate you already
trust but your machine's trust store cannot verify — typically a local
development container, or an internal server using a self-signed or
internally-issued certificate — reached over a network path you control.

It is not a fix for a certificate error in production. There the answer is to
install a certificate the client's trust store accepts, or to add your internal
CA to that store.

If you do need it, set it deliberately and per-connection rather than carrying it
in a shared default:

```text
Server=dev-sql;Database=mydb;User Id=sa;Password=xxx;TrustServerCertificate=True
```

The `bifrost` CLI exposes the same waiver as `--trust-server-certificate`, and the
[desktop app](/BifrostQL/guides/desktop-app/) as a per-entry setting. Both warn while it is
in force.

### PostgreSQL

```text
Host=localhost;Port=5432;Database=mydb;Username=postgres;Password=xxx
```

### MySQL

```text
Server=localhost;Port=3306;Database=mydb;Uid=root;Pwd=xxx
```

Auto-detection identifies MySQL from `Uid=`, `Pwd=` (without `User Id=`), or `SslMode=` combined with `Server=`. If your connection string uses `User=` and `Password=` without `SslMode=`, set `BifrostQL:Provider` to `"mysql"` (or `"mariadb"`) so it is not classified as SQL Server.

### SQLite

```text
Data Source=path/to/database.db
```

## Related

- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — generated list of all 171 built-in metadata keys and valid scopes
- [Host Options Reference](/BifrostQL/reference/host-options/) — C# registration methods, multi-database hosting, and protocol adapter options classes
- [GraphQL API Contract](/BifrostQL/reference/graphql-api/) — generated fields, filters, limits, and error codes
- [Module System](/BifrostQL/guides/modules/) — tenant isolation, auto-filters, soft delete, and audit columns
- [Authorization Policies](/BifrostQL/guides/authorization/) — table, row, and column policies
- [Authentication](/BifrostQL/guides/authentication/) — local login, OIDC, and JWT bearer setup
- [Request Profiles](/BifrostQL/guides/profiles/) — per-request module and metadata overlays
