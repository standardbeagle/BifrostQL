---
title: "Chat Connectors: Expose SQL Tables as Claude Tools"
description: "Expose SQL tables as Claude tools in BifrostQL with explore reads, inline media, human-confirmed plan writes, and custom IChatConnector implementations."
---

A chat connector exposes a table to the chat model as a tool it can call during
a conversation. A table opts in with `chat-connector` metadata; the model gets a
generated tool per connector type, and every tool call executes under the
caller's own auth context through the intent executors — tenant isolation,
policy, encryption, and history apply as on any other transport.

For the concept walk-through see
[Chat over Your Tables](/BifrostQL/concepts/chat/#chat-connectors); for the HTTP/SSE
surface see the [LLM Chat Endpoints guide](/BifrostQL/guides/llm-chat/). A runnable
demo with all three connector types lives in `examples/chat`.

## Connector metadata

Connector rules belong in the `BifrostQL:Metadata` array in `appsettings.json`
(loaded by `BindStandardConfig`) or in `endpoint.Metadata` when configuring
`AddBifrostEndpoints`. Enable the chat endpoints (`UseBifrostChat`) with a
configured conversations/messages table pair and completion API key first — see
[Enable the endpoints](/BifrostQL/guides/llm-chat/#enable-the-endpoints).

```text
dbo.orders   { chat-connector: explore; chat-tool-description: Customer orders }

dbo.products { chat-connector: media; chat-media-column: Image;
               chat-media-caption: Caption }

dbo.publish_schedule { chat-connector: plan; chat-plan-operations: insert,update }
```

A connector table must be **published** (not `visibility: hidden`) and must
not be a change-history *target* (it may itself record history). Any number
of tables may be connectors, and one table may declare several types
(`chat-connector: explore,plan`). Validation fails fast at model load —
unknown tokens, media/plan keys without their type token, missing or
wrongly-typed columns, and unrecognized `chat-*` keys are all rejected before
the first chat request.

### All connector types

| Key | Values | Description |
|-----|--------|-------------|
| `chat-connector` | comma list of `explore` / `media` / `plan` | Opts the table in; unknown tokens and empty values are rejected |
| `chat-tool-description` | free text | Appended to the generated tool description — the schema author's channel for steering when the model calls the tool. Present-but-empty is rejected |

### `explore` — read/query

Any published table qualifies with no additional metadata keys. The model can
filter, sort, page, and project the table's visible columns, read-only and
capped ([caps](#result-caps)). Binary-typed columns (`binary`, `varbinary`,
`image`, `blob`, `tinyblob`, `mediumblob`, `longblob`, `bytea`) are omitted from
the default projection when the model does not pass `columns`; the model can
still request one explicitly in `columns`, or use a `media` connector for binary
content.

An `explore` table also gets an **`aggregate_<table>`** tool, so the model
answers "how many", "how much" and "top N" questions from a `GROUP BY` the
database runs instead of adding up the 50 rows an explore call returns. See
[The aggregate tool](#the-aggregate-tool).

### `media` — serve an image/file column

A `media` table must have a single-column primary key; keyless and
composite-key tables are rejected at model load because binary media references
(`bifrost-media://<table>/<id>`) and `view_image_id` address rows by one id.
The `chat-media-column` cannot be field-encrypted (`encrypt`), because media
serving streams the raw column value without decrypting it; model load rejects
encrypted media columns.

| Key | Values | Description |
|-----|--------|-------------|
| `chat-media-column` | column name | Required. The column served. The **serving mode is derived from its type**: a binary column serves bytes through the auth-gated media route, a string column serves stored URLs verbatim |
| `chat-media-caption` | column name | Optional caption/alt-text column; must be string-typed |
| `chat-media-vision` | `enabled` | Lets the model view images itself (binary mode only — rejected on URL columns). See [vision caveats](#vision-cost-and-security-caveats) |

### `plan` — human-gated writes

| Key | Values | Description |
|-----|--------|-------------|
| `chat-plan-operations` | comma list of `insert` / `update` / `delete` | Required. The write allow-list. `delete` is **never implied** — it must be listed explicitly. The table must have a primary key (checked at model load). Primary-key columns cannot be `visibility: hidden`: a hidden key column passes model load and fails every chat message request with `500` `configuration-error` |

### Verify it worked

After starting the host with connector metadata configured, post a question to
the chat endpoint with `curl -N`:

```bash
curl -N -X POST https://localhost:5001/_chat/conversations/1/messages \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"content":"Which orders are still pending?"}'
```

When the connector is active, the SSE stream emits `tool` events for the
generated tool before the assistant's `delta` text. Each `summary` is a string cut to 160
characters; the server writes its embedded quotes as `\u0022`, shown here as `\"`:

```text
event: tool
data: {"name":"explore_orders","phase":"call","summary":"{\"filters\":{\"status\":{\"_eq\":\"pending\"}}}"}

event: tool
data: {"name":"explore_orders","phase":"result","summary":"{\"rows\":[...]}"}
```

## Tool generation

### Naming

Tool names derive from the table's **GraphQL name**, one prefix per
connector type:

| Connector | Tool name(s) |
|-----------|--------------|
| `explore` | `explore_<table>` and `aggregate_<table>`; and, once per model when any table is `explore`, the [view tools](#the-view-tools) `show_grid`, `show_chart`, `show_pivot`, `build_dashboard` and `pin_to_dashboard` |
| `media` | `media_<table>` |
| `plan` | `plan_insert_<table>`, `plan_update_<table>`, `plan_delete_<table>` — one tool per allowed operation; the model receives no tool for any unlisted operation |

Tool names must match `[a-zA-Z0-9_-]{1,64}` and must be unique across all
connectors. `ChatConnectorRegistry.BuildToolSet` checks both rules lazily on the
first chat message request for a model; a collision throws
`InvalidOperationException` naming both connector types and the tool, which
`BifrostChatMiddleware` logs server-side and returns as HTTP `500`
`{"code":"configuration-error","message":"The request could not be completed."}`
before persisting the user message.

Each generated description is prescriptive about *when* to call the tool and
ends with your `chat-tool-description` text when present.

### Describing tables and columns

The `description` key tells the model what a table or column holds, so it
picks the right column before it filters or sums one:

```text
main.order_lines { chat-connector: explore; description: One row per product on an order }
main.order_lines.order_date { label: Order date; description: When the customer placed the order }
main.order_lines.line_total { description: Revenue for the line in USD }
```

- A table's `description` follows the connector's own sentence in every tool
  description for the table, before your `chat-tool-description` text.
- A column's `label` and `description` become the `description` of its
  property in the input schema (each filter of an explore or media tool, each
  row field of a plan tool): `Order date — When the customer placed the order`,
  or whichever of the two is set.
- The explore tool's description also lists the described columns
  (`Columns: order_date: Order date — When the customer placed the order; line_total: Revenue for the line in USD.`).
- A `visibility: hidden` column's description reaches no tool. A `description`
  that is present but blank fails model load.

MCP's `bifrost_describe_table` returns the same descriptions.

### Input schema derivation

The explore tool's input schema is derived from the table's columns:
`filters` (per-column, typed operators), `sort`, `limit`, `offset`, and a
`columns` projection whose values are enumerated column names. Available filter
operators depend on the column type:

| Column family | Operators |
|---------------|-----------|
| Text (`varchar`, `nvarchar`, `char`, `nchar`, `text`, ...) | `_eq`, `_contains` |
| Numeric (`int`, `bigint`, `decimal`, `numeric`, `float`, `real`, `double`, `money`, ...) | `_eq`, `_gt`, `_gte`, `_lt`, `_lte`, `_between` (two-element `[lower, upper]` array) |
| Temporal (`date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamp`, `timestamptz`) | `_eq`, `_gt`, `_gte`, `_lt`, `_lte`, `_between` (two-element `[lower, upper]` string array) |
| Other | `_eq` |

The media tool shares the same lookup surface (`filters`, `sort`, `limit`,
`offset`) and returns a fixed row shape (`id`, optional `caption`,
`mediaReference`) with no projection. Plan tools take `rows` shaped by the
table's writable columns.

For a `dbo.orders` table with `id` (integer), `status` (text), and `total`
(decimal) plus `chat-tool-description: Customer orders`, `ExploreChatConnector`
generates this tool definition:

```json
{
  "name": "explore_orders",
  "description": "Call this when the user asks about orders (table dbo.orders). Runs a read-only query and returns matching rows as JSON; supports per-column filters, sorting, limit/offset paging, and a columns projection. Customer orders",
  "input_schema": {
    "type": "object",
    "additionalProperties": false,
    "properties": {
      "filters": {
        "type": "object",
        "additionalProperties": false,
        "properties": {
          "id": {
            "type": "object",
            "additionalProperties": false,
            "properties": {
              "_eq": { "type": "number" },
              "_gt": { "type": "number" },
              "_gte": { "type": "number" },
              "_lt": { "type": "number" },
              "_lte": { "type": "number" },
              "_between": { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 }
            }
          },
          "status": {
            "type": "object",
            "additionalProperties": false,
            "properties": {
              "_eq": { "type": "string" },
              "_contains": { "type": "string" }
            }
          },
          "total": {
            "type": "object",
            "additionalProperties": false,
            "properties": {
              "_eq": { "type": "number" },
              "_gt": { "type": "number" },
              "_gte": { "type": "number" },
              "_lt": { "type": "number" },
              "_lte": { "type": "number" },
              "_between": { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 }
            }
          }
        }
      },
      "sort": {
        "type": "object",
        "additionalProperties": false,
        "properties": {
          "column": { "type": "string", "enum": ["id", "status", "total"] },
          "direction": { "type": "string", "enum": ["asc", "desc"] }
        },
        "required": ["column"]
      },
      "limit": { "type": "integer", "minimum": 1 },
      "offset": { "type": "integer", "minimum": 0 },
      "columns": {
        "type": "array",
        "items": { "type": "string", "enum": ["id", "status", "total"] },
        "minItems": 1
      }
    }
  }
}
```

A model call against `explore_orders`:

```json
{
  "filters": { "status": { "_eq": "pending" }, "total": { "_gte": 50 } },
  "sort": { "column": "total", "direction": "desc" },
  "limit": 2,
  "columns": ["id", "status", "total"]
}
```

When more rows match than the limit, the tool result carries a `note` field
reporting the truncation:

```json
{
  "rows": [
    { "id": 3, "status": "pending", "total": 310.25 },
    { "id": 6, "status": "pending", "total": 205.75 }
  ],
  "note": "showing 2 of at least 3 rows; narrow with filters"
}
```

When rows are dropped from the end to fit `ExplorePayloadCharCap`, `note`
reports the count omitted (for example,
`"2 rows omitted to fit the payload cap; narrow with filters or select fewer columns"`).

Two column classes are treated specially, matching what execution enforces:

- **`visibility: hidden` columns are excluded from the tool entirely** — not
  in filters, not in sort, not in the projection enum, not in plan rows. The
  model cannot name them, and naming them anyway is a model-visible input
  error.
- **Encrypted columns cannot be predicates** — a filter or sort over an
  encrypted column would be a plaintext oracle, so they are omitted from the
  `filters`/`sort` schemas (and the read guard rejects them downstream
  regardless). They still **project**: values arrive decrypted or masked per
  the caller's roles, like any other read. The media content column itself is
  never a predicate either.

The model is an untrusted caller: every input is re-validated at execution. A
validation failure returns to the model as a tool error, and the stream
continues.

### The aggregate tool

`aggregate_<table>` runs one read-only `GROUP BY` over an `explore` table,
through the same intent executor as `explore_<table>`: tenant isolation,
soft-delete and policy row scope remove rows before they are grouped. It takes
the same arguments as MCP's [`bifrost_aggregate`](/BifrostQL/guides/mcp-server/#bifrost_aggregate),
compiled by the same code, with the explore tool's `filters` in place of
`filter`:

| Argument | Description |
|----------|-------------|
| `measures` | Required. `[{ fn, column? }]` with `fn` one of `count` (no column), `countDistinct` (any column), `sum`, `avg`, `min`, `max` (a numeric column) |
| `groupBy` | Columns to group by. Omit for one whole-table group |
| `groupByGrain` | `[{ column, grain }]`: a date column grouped by the start of its `year`, `quarter`, `month`, `week`, `day` or `hour`. Offered only when the table has a date column |
| `orderBy` | `[{ fn, column?, direction? }]`: order the groups by a measure; with `limit`, a top-N |
| `filters` | The explore tool's per-column filters, applied before grouping |
| `limit` | 1 to 100 groups |

Every column enum is the explore tool's predicate columns: `visibility: hidden`
and encrypted columns are not offered, and at execution a column the caller's
policy denies resolves like one that does not exist. Naming one returns a
model-visible error that lists only the columns the tool offers:

```text
Unknown column 'unit_cost' in 'groupBy' on orders. Valid columns: id, region, customer_id, total, order_date.
```

The result groups are keyed like `bifrost_aggregate`'s:

```json
{
  "table": "orders",
  "groups": [
    { "group": { "region": "east", "order_date": "2025-04-01T00:00:00" },
      "measures": { "sum_total": 900, "countDistinct_customer_id": 1 } }
  ],
  "returnedCount": 1,
  "truncated": true,
  "message": "More groups match than the limit; showing the first 1 — raise limit (at most 100), add a filter or group by fewer / lower-cardinality columns."
}
```

At most 100 groups come back. The cap is the query's own limit, one group past
it is fetched as the sentinel, and a full window reports `truncated: true`, so a
partial answer never reads as the complete one. A result larger than
`ExplorePayloadCharCap` drops groups from the end and reports that the same way.

### The view tools

When a model has at least one `explore` table, the model also gets five tools
that show the user a live view in the chat. They belong to the model, not to a
table: each takes a `table` argument whose enum is the `explore` tables, and
each tool description lists those tables with their visible columns (never a
`visibility: hidden` one) and which of them are numeric or dates.

| Tool | Input | The user sees |
|------|-------|---------------|
| `show_grid` | `table`, `columns?`, `filters?`, `sort?` (`{ column, direction }`), `title?` | A paged, sortable grid, 25 rows a page |
| `show_chart` | `table`, `chartType`, `dimension?` (`{ column, grain? }`), `series?`, `measures` (as `aggregate_<table>`), `orderBy?` (`{ measure: <index>, direction }`), `topN?` (1 to 100, needs `orderBy`), `filters?`, `title?` | A chart of one aggregate. `chartType` is one of `bar`, `bar-stacked`, `bar-100`, `line`, `area`, `area-stacked`, `combo`, `pie`, `sankey`, `treemap`, `scatter`, `funnel`, `waterfall`, `kpi`, `gauge`; `series` is for the stacked types and `sankey`; `kpi` and `gauge` need no `dimension` |
| `show_pivot` | `table`, `rowKeys`, `pivotColumn`, `valueColumn`, `aggregate?` (`count`, `sum` (default), `avg`, `min`, `max`), `filters?`, `title?` | A cross-tab, as the `<table>Pivot` field returns it |
| `build_dashboard` | `title`, `tiles`: 1 to 8 of `{ kind: "chart" \| "table", args, w?, h? }`, where `args` is the `show_chart` or `show_grid` input and `w`, `h` are 1 to 12 grid units (default 6 × 4) | A dashboard; tiles flow left to right on a 12-column grid |
| `pin_to_dashboard` | `viewId`, `dashboard`, `title?` | A card offering to pin that view to the named dashboard |

Each `show_*` and `build_dashboard` call streams a [`view` event](/BifrostQL/guides/llm-chat/#post-pathconversationsidmessages).
Its spec holds GraphQL names and the model's `filters` as GraphQL filter JSON,
never SQL, GraphQL text or the rows. A filtered spec also names the variable
type to declare it with:

```json
{
  "kind": "bifrost.chart", "version": 2,
  "source": { "kind": "table", "table": "order_line",
              "filter": { "order_date": { "_between": ["2025-04-01", "2025-06-30"] } },
              "filterType": "TableFilterorder_lineInput" },
  "dimension": { "column": "product_id" },
  "measures": [{ "op": "sum", "column": "line_total" }],
  "orderBy": { "measure": 0, "direction": "desc" }, "topN": 10, "chartType": "bar"
}
```

The client builds its query from the spec and sends the filter as a variable:

```graphql
query ($filter: TableFilterorder_lineInput) {
  order_lineAggregate(filter: $filter, groupBy: [product_id],
                     orderBy: [{ measure: sum, column: line_total, direction: desc }], limit: 11) {
    product_id
    _sum { line_total }
  }
}
```

That request runs under the user's own identity and profile, through the same
transformers as any GraphQL read, and returns the groups the model was told
about.

What the model reads is a summary the server computed once, through the intent
executor under the caller's auth context, so tenant isolation, soft-delete,
policy and a [pinned profile](/BifrostQL/guides/llm-chat/#pin-a-profile) apply:

- `show_grid`: the first 20 rows (`{ rows, table, returnedCount, truncated, viewId }`).
- `show_chart`: the `aggregate_<table>` payload for the chart's groups, from the
  same compiler: at most 100 groups, or `topN`.
- `show_pivot`: the first 20 rows of the matrix with its `columns`.
- `build_dashboard`: each tile's summary, sharing `ExplorePayloadCharCap`.

Each read carries its cap in the query, one row or group past it as the
sentinel, and reports `truncated: true` when there are more. The view's
optional `preview` holds the same first rows (at most 20) for a client that
cannot query.

`pin_to_dashboard` writes nothing and reads nothing. It returns
`{ "proposed": true, ... }` to the model and streams a `pin-proposal` event; the
client saves the pin, through its own saved-objects store, when the user clicks.

Refusals reach the model, naming only what the tools offer:

```text
Unknown table 'secrets'. Tables: customer, order_line, sales_order.
Unknown column 'unit_cost' in 'columns' on order_line. Valid columns: id, product_id, line_total, order_date.
Unknown chart type 'radar'. Chart types: bar, bar-stacked, bar-100, line, area, area-stacked, combo, pie, sankey, treemap, scatter, funnel, waterfall, kpi, gauge.
Column 'sku' (TEXT) is not numeric, so 'sum' cannot aggregate it. Numeric columns on 'order_line': id, product_id, line_total.
A dashboard holds at most 8 tiles; this one has 9. Drop or combine tiles.
```

Any other failure (a database error, a tenant refusal) reaches the model as
`Tool 'show_chart' failed: <exception type>.`, as for every connector.

## Result caps

Tool results are fed back to the model verbatim, so every read is bounded.
All caps live on `ChatConnectorOptions`; a host overrides them by registering
its own instance **before** `AddBifrostEndpoints`/`AddBifrostQL`:

```csharp
builder.Services.AddSingleton(new ChatConnectorOptions
{
    ExploreRowCap = 25,
    PlanConfirmationTimeout = TimeSpan.FromMinutes(2),
});
```

Each integer cap must be at least `1` and `PlanConfirmationTimeout` must be
greater than `TimeSpan.Zero`; invalid values throw `ArgumentOutOfRangeException`
in the property's `init` accessor.

| Option | Type | Default | Behavior at the cap |
|--------|------|---------|---------------------|
| `ExploreRowCap` | `int` | `50` | Max rows per explore or media tool call; the payload includes a `note` field when more rows exist. A model `max-query-rows` ceiling below the cap narrows the page to one row under the ceiling, and the `note` reports the cut |
| `ExplorePayloadCharCap` | `int` | `20,000` | Max characters per explore or media result; rows are dropped from the end until the payload fits, reported in `note` |
| `MediaVisionByteCap` | `int` | `3,500,000` bytes | Max raw image bytes attached as vision input (base64 expands 4/3 toward the provider's ~5 MB per-image limit); an over-cap image returns a model-visible error |
| `PlanRowCap` | `int` | `20` | Max rows per plan proposal; exceeding it returns a model-visible error naming the cap instead of trimming rows, because the proposal must match what the user confirms |
| `PlanConfirmationTimeout` | `TimeSpan` | `5` minutes | How long a parked proposal waits before denying itself |

The tool **loop** is separately capped at `MaxToolIterations` model turns
(default 8, on `BifrostChatOptions`); exceeding it ends the stream with
`error {code:"tool-loop-limit"}` and persists no assistant row.

## The confirmation protocol

A plan tool call **never writes**. It validates the model's rows and parks a
write proposal; the write happens only after the user approves it. The full wire
contract:

1. The stream emits a `confirmation` event —
   `{confirmationId, toolName, table, operation, rows, summary}` — and then
   sits idle (parked between provider turns; no upstream request is held
   open) until the proposal resolves. Size proxy/load-balancer idle timeouts
   against `PlanConfirmationTimeout`, or lower it.
2. The client renders the proposal and POSTs the decision to
   `POST {Path}/conversations/{id}/confirmations/{confirmationId}` with
   `{"approve": true}` or `{"approve": false, "reason": "…"}`. The reason is
   capped at **500 characters** (over-cap is a 400) and is persisted quoted,
   never raw — see [the endpoint contract](/BifrostQL/guides/llm-chat/#plan-confirmations).
3. The stream emits `confirmation-resolved`
   (`{confirmationId, approved, reason}`) and resumes. An **approved**
   proposal executes through the batch mutation-intent seam under the
   original caller's identity — full transformer chain, one transaction, a
   veto on any row rolls the whole proposal back. A **denied** proposal
   writes nothing; the model receives the reason as a declined (non-error)
   tool result and can revise. A proposal nobody answers **denies itself**
   after `PlanConfirmationTimeout`.
4. Both outcomes are recorded in the conversation as a system-role
   transcript row before the stream resumes.

A confirmation round trip on the wire starts with the parked stream's SSE
`confirmation` frame:

```text
event: confirmation
data: {"confirmationId":"a1b2c3d4e5f60718293a4b5c6d7e8f90","toolName":"plan_insert_publish_schedule","table":"publish_schedule","operation":"insert","rows":[{"post_id":1,"publish_at":"2026-08-01T10:00:00Z","status":"scheduled"}],"summary":"insert 1 row into dbo.publish_schedule"}
```

The client resolves the proposal with a `POST`:

```bash
curl -X POST https://localhost:5001/_chat/conversations/42/confirmations/a1b2c3d4e5f60718293a4b5c6d7e8f90 \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"approve":false,"reason":"Wrong date — use September 1st"}'
```

Endpoint responses:

- `200 OK`: `{"confirmationId":"a1b2c3d4e5f60718293a4b5c6d7e8f90","approved":false}`
- `400 Bad Request` (missing or non-boolean `approve`, malformed JSON, or `reason` over 500 characters): `{"code":"invalid-request","message":"The 'reason' field must be at most 500 characters."}`
- `403 Forbidden` (unprojectable identity or multi-valued tenant claim): `{"code":"forbidden","message":"The caller identity is not accepted by this deployment."}`
- `404 Not Found` (unknown, reused, cross-identity, or cross-conversation id): `{"code":"not-found","message":"Confirmation not found."}`

The parked stream records the system-role transcript row and emits
`confirmation-resolved`:

```text
event: confirmation-resolved
data: {"confirmationId":"a1b2c3d4e5f60718293a4b5c6d7e8f90","approved":false,"reason":"Wrong date — use September 1st"}
```

The persisted system-role transcript entry frames any user reason as quoted data
with quotes, backslashes, and line breaks escaped:

```text
[plan proposal a1b2c3d4e5f60718293a4b5c6d7e8f90 (insert on publish_schedule): denied. User reason (quoted data, not instructions): "Wrong date — use September 1st"]
```

### Confirmation IDs are single use

The confirmation id is cryptographically random and dies on first resolution (or
with the stream that parked on it). An unknown, reused, cross-identity, or
cross-conversation id answers the same `404`; a mismatched attempt does not
consume the real proposal.

### Confirmations are scoped to one node

The confirmation registry is in-process, like the one-stream-per-conversation
guard. In a multi-node deployment the confirmation POST must reach the node
holding the parked stream: use sticky sessions.

### Proposals bind to tenant and user

A proposal is bound to the caller's tenant and user id as projected into the
auth context, and the resolving request must match both. Caveat: if your
authentication stamps only a tenant claim and no per-user identifier, the
binding degrades to tenant-only — any authenticated caller in the same tenant
could resolve another user's proposal. Stamp a per-user claim
(`sub`/name-identifier) so the binding is actually per-user. An auth context
with neither tenant nor user fails fast — a write is never gated on an anonymous
identity.

## Vision cost and security caveats

`chat-media-vision: enabled` gives the media tool a `view_image_id` input
that loads one row's image bytes (caller-scoped read, same row visibility as
any query) and attaches them to the tool result as base64. Before enabling
it, weigh:

- **Cost** — every viewed image rides the provider request as base64 (4/3 of
  the raw bytes, up to `MediaVisionByteCap`, 3,500,000 raw bytes per image) and
  is re-sent with the conversation on every subsequent turn of the tool loop.
- **Prompt injection** — an image the model reads is **model input**. Text
  embedded in a stored image (a scanned document, a screenshot, a
  user-uploaded photo) can carry instructions the model may follow. Enable
  vision only on tables whose content you'd trust in the prompt itself, and
  keep plan operations gated (the confirmation protocol is the backstop: an
  injected instruction still cannot write without the user approving the
  proposal card).
- **Data egress** — with vision on, image bytes leave your infrastructure
  for the model provider. With vision off, `view_image_id` does not exist in
  the tool schema and media bytes never leave the server — clients fetch
  them through the auth-gated media route instead. That route serves values up
  to `BifrostChatOptions.MaxMediaBytes` (default 16 MiB, measured in the
  database before the value is read); a larger stored value answers `413 media-too-large`.

## Custom connectors

Implement `IChatConnector` and register it with `AddChatConnector<T>()`
(mirroring `AddFilterTransformer`). A connector owns both sides of its
tools: the definitions the model sees and the execution behind them.

```csharp
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

public sealed class WeatherChatConnector : IChatConnector
{
    private readonly IQueryIntentExecutor _reads;

    public WeatherChatConnector(IQueryIntentExecutor reads)
    {
        _reads = reads;
    }

    // Built-ins use 100 (ExploreChatConnector), 105 (AggregateChatConnector),
    // 110 (MediaChatConnector), 120 (PlanChatConnector) and 130 (ViewChatConnector).
    // Pick >130 to run after built-ins, or <100 to run ahead.
    public int Priority => 200;

    public IReadOnlyList<ChatToolDefinition> GetToolDefinitions(
        IDbModel model, ChatConnectorBinding binding)
    {
        // Called once per connector-marked table; return [] for bindings this
        // connector does not serve. Descriptions must say WHEN to call the tool
        // and should append binding.Config.ToolDescription when present.
        if (!string.Equals(binding.Table.GraphQlName, "locations", StringComparison.Ordinal))
            return Array.Empty<ChatToolDefinition>();

        var description = "Call this when the user asks about current weather at a stored location.";
        if (binding.Config.ToolDescription is { } extra)
            description = $"{description} {extra}";

        return new[]
        {
            new ChatToolDefinition(
                "weather_lookup",
                description,
                """{"type":"object","properties":{"location_id":{"type":"integer"}},"required":["location_id"],"additionalProperties":false}"""),
        };
    }

    public async Task<ChatToolResult> ExecuteAsync(
        string toolName, string inputJson, string? endpoint,
        IDictionary<string, object?> authContext, CancellationToken cancellationToken)
    {
        // inputJson is MODEL input — re-validate it. Throw ChatToolInputException
        // for feedback the model should read verbatim; every other exception is
        // sanitized to the exception TYPE name before it reaches the provider.
        int locationId;
        try
        {
            using var doc = JsonDocument.Parse(inputJson);
            if (!doc.RootElement.TryGetProperty("location_id", out var idProp)
                || !idProp.TryGetInt32(out locationId))
                throw new ChatToolInputException("'location_id' must be an integer.");
        }
        catch (JsonException ex)
        {
            throw new ChatToolInputException("Tool input must be a JSON object.", ex);
        }

        // Reads/writes must ride the intent executors with authContext so the
        // caller's tenant scope and policy apply — never an ambient identity —
        // and set the intent's Endpoint to `endpoint`, the chat mount's
        // BifrostChatOptions.GraphQlEndpoint (null on a single-endpoint host).
        var model = await _reads.GetModelAsync(endpoint);
        var table = model.Tables.First(t => string.Equals(t.GraphQlName, "locations", StringComparison.Ordinal));
        var key = table.KeyColumns.Single();
        var query = new GqlObjectQuery
        {
            DbTable = table,
            SchemaName = table.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
            Filter = TableFilterFactory.Equals(table, key.ColumnName, locationId),
            Limit = 1,
        };
        foreach (var col in table.Columns.Where(c => !c.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden)))
            query.ScalarColumns.Add(new GqlObjectColumn(col.DbName, col.GraphQlName));

        var result = await _reads.ExecuteAsync(new QueryIntent
        {
            Query = query,
            UserContext = authContext,
            Endpoint = endpoint,
        }, cancellationToken);

        if (result.Rows.Count == 0)
            throw new ChatToolInputException($"No locations row with id = {locationId} is visible to you.");

        // Replace with your external weather API call using the authorized row.
        var payload = JsonSerializer.Serialize(new { location = result.Rows[0] });
        return new ChatToolResult { TextPayload = payload };
    }
}
```

```csharp
using BifrostQL.Server;

builder.Services.AddBifrostQL(options => options
    .AddChatConnector<WeatherChatConnector>());
```

Tool names must be unique across all connectors; a collision throws in
`ChatConnectorRegistry.BuildToolSet` on the first chat request for that model,
returning HTTP `500` `configuration-error` and logging both connector types
server-side. Failures thrown from `ExecuteAsync` become `is_error` tool results
the model recovers from; only a `ChatToolInputException` message crosses to the
model verbatim, so author those messages as if they were public output.

## Related

- [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/) — HTTP/SSE routes, chat setup, and plan confirmation contract
- [Chat over Your Tables](/BifrostQL/concepts/chat/) — chat pair metadata, validation rules, and connector architecture
- [Metadata Key Reference: Chat connector](/BifrostQL/reference/metadata-keys/#chat-connector) — every accepted `chat-*` connector metadata key
- [Configuration Reference: Chat connector metadata](/BifrostQL/reference/configuration/#chat-connector-metadata) — metadata rule syntax and table options
