---
title: Metadata Key Reference
description: Every metadata key BifrostQL model load accepts, with the scopes it is valid at — generated from the validator's allow-lists and checked in CI.
---

Metadata turns BifrostQL features on per model, table or column. It is written as rules in
`BifrostQL:Metadata` (syntax: [Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax)):

```json
"Metadata": [
  ":root { max-query-rows: 5000 }",
  "dbo.orders { soft-delete: deleted_at; tenant-filter: tenant_id }",
  "dbo.users.password_hash { visibility: hidden }"
]
```

This page lists every key model load accepts, generated from the validator's own allow-lists, with
the description from the key's definition. A key used at a scope not listed for it, or a key not on
this page at all, fails model load. A deliberate custom key opts out by starting with `x-`. The rule
parser also accepts the spellings `min-length` and `max-length` for `minlength` and `maxlength`. A
rule whose selector matches no table or column is not checked at model load, because no object
receives its keys; the host drops it without a word. `bifrost config-validate --connection-string
<connection>` runs the same check without starting a host and also refuses a selector that matches
nothing (`Selector 'dbo.ordrs' matches nothing`), as the desktop Metadata pane does; without a
connection string it only checks that each rule parses.

**Applies to:** `model` keys go in the `:root` rule, `table` keys in a `schema.table` rule, and
`column` keys in a `schema.table.column` rule.

<!-- generated:begin key-count -->
Model load accepts **203** built-in keys: 58 at model scope, 120 at table scope and 48 at column scope (a key can be valid at more than one scope).
<!-- generated:end key-count -->

## Keys by feature

<!-- generated:begin metadata-keys -->
### App schema

| Key | Applies to | Description |
|---|---|---|
| `app-schema` | model | Model-level name of the one application detector to run (`wordpress` or `drupal`) instead of trying them all; absent means every detector runs and the most confident match wins. |
| `auto-detect-app` | model | Model-level switch for application-schema detection (WordPress, Drupal), which adds synthetic relationships and prefix groups for a recognised app; detection runs unless this is `disabled`. |
| `detected-app` | model | Set by detection, not by hand: model build writes the name of the detected application (for example `wordpress`) here so hosts can inspect it. |
| `detection-confidence` | model | Set by detection, not by hand: model build writes the matching detector's confidence score (0 to 1, at least 0.5) here alongside `detected-app`. |
| `prefix-groups` | model | Model-level comma-separated `prefix=group` list naming the table-name prefixes used to infer relationships by name, e.g. `prefix-groups: wp_=wordpress,shop_=shop`; when absent, every prefix shared by three or more tables is used. |

### Approval

| Key | Applies to | Description |
|---|---|---|
| `approval` | table | Table-level switch holding the table's writes for approval: each write is stored as a pending change instead of being applied. The value must be `enabled`; any other value, including an empty one, fails model load. Requires `approver-role`. |
| `approver-role` | table | Table-level role name whose holder may approve a pending change on this table. REQUIRED when `approval` is present: an approval gate with no approver is fail-open (nobody can approve, or worse, anybody can) and must not load. There is no implicit/default approver role ever. |
| `self-approve` | table | Table-level flag controlling whether the change's requester may approve their own pending change (when they also hold the `approver-role`). Defaults to `true`. Accepts `true`, `yes`, `on`, `1`, `enabled` or `false`, `no`, `off`, `0`, `disabled` (case-insensitive); any other value refuses model load. It also covers approving and rejecting a change held by `hold-events: until-approved`, and is refused at model load on a table with neither `approval: enabled` nor that hold. |

### Audit

| Key | Applies to | Description |
|---|---|---|
| `audit-table` | model | Accepted by model load but has no effect: nothing in BifrostQL reads it. Audit columns are stamped through `populate`; change history is configured with `history`. |
| `user-audit-key` | model | Model-level metadata key naming the user-context claim used to populate created-by / updated-by / deleted-by columns. |

### Auto populate

| Key | Applies to | Description |
|---|---|---|
| `populate` | column | Column-level marker tagging a column for auto-population by an audit or system module. The value names the populator (e.g. "created-on", "updated-by"). When set, the field is excluded from form rendering and treated as read-only. |

### Batch

| Key | Applies to | Description |
|---|---|---|
| `batch-duplicate-policy` | table | How a batch containing multiple update/delete actions for the SAME key resolves. Duplicates are always handled deterministically in the pipeline, before any SQL: `last-wins` (default) collapses them to their sequential net effect (update+update merges per column with the later action winning; a delete absorbs updates on its key; an insert naming the key starts a new chain, so actions after it run after it); `reject` refuses the batch with a clean error. Any other value fails model load. |
| `batch-max-size` | table | Per-table maximum number of actions in one client batch (default 100), counted as sent, before duplicate keys collapse. A larger batch is refused whole. An operation's `DeltaAsync` is not capped. |
| `bulk-batch-threshold` | table | Minimum action count at which a batch takes the dialect's set-based bulk fast path (staging-table load + set-based DML) instead of the per-row loop, on dialects that provide a bulk executor. Default 50; zero or a negative value disables the fast path for the table, and on a table with change history or a write scope also keeps PostgreSQL insert runs at one `INSERT` per row. It applies to an operation's `DeltaAsync` too, which takes the fast path inside the operation's transaction. |

### CDC (outbound events)

| Key | Applies to | Description |
|---|---|---|
| `emit-events` | table | Table-level comma-separated list of mutation operations that emit an event. Tokens are the `MutationType` names: `insert`, `update`, `delete` (case-insensitive). Presence of this key is what opts a table into event emission. |
| `event-payload` | table | Table-level payload mode controlling how much of the row is captured in the event: `full` (entire post-image), `changed` (only the changed columns plus keys), or `keys` (primary key only). Defaults to `full`. Any other value refuses model load. |
| `event-sink` | table | Table-level durable event sink. The only value is `outbox` (a transactional outbox row written in the same transaction as the data change). Defaults to `outbox` when `emit-events` is present and this key is omitted. Any other value refuses model load. |
| `outbox-table` | model | Model-level qualified name of the transactional outbox table events are written to (e.g. `dbo.__outbox`). Required once any table sets `emit-events`. The named table must exist and carry the columns `id`, `aggregate`, `op`, `payload`, `tenant`, `created_at`, `dispatched_at`, `attempts` and `dead`, or model load is refused. In versions after NuGet `0.4.1326`, the table is not served to API callers until a base rule names it without a wildcard and sets `visibility: visible`, and then only for reading. |
| `outbox-wake-channel` | model | Model-level notification channel (PostgreSQL `LISTEN`) that wakes the outbox dispatcher as soon as a row commits, instead of at its next idle poll (5 s). The database sends it: add a trigger on the outbox that runs `pg_notify('<channel>', '')` after insert. A lowercase plain identifier; model load refuses another value, and the key on a database without notifications. A notification ends an idle wait. In versions after NuGet `0.4.1326` it starts a pass at once even while a failed event waits for its retry, and only that event keeps its back-off. |
| `subscription-redact` | model | Model-level comma-separated list of column names stripped from every event `payload` BEFORE it reaches any `IEventSink` (redaction happens in routing, not in the sink). A primary-key column is never stripped even if listed — removing it would corrupt the CloudEvents subject and consumer identity. |
| `subscription-tables` | model | Model-level comma-separated allow-list of qualified source-table names (e.g. `dbo.orders, dbo.widgets`) a subscription delivers events for. Presence of any `subscription-*` key ACTIVATES the subscription, and an active subscription routes FAIL-CLOSED: a drained outbox row is delivered only when its `aggregate` is on this list, so an empty allow-list (while a subscription is active) delivers NOTHING — never everything. A host that declares no `subscription-*` key is unaffected (deliver-all preserved). Every entry must name a table that exists in the model; an unknown table is a model-load error (`ModelConfigValidator`). |
| `subscription-tenant` | model | Model-level single tenant id the subscription is bound to. When set, only outbox rows whose `tenant` ordinally equals this value are delivered; a row with a null/unknown tenant is NEVER delivered to a tenant-bound subscription. Omitted ⇒ no tenant restriction. |
| `webhook-secret` | model | Model-level shared secret that signs webhook deliveries of outbox events. Each delivery carries an `X-Bifrost-Signature` header of the form `sha256=<hex>`, the HMAC-SHA256 of the request body keyed on the secret. For rotation the value may be a comma-separated list of secrets; the delivery then carries one signature per secret. With no secret set, no webhook delivery is sent. |

### Chat

| Key | Applies to | Description |
|---|---|---|
| `chat-content` | table | Column on the messages table holding the message content. Must be string-typed. |
| `chat-conversation-fk` | table | Column on the messages table referencing the conversations table's single-column primary key. The reference must be a real relationship: a declared foreign key or a name-matched link. |
| `chat-conversations` | table | Table-level marker declaring the chat conversations table. The value must be `enabled`. Exactly one conversations table is allowed per model, paired with exactly one `chat-messages` table. |
| `chat-created-at` | table | Column on the messages table holding the message timestamp. Must be date/time-typed (message ordering within a conversation). |
| `chat-messages` | table | Table-level marker declaring the chat messages table. The value must be `enabled`. Requires the full column mapping (`chat-role`, `chat-content`, `chat-conversation-fk`, `chat-created-at`) — a partial mapping is rejected at model load. |
| `chat-role` | table | Column on the messages table holding the message role (e.g. user/assistant). Must be string-typed. |
| `chat-title` | table | Optional column on the conversations table holding the conversation title. Valid only alongside `chat-conversations`. |

### Chat connector

| Key | Applies to | Description |
|---|---|---|
| `chat-connector` | table | Table-level comma-separated list of connector type tokens (`explore` / `media` / `plan`). Presence of this key is what opts a table into the chat-connector surface. |
| `chat-media-caption` | table | Optional string-typed column carrying a caption/alt-text for the media column's content. Valid only alongside the `media` token. |
| `chat-media-column` | table | The image/file column a `media` connector serves. Required when the media token is present. The serving mode is derived from the column's type — a binary-typed column serves bytes (binary mode), a string-typed column serves URLs (URL mode) — so there is no explicit mode key to fall out of sync with the schema. |
| `chat-media-vision` | table | Opt-in flag sending the media content to the model as vision input. The only valid value is `enabled`. Valid only alongside the `media` token. |
| `chat-plan-operations` | table | Comma-separated allow-list of write operations a `plan` connector may perform: `insert`, `update`, `delete` (the `MutationType` names, case-insensitive). Required when the plan token is present — a plan connector allowing nothing gates nothing. `delete` is NEVER implied; it must be listed explicitly. |
| `chat-tool-description` | table | Optional free-text feeding the generated Claude tool description for any connector type. Present-but-empty is rejected: a blank description is worse than the schema-derived default. |

### Computed

| Key | Applies to | Description |
|---|---|---|
| `computed-expr` | table | Table-level structured-expression computed columns — the safe successor to the deprecated raw-SQL `computed-sql` kind. Format: `name:GraphQlType:expr` where `expr` is a small, parameterizing grammar: column references (bare identifiers, resolved as dependencies), string literals (`'...'`), numeric literals, allow-listed function calls (`UPPER(x)`, `COALESCE(a, b)`, …), and `\|\|` concatenation. Lowered to parameterized, dialect-specific SQL — no verbatim-SQL path, no lexical blocklist. `;` separates entries, and a quote inside a string literal is written `''`. In versions after NuGet `0.4.1326`, a `;` inside a string literal is part of it, and an entry of another shape, a literal that never closes, or a function called with the wrong number of arguments fails model load. |
| `computed-plugin` | table | Table-level provider computed columns. Format: `name:GraphQlType:provider:depends=id,email`; the `depends` part is optional, and `;` separates entries. In versions after NuGet `0.4.1326`, an entry of another shape fails model load. |
| `computed-sql` | table | Table-level SQL computed columns. Format: `name:GraphQlType:{column} + {other}; other:String:{first} \|\| ' ' \|\| {last}`. In versions after NuGet `0.4.1326`, a `;` inside a `'...'` text literal is part of the literal, and an entry of another shape, or a literal that never closes, fails model load. |

### Concurrency

| Key | Applies to | Description |
|---|---|---|
| `concurrency-token` | table | Table-level version-token column. An update must carry the token value it read; the mutation pipeline ANDs `token = @clientVersion` into the UPDATE WHERE and bumps the token in SET, raising a CONFLICT when the guarded update affects zero rows (a concurrent write moved the token). |

### Crypto

| Key | Applies to | Description |
|---|---|---|
| `blind-index` | column | Column-level name of a sibling column that stores a deterministic blind-index (keyed HMAC) of the plaintext, so equality search remains possible on an otherwise non-deterministically encrypted column. The named column must exist on the same table. |
| `encrypt` | column | Column-level marker enabling envelope encryption of the column's values at rest. The value is the algorithm (only `aes-256-gcm` today). Presence opts the column into encryption. |
| `key-ref` | column | Column-level reference to the data-encryption key (DEK) used for this column, in `provider:id` form (e.g. `kms:pii`, `config:pii`). Required when `encrypt` is present so multiple columns can share or separate keys deliberately. |
| `mask` | column | Column-level mask mode applied to the plaintext for callers WITHOUT the `unmask-role`: `redact` (fully hidden), `last4` or `email`. Defaults to `redact` when omitted. Any other value refuses model load. |
| `unmask-role` | column | Column-level role name that may read the decrypted plaintext. Callers without it receive the masked value. The holder of the model's `policy-admin-role` also reads plaintext. When this key is omitted, only that admin role does; a model that names no `policy-admin-role` then shows plaintext to no caller. |

### Data type

| Key | Applies to | Description |
|---|---|---|
| `default` | column | Default value for a column. |
| `format` | column | Data format hint (e.g., "php", "json", "xml"). |
| `php_serialized` | column | Indicates PHP serialized data. |
| `title` | table, column | On a table, the name people see for it in place of its database name, such as `Posts` for `wp_posts`: the desktop app, the edit-db editor and refusal sentences use it, and every caller who may read the table gets it in `_dbSchema`. GraphQL names stay as they are. On a column, the sentence a `pattern` refusal falls back to when it has no `pattern-message`. |
| `type` | table, column | Override the detected data type. |

### Deferred

| Key | Applies to | Description |
|---|---|---|
| `deferrable` | table | Table-level opt-in enabling deferred/reversible changes. |
| `hold-events` | table | Optional table-level switch holding the table's outbound events until the change is final. `until-window` (or `enabled`) releases them when the undo window closes; `until-approved` releases them when a reviewer approves the change and requires `approver-role`. Any other value fails model load. The model's `outbox-table` must carry the `change_set_id` and `state` columns. |
| `undo-window` | table | Required positive undo window, such as `90d` or `12h`. |

### EAV

| Key | Applies to | Description |
|---|---|---|
| `eav-fk` | table | The foreign key column linking to the parent table. |
| `eav-key` | table | The column containing the attribute/key name. |
| `eav-parent` | table | The parent table name for an EAV meta table. |
| `eav-value` | table | The column containing the attribute value. |

### Enum

| Key | Applies to | Description |
|---|---|---|
| `enum` | table | Table metadata: marks a lookup table as a GraphQL enum source. Value is `true` (auto-detect the value column), `code` (explicit value column) or `code:label` (value and label columns). |
| `enum-labels` | table, column | Comma-separated display labels for the `enum-values` of the same rule, one per value in the same order (`enum-values: open, closed; enum-labels: Open, Closed`). On a native enum column they label its own values, in declared order. `_dbSchema` publishes them as `enumLabels`. Model load refuses labels with no values to label, or a label count that differs from the value count. |
| `enum-ref` | table, column | Column metadata: forces the column to render as a lookup-table enum, e.g. "enum-ref: dbo.status". |
| `enum-values` | table, column | Comma-separated list of the values a column accepts. A write of any other value is refused (`<field> must be one of: a, b.`) unless `server-validation` is off; `null` on a nullable column is allowed. `_dbSchema` publishes the same list as `enumValues`. A native enum column (a PostgreSQL enum type, a MySQL `ENUM`) publishes and enforces its own values without this key; set it to offer fewer of them. |

### Feed

| Key | Applies to | Description |
|---|---|---|
| `feed-body` | table | Column containing the feed item's body. |
| `feed-link` | table | Optional safe `{column}` link template. |
| `feed-timestamp` | table | Required date/time column that opts a table into feed publication. |
| `feed-title` | table | Title column or a safe `{column}` title template. |

### File storage

| Key | Applies to | Description |
|---|---|---|
| `accept` | column | Accepted by model load but has no effect: nothing in BifrostQL reads it. Set accepted types as `accept` inside the `file` value. |
| `content-type-column` | column | Accepted by model load but has no effect: nothing in BifrostQL reads it. |
| `file` | column | Column-level tag marking a column as a file column. Carries an optional inline configuration blob. |
| `file-folder` | table | Table-level virtual folder columns for CMS/DAM-style file listings. Format: `field:JSON:local:folder=assets/{Id},depends=Id`; `;` separates entries. In versions after NuGet `0.4.1326`, an entry of another shape fails model load. |
| `file-name-column` | column | Accepted by model load but has no effect: nothing in BifrostQL reads it. |
| `file-pointer-input` | column | Column-level: `caller` lets a write set the file column to any file reference, for a host that imports or copies rows through the API. Unset, a write may only clear the column or send back the reference the row already holds. |
| `file-storage` | column | Accepted by model load but has no effect: nothing in BifrostQL reads it. Mark a file column with `file`. |
| `file-upload-store` | model | Model-level qualified name of the table that records uploads by token (e.g. `public.file_uploads`). Required once any column's `file` value sets `upload`; without it model load is refused. The table must exist, be declared `visibility: hidden`, have `token_hash` as its primary key and carry the columns `token_hash`, `tenant`, `caller`, `table_name`, `column_name`, `file_key`, `size`, `content_type`, `original_name`, `created_at`, `expires_at` and `used_at`. |
| `max-size` | column | Accepted by model load but has no effect: nothing in BifrostQL reads it. Set the size limit as `maxSize` inside the `file` value. |

### Filtered update

| Key | Applies to | Description |
|---|---|---|
| `filtered-update` | table | Table-level opt-in; the only valid value is `enabled`. |
| `filtered-update-max-affected` | table | Cap on rows one filtered update may affect (default 100, aligned with batch-max-size). Enforced by a COUNT precheck inside the update's own transaction; exceeding it throws and rolls back. |

### Full-text search

| Key | Applies to | Description |
|---|---|---|
| `search` | table | Table-level comma-separated list of columns the `_search` operator matches against. Presence of this key is what opts a table into full-text search. Every named column must exist on the table and be a string type (a search over a non-text column is meaningless), and a duplicate is rejected rather than silently deduped. |
| `search-language` | table | Optional table-level text-search configuration name, e.g. `english`. Used on PostgreSQL only, where it is the configuration for `to_tsvector` and the query functions; when absent the server's default text-search configuration applies. SQL Server, MySQL and SQLite ignore it. Model load rejects a value that is not an unquoted identifier, optionally schema-qualified (`english`, `pg_catalog.simple`). Whether the configuration exists is not checked: on PostgreSQL an unknown configuration name fails each `_search` query. |

### Generic table

| Key | Applies to | Description |
|---|---|---|
| `generic-table` | model | Model-level switch that publishes the `_table(name, limit, offset, filter)` root query, which reads any allowed table by name for callers holding `generic-table-role`. Off when absent; set it to `enabled` (or any on switch such as `true`) to turn it on. A value that is not a switch fails model load. |
| `generic-table-allowed` | model | Model-level comma-separated list of the table names `_table` may read; when absent, every table not in `generic-table-denied` is readable. |
| `generic-table-denied` | model | Model-level comma-separated list of table names `_table` refuses; checked before, and winning over, `generic-table-allowed`. No table is denied when absent. |
| `generic-table-max-rows` | model | Model-level positive integer capping the rows one `_table` call returns; defaults to 1000. |
| `generic-table-role` | model | Model-level role a caller must hold to run `_table`; defaults to `bifrost-admin`. |

### History

| Key | Applies to | Description |
|---|---|---|
| `history` | table | Table-level comma-separated list of mutation operations recorded into history. Tokens are the `MutationType` names — `insert`, `update`, `delete` (case-insensitive) — or the single token `enabled` meaning all three. Presence of this key is what opts a table into history. |
| `history-columns` | table | Table-level comma-separated allow-list of columns whose changes are recorded. Omitted means every column of the table is tracked. Narrowing keeps noisy or sensitive columns out of the trail. Every named column must exist on the table. |
| `history-require-scope` | model | Model-level switch in versions after NuGet `0.4.1326`: model load refuses a tracked table whose `auto-filter` cannot scope its `<table>History` field, because the history table has no nullable column of a filter column's name and type, and no `auto-filter` or `policy-row-scope` of its own. It also refuses a tracked table when a filter transformer the host registers applies to it and not to its history table. Off when absent: such a model loads with a warning in the log. A value that is not a switch fails model load. |
| `history-table` | model, table | Qualified name of the table history rows are written to. Valid at BOTH levels: model-level it is the shared default for every history-enabled table (e.g. `dbo.__history`); table-level it overrides that default with a per-table history table (e.g. `dbo.orders_history`). Either way the target carries the same columns: `id`, `entity`, `entity_id`, `op`, `actor`, `changed_at`, `before`, `after` and `changed_columns`. With the built-in `table` writer, a history-enabled table with neither level set is rejected at model load. A plugin `history-writer` needs no history table, and a table-level `history-table` on such a table fails model load because nothing writes to it. In versions after NuGet `0.4.1326`, another endpoint of the host does not serve the table until its base metadata names it without a wildcard and sets `visibility: visible`, and then only for reading. |
| `history-writer` | model, table | Name of the history writer plugin that stores each recorded change. Valid at BOTH levels: model-level it is the default for every history-enabled table, table-level it overrides that default. Omitted means `table`, which writes the `history-table` contract. Any other name selects a host-registered `IHistoryWriter` with that `Name`; such a table has no `history-table` and no generated trail read field, because the writer owns where the change goes. |

### LDAP

| Key | Applies to | Description |
|---|---|---|
| `ldap-attributes` | table | Table-level comma-separated attribute→column mappings the directory returns (e.g. `uid=username,cn=full_name,mail=email`). Each entry is `attribute=column`; the column must exist and its type must be compatible with the attribute's LDAP syntax. The naming attribute from `ldap-dn-template` must appear here so a search can return it. Required on a mapped table. |
| `ldap-base-dn` | model | Model-level base DN under which every mapped entry is published (e.g. `dc=example,dc=com`). Required once any table opts into the directory; a mapped model with no base DN has nowhere to root its entries. |
| `ldap-credential` | table | Table-level column holding the credential verifier (a password hash) used by simple bind. It is used for bind verification ONLY and is NEVER exposed as a searchable or returned attribute — the mapping is rejected at model load if this column also appears as a source in `ldap-attributes`. |
| `ldap-dn-template` | table | Table-level DN template, RELATIVE to `ldap-base-dn`, naming each entry (e.g. `uid={username},ou=people`). The first (leftmost) component is the RDN: `attr={column}`, whose attribute is the entry's naming attribute and whose `{column}` placeholder supplies the RDN value. Every remaining component is a static `attr=value` path. Required on a mapped table. |
| `ldap-member` | table | Table-level name of the relationship whose target rows are the entry's group members (a multi-link or many-to-many named on this table). The members are surfaced as the `member` attribute, each value the member entry's DN. The target table must itself be LDAP-mapped so its DN can be constructed. A composite-key relationship is not supported and refuses model load. |
| `ldap-object-class` | table | Table-level comma-separated list of objectClasses the table's rows present as (e.g. `inetOrgPerson`, `groupOfNames`). Presence of this key is what opts a table into the directory; a present-but-empty value is rejected. |

### Metrics

| Key | Applies to | Description |
|---|---|---|
| `metric-count` | table | Table-level count source. The only supported value is `enabled`, which counts every row (`COUNT(*)`); a column name fails model load, because a per-column non-null count is not supported. A metric must declare a count and/or a `metric-sum` source. |
| `metric-help` | table | Table-level human-readable HELP text emitted alongside the metric. Optional, but a present-but-empty value is rejected (a blank HELP is worse than none). |
| `metric-labels` | table | Table-level comma-separated list of label columns. Each names a column that must exist and must not be field-encrypted — metric labels are cleartext exposition, so exposing an encrypted column as a label would leak it. Label names are normalized deterministically; two labels that normalize to the same exported name are a rejected collision. |
| `metric-max-cardinality` | table | Optional table-level bounded cardinality override — the maximum number of distinct label-value series this metric may produce before collection caps it. Must be a positive integer. |
| `metric-name` | table | Table-level Prometheus metric name (the exposition series name). Presence of this key is what opts a table into the metric surface. Must match the Prometheus metric-name grammar (`[a-zA-Z_:][a-zA-Z0-9_:]*`); it is normalized deterministically to the exported name. |
| `metric-security-mode` | table | Table-level scrape-security mode: `aggregate` or `per-tenant`. Required when the table also carries `tenant-filter` or `policy-row-scope`; a missing or unrecognized value refuses model load. `aggregate` computes the metric under the scrape's configured service identity, so it covers the rows that identity can see. `per-tenant` does the same but needs the table's tenant-filter column listed in `metric-labels`, so every series carries its tenant. A metric that cannot meet its mode (no service identity configured, or `per-tenant` without the tenant column as a label) is left out of the scrape. |
| `metric-sum` | table | Table-level sum source: names a numeric column summed into the metric (`SUM(column)`). The column must exist and be numeric. A metric must declare a `metric-count` and/or a sum source. |

### Model

| Key | Applies to | Description |
|---|---|---|
| `db-error-passthrough` | model | Model-level comma-separated list of database error codes whose own message reaches the client, such as `:root { db-error-passthrough: P0001 }` for a trigger's `RAISE EXCEPTION`. A write that fails with a listed code answers `extensions.code: VALIDATION_FAILED` with the message the SQL wrote, verbatim, and `extensions.constraint` from PostgreSQL's `RAISE ... USING CONSTRAINT`. A code is a SQLSTATE (PostgreSQL `P0001`, MySQL `45000` for `SIGNAL`) or a dialect error number (SQL Server's `THROW` number such as `50000`, SQLite's `1811` for a trigger's `RAISE(ABORT, …)`). Every unlisted error keeps its sanitized answer. Applies to every GraphQL field, over HTTP and the binary WebSocket transport; other front doors keep the sanitized answer. |
| `db-refusal` | model | Model-level refusals your own SQL writes, answered with an error code your app declares. Entries are separated by `\|`, each `<database error code> prefix <text> [-> code]`. Example: `:root { db-refusal: 23514 prefix booking_refused: \| 50000 prefix Locked: -> week_locked }` A failure with that SQLSTATE or dialect error number, whose message starts with the text, answers `extensions.code` with the code and, as its message, what the SQL wrote after the prefix. Without `->` the code is the prefix less its trailing colon. Every other error keeps its sanitized answer. GraphQL clients see it; the other front doors keep the sanitized answer. Model load refuses an entry of another shape, one listed twice, and a code that is one of BifrostQL's own. |
| `de-pluralize` | model | Accepted by model load but has no effect: nothing in BifrostQL reads it. |
| `default-limit` | model | Accepted by model load but has no effect: nothing in BifrostQL reads it. An omitted `limit` returns 100 rows, capped by `max-query-rows`. |
| `max-query-rows` | model | Model-level ceiling on rows a single query may return, set in the `:root` rule of the host's `BifrostQL:Metadata`: `:root { max-query-rows: 10000 }`. Clamps the no-limit sentinel (`limit: -1`) and any explicit limit above the ceiling, on the root query and on every nested collection (per parent for paged collections), so no client can materialize an unbounded table read. The value must be an integer of at least 2; anything else, including 1, refuses model load. The ceiling is 10000 when the key is absent or its value is blank. |
| `mutation-forms` | model | Model-level list of the write forms every table's generated mutation surface offers, among `insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, `_primaryKey` and `batch`. An unlisted form's argument, field and input types are not in the schema. Absent, every form is offered. Server-side writes are not affected. |
| `schema-reload-channel` | model | Model-level PostgreSQL notification channel that reloads the schema, such as `:root { schema-reload-channel: bifrost_schema }`. Each host listens on the channel over a connection of its own, so a migration that runs `NOTIFY bifrost_schema` makes every instance reload its schema without a restart. Each time its LISTEN is in place, the first time included, the host reloads once, because a notification sent before it was listening is lost; after a lost connection it reconnects with backoff and catches up the same way. The name is lowercase letters, digits and underscores, starting with a letter or underscore, at most 63 characters, so the unquoted name in `NOTIFY` matches it. PostgreSQL only: model load refuses the key on SQL Server, MySQL and SQLite. |

### Operation id

| Key | Applies to | Description |
|---|---|---|
| `operation-id` | model, table | Table-level opt-in. `optional` records a write that carries an operation id and runs a write without one exactly as before. `required` records a write that carries one and refuses every write that does not. On `:root` the same values set the mode of every mutation server operation (`IBifrostOperation`), which is recorded under the request's `Idempotency-Key` header. |
| `operation-id-store` | model | Model-level qualified name of the store table operation records are written to (e.g. `public.operation_ids`). Required once any table sets `operation-id` to `optional` or `required`, or `:root` sets it for server operations; without it model load is refused. The table must exist, be declared `visibility: hidden` and carry the columns `tenant`, `caller`, `operation_id`, `field_name`, `table_name`, `action`, `target_key`, `input_hash`, `result` and `created_at`. |

### Operations

| Key | Applies to | Description |
|---|---|---|
| `operations` | model | Comma-separated operation names this endpoint exposes, each with an optional `[grant,list]` bracket (the `policy-actions` grammar). A registered operation that is not listed is not in the schema. |
| `operations-tenant` | model | `required` or `optional`. Absent: required when any table declares `tenant-filter`, optional otherwise. |

### Policy

| Key | Applies to | Description |
|---|---|---|
| `deny-mode` | table, column | How a read-denied column is enforced: `null` (mask the value to null in selections) or `refuse` (reject the query). Valid on a column selector or on the table (the column value wins). Default: `null` for `read-requires`-gated columns, `refuse` for `policy-read-deny` columns (shipped behaviour). Masked columns are refused as filter/sort/aggregate inputs under either mode. |
| `fk-requires` | column | Column-level condition the row a foreign key REFERENCES must meet for a write to make the reference, such as "time goes only on a live task". Terms as for `policy-write-when`, over the parent table's columns. Example: `public.project_tasks.task_id { fk-requires: archived = false; fk-requires-code: task_not_live }` |
| `fk-requires-code` | column | The error code a write refused by `fk-requires` answers with, on the same column. Required with it; the same form as `policy-write-when-code`. |
| `policy-actions` | table | Table-level comma-separated list of the actions callers may perform: `read`, `create`, `update`, `delete` (case-insensitive). An action may carry a bracketed grant list, as in `read,delete[projects.manage,invoices.manage]`; the caller must then hold one of the listed grants. An unknown action, an empty bracket (`delete[]`) or a malformed bracket refuses model load. |
| `policy-admin-role` | model, table | Model-level (`:root`) name of the role that bypasses policy grants. Absent means no role does: a claim spelled `admin` is an ordinary grant unless the model names it here. Declare it on `:root` only: a table-level value that differs from the `:root` value refuses model load. |
| `policy-default` | model, table | Makes a table with no other policy key deny every action: `deny` refuses read, create, update and delete to every caller except the holder of `policy-admin-role`; `allow` (the default when absent) leaves such a table unrestricted. |
| `policy-extra-grants` | model | Model-level (`:root`) comma-separated list of grant names (roles or permissions) to add to the `_policyGrants` catalogue: grants your database or server code checks (a row-level security policy, a view, a server operation) that no policy key names, so a profile editor can still offer them. Example: `:root { policy-extra-grants: reports.export, billing.refund }`. It grants nothing and gates nothing. Model load refuses a list with no grant name. |
| `policy-read-deny` | table | Table-level comma-separated list of columns that may not be read. |
| `policy-read-deny-roles` | table | Optional table-level comma-separated list of role names the `policy-read-deny` column list applies to. When present, the read-deny columns are blocked only for a caller holding one of these roles; every other non-admin caller may read them. When absent, the read-deny columns are blocked for every non-admin caller (the original unconditional behavior). Mirrors `policy-row-scope-roles`: it role-qualifies a restriction so a finance field can be hidden from officer/member while remaining readable by finance_manager. |
| `policy-row-scope` | table | Table-level row filter of the form `column = {context-key}`, e.g. `owner_id = {user_id}`: a non-admin caller reads, updates and deletes only rows whose column equals that key's value in their user context. Any other form, or a column that is not on the table, refuses model load. A request from a caller whose user context has no value for the key is refused. |
| `policy-row-scope-exempt` | table | Optional table-level comma-separated list of grants that bypass the `policy-row-scope` expression. It is checked before `policy-row-scope-roles`, so an exempt caller is never narrowed. |
| `policy-row-scope-roles` | table | Optional table-level comma-separated list of role names the `policy-row-scope` expression applies to. When present, the row-scope filter narrows only callers holding one of these roles; every other non-admin caller is left unscoped (still subject to the tenant filter and the action grants). When absent, the row-scope filter narrows every non-admin caller. A caller holding a `policy-row-scope-exempt` grant is never narrowed, whether or not this list is set. |
| `policy-self-column` | table | Table-level name of the column holding the row owner's user id, compared with the caller's `user_id` by `policy-self-deny`; defaults to a column named `user_id`. |
| `policy-self-deny` | table | Table-level comma-separated list of columns a caller may not change on their own row: an update that writes any listed column on a row whose `policy-self-column` equals the caller's `user_id` is refused with an access-denied error. A row whose `policy-self-column` is null is no one's own row. An update that sets the `policy-self-column` itself to the caller's `user_id` is refused too, so a caller cannot take over a row whose listed columns they just changed. An insert whose stored `policy-self-column` is the caller's `user_id` (sent by the client, or filled by the server, a default or a trigger) is refused when it writes any listed column or leaves one to a non-NULL default, so a caller cannot delete their own row and insert it again with new values. |
| `policy-write-deny` | table | Table-level comma-separated list of columns that may not be written. |
| `policy-write-deny-roles` | table | Optional table-level comma-separated list of role names the `policy-write-deny` column list applies to. When present, the write-deny columns are blocked only for a caller holding one of these roles; every other non-admin caller may write them. When absent, the write-deny columns are blocked for every non-admin caller. Mirrors `policy-read-deny-roles`. |
| `policy-write-scope` | table | Table-level rule for which rows a non-admin caller may insert, update and delete. Reads are not affected. One or more terms joined with `\|`; a row is in scope when any term holds. A term is `column = {key}` (the row's column equals the user-context key's value, or is one of its values when the key holds an array) or `column in schema.table(member_col: filter_col = {key}[, flag_col])` (the row's column is one of the `member_col` values of the membership table's rows whose `filter_col` equals the key, and whose boolean `flag_col` is true when one is named). For example `person_id = {person_id} \| project_id in public.project_people(project_id: person_id = {person_id}, manages)`. |
| `policy-write-scope-exempt` | table | Optional table-level comma-separated list of grants (roles or permissions) whose holders bypass `policy-write-scope` on that table, like the model admin role. |
| `policy-write-when` | table | Table-level condition the STORED row must meet for an update or delete to touch it, such as "protected rows are never changed" or "locked time stays as it is". Terms are joined by `and`, each `column = literal`, `column <> literal`, `column is null` or `column is not null`; a literal is a number, `true`, `false` or text in single quotes. Example: `public.invoice_item_types { policy-write-when: is_protected = false; policy-write-when-code: protected_item_type; policy-write-when-actions: update,delete }` |
| `policy-write-when-actions` | table | The writes `policy-write-when` judges: `update`, `delete` or both, comma-separated. Absent means both. A soft delete is a delete. |
| `policy-write-when-code` | table | The error code a write refused by `policy-write-when` answers with, as `extensions.code`. Required with it. Letters, digits and `_`, starting with a letter, at most 64 characters; one of BifrostQL's own codes (`CONFLICT`, `ACCESS_DENIED`, ...) refuses model load. GraphQL clients see it; the other front doors answer the refusal with their own generic failure. |
| `read-requires` | column | Column-level comma-separated list of grants, any one of which a caller must hold to READ the column. Configured via column selectors, mirroring `write-requires`: "public.members.cost_rate { read-requires: rates.view_cost }" A caller holding none of the listed grants gets the column MASKED to null in selections (the default deny mode); the column is still refused as a filter, sort, or aggregate input. |
| `writable-values` | column | Column-level comma-separated literal values permitted on write. |
| `write-requires` | column | Column-level comma-separated list of grants, any one of which a caller must hold to write the column. Configured via column selectors, mirroring the audit `populate` rules: "public.users.cost_rate { write-requires: team.manage }" "public.*.cost_rate { write-requires: team.manage }" Presence-keyed: an update that does not send the column is unaffected; sending it — even with the currently stored value — is a write. Never applies to DELETE (a delete carries no writable columns). |
| `write-requires-message` | column | Column-level sentence a caller is told when a write is refused only because they hold none of the column's `write-requires` grants, in place of the generic column-write denial. The code stays `ACCESS_DENIED` and nothing is written. A write also refused for another column without this same sentence, or for this column's deny list or `writable-values`, keeps the generic sentence. Example: "public.people.profile_id { write-requires: people.permissions; write-requires-message: You can't assign profiles. }" |
| `write-scope-message` | table | Table-level sentence a caller is told when a write is refused only because the row is outside their `auto-filter` or `policy-write-scope` on that table, in place of "The write is outside the caller's auto-filter scope." and "The write is outside the caller's write scope.". The code stays `ACCESS_DENIED` and nothing is written. Say whose rows the caller may write and what to do otherwise. Every other refusal (a policy action, a column grant, `policy-self-deny`, a claim missing from the caller's context) keeps its own sentence, and which writes are refused does not change. Wrap a sentence that holds a `;` in backticks. Example: "public.expenses { write-scope-message: `You can't change this expense. You can change your own expenses; ask an Administrator for anyone else's.` }" |

### Raw SQL

| Key | Applies to | Description |
|---|---|---|
| `raw-sql` | model | Model-level switch that adds the `_rawQuery` field to the schema. It is on for `enabled`, `enable`, `true`, `on`, `yes`, `1`, `active` or `activate` (case-insensitive) and off when absent or set to an off token (`disabled`, `false`, `off`, `no`, `0`, ...). Any other value fails model load. |
| `raw-sql-max-rows` | model | Model-level maximum rows returned by raw SQL. |
| `raw-sql-role` | model | Model-level role required for raw SQL execution. |
| `raw-sql-timeout` | model | Model-level raw SQL timeout in seconds. |

### Relationships

| Key | Applies to | Description |
|---|---|---|
| `auto-join` | model | Accepted by model load but has no effect: nothing in BifrostQL reads it. Relationships come from foreign keys, name matching, and `many-to-many` / `polymorphic-*` declarations. |
| `foreign-joins` | model | Accepted by model load but has no effect: nothing in BifrostQL reads it. Relationships come from foreign keys, name matching, and `many-to-many` / `polymorphic-*` declarations. |
| `join` | table, column | Accepted by model load (values accumulate across rules) but has no effect: no relationship is built from it. Declare relationships with foreign keys, `many-to-many` or `polymorphic-*`. |
| `many-to-many` | table | Table-level many-to-many declaration. Format: `"TargetTable:JunctionTable[, TargetTable:JunctionTable...]"`. |
| `polymorphic-id-column` | table | Table-level id column for a polymorphic child table — holds the referenced parent's primary-key value (e.g. `entity_id`). |
| `polymorphic-map` | table | Table-level polymorphic parent map. Format: `"typeValue=parentTableDbName[, typeValue=parentTableDbName...]"` where `typeValue` is the literal stored in the discriminator column and `parentTableDbName` is the referenced table. Pairs are separated by `,`, and each type value from its table by `=`. |
| `polymorphic-type-column` | table | Table-level discriminator column for a polymorphic child table (e.g. `entity_type` on a shared `notes` table). |

### Retention

| Key | Applies to | Description |
|---|---|---|
| `clear-after` | table | Table-level time after which the `clear-columns` of a row are cleared: a duration and the timestamp column it counts from, `30d after closed_at`, written as for `ttl`. It applies to live and to soft-deleted rows. A row is cleared while one of the columns holds a value, and also when they are empty but its change history or undo records still hold one, as after someone emptied them by hand; the history of a custom `history-writer` is not looked at for that. A value entered after the clear is cleared again by the next pass, and a row whose timestamp is null is left alone. On a table with `tenant-filter`, a row whose tenant is null is never cleared. The rules that judge who the caller is do not stop a clear, which has no caller: `policy-actions`, the rules on reading and writing single columns, the row and write scopes, `auto-filter` and `link-read`. The tenant filter does apply, and so do a host's own transformers and `policy-write-when`, which judges the row: a row it closes is not cleared. Cannot be combined with `approval: enabled`. In versions after NuGet `0.4.1326`. |
| `clear-columns` | table | Table-level list of columns, separated by commas, whose values are removed from a row once `clear-after` has passed, while the row itself stays: `clear-columns: name, email`. A nullable column becomes null and a NOT NULL text column becomes empty text. The old values also leave the row's change history and its undo records. Needs `clear-after`, and the table must have a primary key. Model load fails for a column that does not exist, a primary or foreign key, a computed or identity column, a NOT NULL column that is not text or is a SQL Server `text` or `ntext`, a column of a unique index that lets only one row hold the cleared value (two empty texts collide on every database, two nulls on SQL Server unless the index leaves null out), and a column another rule of the table reads, such as its tenant, soft-delete or state column. In versions after NuGet `0.4.1326`. |
| `retain` | table | Table-level hard-purge window for ALREADY-soft-deleted rows. The value is a duration (`90d`, `12h`); the anchor is always the table's `soft-delete` (which must be configured and timestamp-typed), so a purge only ever removes a row that was soft-deleted longer ago than the window. Presence of this key opts the table into retention purging. It takes NO `after` clause — live-row expiry is the separate `ttl` key. The purge is a hard delete, so the table must also set `soft-delete-hard-role` and have a primary key; model load fails otherwise. The purge has no caller, so the rules that judge who the caller is do not stop it: `policy-actions`, also with a role on `delete`, the rules on single columns, the row and write scopes, `auto-filter` and `link-read`. The tenant filter and `policy-write-when` do apply. Up to NuGet `0.4.1326` those rules refused the purge. |
| `ttl` | table | Table-level time-to-live window for LIVE rows — the explicit, separate, destructive live-row expiry. The value is a duration followed by an explicit anchor: `<duration> after <column>` (e.g. `30d after created_at`), where `<column>` must exist on the table and be a timestamp type. A row is eligible once the anchor timestamp is older than the window, regardless of soft-delete state. Kept distinct from `retain` so purging live data always requires this deliberate opt-in. The table must have a primary key, and on SQL Server the anchor cannot be a `timestamp` (rowversion) column; model load fails otherwise. As for `retain`, the rules that judge who the caller is do not stop it. |

### Schema

| Key | Applies to | Description |
|---|---|---|
| `schema-default` | model | Accepted by model load but not read by BifrostQL; reserved for the default schema of the unshipped `schema-display``field` mode. |
| `schema-display` | model | Accepted by model load but not read by BifrostQL; reserved for a schema display mode (`flat`, `prefix` or `field`) that the served GraphQL schema does not yet honour. |
| `schema-excluded` | model | Model-level comma-separated list of database schemas to leave out of the API, such as `:root { schema-excluded: audit, staging }`. Every table in a listed schema is hidden, as if it carried `visibility: hidden`; schema names match case-insensitively. |
| `schema-prefix` | model | Model-level switch that prefixes the GraphQL name of every table outside the default schema with its schema name (`sales.orders` becomes `sales_orders`); only the value `enabled` turns it on, and it is off when absent. |
| `schema-prefix-default` | model | Model-level name of the schema whose tables keep unprefixed GraphQL names when `schema-prefix` is `enabled`; defaults to `dbo`. |
| `schema-prefix-format` | model | Model-level joining style for `schema-prefix`: `camelcase` gives `salesOrders`; anything else, or absent, gives the default underscore form `sales_orders`. |

### Security

| Key | Applies to | Description |
|---|---|---|
| `auto-filter` | table | Table-level row scope from the caller's claims: comma-separated `column:claim` mappings, ANDed, in `\|`-separated alternatives that are ORed (`person_id:visible_person_ids \| project_id:managed_project_ids`). Reads see only rows that satisfy an alternative; inserts, updates and deletes are held to the same scope. A missing or null claim in any alternative refuses the request; an empty array claim matches nothing. An alternative opened by `insert-only` (`project_id:report_project_ids \| insert-only created_by:person_id`) admits an insert and nothing else: reads, updates and deletes use the other alternatives. It needs a `policy-write-scope` on the table, which judges the parent the new row names; model load refuses it without one. In versions after NuGet `0.4.1326`, a table's `<table>History` field follows the same scope when its history table carries the filter's columns. |
| `auto-filter-bypass-role` | model | Model-level role name that bypasses auto filters. |
| `link-paths` | model | Model-level comma-separated path prefixes (`/i/, /e/`) the login gate lets through without sign-in for a `GET` or `HEAD`, so a hosted single-page app can serve its shell to someone who opened a link. Each prefix starts and ends with `/`; `/` alone is refused, and in versions after NuGet `0.4.1326` so is a prefix that is the GraphQL endpoint's path or lies under it. A prefix above the endpoint or the playground is accepted and never opens either of them. Responses under a prefix carry `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. |
| `link-read` | table | Table- or view-level string column that holds a link's secret value. A caller with no sign-in may read rows of the object when, and only when, the request's filter has an `_eq` on this column with a value of at least 32 characters (other column predicates may be ANDed); the value must match the stored one exactly. Only the object's own columns can be selected: no joins, aggregates, writes or other objects. No tenant filter, auto-filter or policy applies to such a read, so model load refuses the key on an object that carries `tenant-filter` or `auto-filter` and on a column that is not a string. A signed-in caller reads the object only through a `policy-actions` of its own that lists `read`; an object without one is refused to every signed-in caller, the admin role included. |
| `tenant-context-key` | model | Model-level user-context key for resolving tenant IDs. |
| `tenant-filter` | table | Table-level column used for tenant isolation. |
| `user-context-function` | model | Model-level schema-qualified name of a SQL table function (e.g. `public.sign_in_context`) that supplies the signed-in caller's user context. BifrostQL calls it with `(user_id, email)` each time it builds an identity, passing the email only when the provider has not marked it unverified. Each column of its single row becomes a user-context key, `tenant_id` included; a `roles` or `permissions` column is added to the caller's own. No row refuses the caller, and a failing call refuses it too. A column named after an identity key (`user_id`, `id`, `sub`, `email`, …) refuses every caller. PostgreSQL and SQL Server only: model load refuses the key on SQLite and MySQL. |
| `user-context-function-args` | model | Model-level ordered list of extra arguments passed to the `user-context-function` after its two fixed ones (user id, verified email), e.g. `cookie:five_account, header:X-Five-Account, claim:amr`. Each entry is `cookie:<name>` (a request cookie), `header:<name>` (a request header) or `claim:<type>` (a claim of the signed-in identity). Each arrives as a bound `text` parameter: a missing value is NULL, a claim with several values (repeated, or a JSON array) is its values joined with single spaces, a JSON object claim is its keys joined with spaces, and a value longer than 256 characters is NULL. Cookies and headers are read only on HTTP front doors; gRPC, MCP and the raw wire logins pass NULL. The values are what the caller sent: the function decides what they may select, never the client. |

### Soft delete

| Key | Applies to | Description |
|---|---|---|
| `delete-type` | table | Accepted by model load but has no effect: nothing in BifrostQL reads it. A delete becomes a soft delete whenever `soft-delete` is set on the table. |
| `soft-delete` | table | Table-level column set when records are soft deleted. |
| `soft-delete-by` | table | Optional table-level column set to the deleting user ID. |
| `soft-delete-hard-role` | table | Optional table-level role that turns on the `_hardDelete` mutation argument and is required to use it. When unset, the table's schema has no `_hardDelete` argument and hard delete is refused for every caller. |

### State machine

| Key | Applies to | Description |
|---|---|---|
| `initial-state` | table | The state a new row must start in; it must be one of `states`. An insert that supplies the state column with any other value is refused. An insert that omits the state column is not checked and no state is assigned, so give the column a database default equal to this value. |
| `state-audit` | model, table | When a transition's audit row is written, on a table or on `:root` as the default for every state-machine table (the table's value wins). `in-transaction` writes it with the transition, after the UPDATE changed the row and on the same connection and transaction: they commit together, and an audit row that cannot be written rolls the transition back. `after-commit`, the default, writes it once the transition has committed, where a failure loses the row. |
| `state-audit-columns` | model, table | The audit row's columns for `state-audit: in-transaction`, a comma-separated `field=column` list on a table or on `:root`. It replaces the default list, `action=action, entity=entity_type, entity-id=entity_id, actor=actor_user_id, tenant=tenant_id, event=summary, at=created_at`. Fields: `action` (`schema.table.from->to`), `entity` (`schema.table`), `entity-id` (the primary key as a JSON object), `actor` (the caller's user id), `tenant` (the caller's tenant, null without one), `from`, `to`, `event` (the transition's `@event`, else `StateTransitioned`), `at` (UTC) and `reason`. |
| `state-audit-table` | model, table | The table `state-audit: in-transaction` writes to, `schema.table` or a bare name; `audit_log` when absent. On a table or on `:root`. It may be a table with `visibility: hidden`. Model load refuses the key where the audit row is written after commit, which always writes to `audit_log`. In versions after NuGet `0.4.1326`, the table is not served to API callers until a base rule names it without a wildcard and lists `read` or `create` in `policy-actions`; updates and deletes stay refused. The same holds for `audit_log` where a table has a `state-column`. |
| `state-column` | table | Table-level column that stores the entity state. |
| `states` | table | Comma-separated list of valid state names. |
| `transition-actors` | table | Table-level comma-separated `state:column` entries: BifrostQL keeps in `column` a JSON array of the audit actors (`user-audit-key`) who moved the row into `state`, for `transition-not-by` to name. In the write's own transaction, an insert into the state records `[caller]` and an insert into any other state `[]`; an update into the state adds the caller to the list; every other write keeps it. A null record stays null (the earlier entrants are unknown), and a move into the state by a caller with no audit actor sets it null. A client value for the column is dropped on every write, the admin role's included. Example: `transition-actors: submitted:submitted_by`. |
| `transition-not-by` | table | Comma-separated `from->to:column` rules: a caller the row's `column` names may not take that transition, the "approver is not the author" rule. The column is either a `populate: created-by` column (the caller's audit actor, `user-audit-key`, equals it) or a `transition-actors` column recording the transition's from state (the caller is one of the actors it lists). A transition may be listed once per column, and every listed column must clear the caller. The transition must be declared in `transitions`; an unknown author, an unrecorded or empty record, and an unknown caller are refused. The row's `_availableTransitions` leaves out a transition the rule would refuse. |
| `transition-not-by-messages` | table | Table-level sentences for `transition-not-by` refusals, entries separated by `\|`, each `from->to = Sentence.` When a caller is refused that transition because a listed column names them, the error answers the sentence instead of "State transition is not permitted.". Every other transition refusal, an unknown author or caller included, keeps the generic sentence. Example: `transition-not-by-messages: submitted->approved = You submitted this week, so another approver has to approve it.` |
| `transitions` | table | Semicolon- or pipe-separated transition list. Format: `from->to[grant1,grant2]@event`. Grants and event are optional. A bracketed grant is a role or a permission, a permission from the host's grant resolver included, the same rule as a `policy-actions` bracket. |

### Storage

| Key | Applies to | Description |
|---|---|---|
| `storage` | model, table, column | Storage bucket configuration for file columns, set on a column, a table or the model. It has no connection to `file-storage`, which model load accepts and nothing reads. |

### UI

| Key | Applies to | Description |
|---|---|---|
| `description` | table, column | One or two sentences on what a table or column holds, for people and for the LLM chat. The chat tools put a column's description in their input schema (after its `label`: `Order date — when the customer placed the order`) and a table's description in the tool's own description, so the model knows what a column means before it filters or sums it. MCP's `bifrost_describe_table` returns both. A key that is present but blank is refused at model load. |
| `display-format` | column | Preferred client display format for a column's values. Consumed by the edit-db client to render values concisely in the user's locale instead of raw DB strings (e.g. SQL Server `datetime2` "2026-05-11T22:17:47.7636626"). Recognized values: `date`, `datetime`, `time`, `relative` (humanized "4 hours ago", hover reveals the exact value), `number`, `percent`, `image` (the column holds the web address of a picture: an absolute http(s) address whose path ends in an image file extension; other values stay text, and the editor loads the picture when the reader opens the cell), `raw`. When unset the client infers date/datetime from the column type, and shows `money`/`decimal` values grouped without the scale's trailing zeros (`5000.0000` reads `5,000.00`); `raw` shows the stored text. |
| `display-format-preview` | column | Column-level display format for compact previews, such as the record popover the edit-db client shows when you hover a foreign key. Takes the same values as `display-format`; when unset, the preview uses `display-format`. |
| `hidden` | table, column | Hide this table or column from the UI. |
| `label` | table, column | On a column, the heading people see for it in place of its database name. On a table, the name of the column whose value labels each row (a foreign key to the table shows that column's value). |
| `readonly` | column | Accepted by model load but has no effect: nothing in BifrostQL reads it. It reaches clients only as a raw pair in admin-only `_dbSchema` metadata. |
| `visibility` | table, column | `hidden` leaves a table or column out of everything the endpoint serves; `visible` publishes it. Every table is visible unless a rule hides it, except, in versions after NuGet `0.4.1326`, the table `AddBifrostLocalAuth` signs users in from and the tables BifrostQL writes itself, such as its audit, outbox and undo tables: those are served only when a rule names them, `schema.table` without a wildcard. The sign-in table opens with `visible`. Its password-hash column is never served, and its role column can be written only by callers a `write-requires` rule on that column names. Versions up to NuGet `0.4.1326` serve the sign-in table like any other, so hide it there. |

### Validation

| Key | Applies to | Description |
|---|---|---|
| `constraint-messages` | table | Table-level sentences for database constraint refusals, so a screen can say "This client still has projects" and put the error under a field. Entries are separated by `\|`, each `constraint_name[column, ...] = Sentence.`; the bracket is optional and names database columns of this table. When a write is refused by a listed unique, foreign-key, check or exclusion constraint, the GraphQL error answers with the sentence instead of the generic one, keeps its `extensions.code` and `extensions.constraint`, and adds `extensions.columns` with the columns' GraphQL field names. Example: `public.clients { constraint-messages: projects_client_fk = This client still has projects. Archive it instead. \| clients_email_unique[email] = Another client already uses this email. }` |
| `db-refusal-constraint` | table | Table-level error codes for this table's unique constraints, so a client can tell "this slot is taken" from any other conflict. Entries are separated by `\|`, each `constraint_name -> code`. Example: `public.bookings { db-refusal-constraint: bookings_slot_unique -> slot_taken }` A write that unique constraint refuses answers `extensions.code` with the code instead of `CONFLICT`; its sentence comes from `constraint-messages`. On SQLite the name is the unique index's. GraphQL clients see it; the other front doors keep their own answer. Model load refuses an entry of another shape, a constraint listed twice, and a code that is one of BifrostQL's own. |
| `input-type` | column | HTML5 input type override. |
| `max` | column | Maximum value for numeric types. |
| `maxlength` | column | Maximum length for strings. |
| `min` | column | Minimum value for numeric types. |
| `minlength` | column | Minimum length for strings. |
| `pattern` | column | Regex pattern for validation. |
| `pattern-message` | column | The refusal sentence for a `pattern` failure. Without it the column's `title` is used, then `<field> is invalid.` |
| `required` | column | Whether the field is required. |
| `server-validation` | table, column | Opt-out switch for server-side validation enforcement. Validation runs by default on Insert/Update; set this to off/false/disabled/none/no/0 (at the table or column level) to turn it off. Legacy enable values (true/enabled/server) are honoured as no-ops since validation is on. |
| `step` | column | Step value for numeric inputs. |
| `validation-plugin` | table, column | Comma-separated server validation provider names. |

### gRPC

| Key | Applies to | Description |
|---|---|---|
| `grpc-write` | table | Table-level opt-in marking a table writable through the gRPC Insert/Update/Delete RPCs. The value must be `enabled`. Presence-with-that-value is what exposes the mutation RPCs for the table (and only when the global `GrpcWireOptions.EnableWrites` switch is also on). |
<!-- generated:end metadata-keys -->

## Retired keys

<!-- generated:begin renamed-keys -->
| Retired key | Use instead |
|---|---|
| `audit-user-key` | `user-audit-key` |
<!-- generated:end renamed-keys -->
