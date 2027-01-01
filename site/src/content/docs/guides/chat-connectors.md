---
title: "Chat Connectors: Expose SQL Tables as Chat Tools"
description: "Expose SQL tables as read, media, view, and human-confirmed write tools for the chat endpoint in BifrostQL, or add a custom IChatConnector."
---

Suppose you already have the [LLM chat endpoint](/BifrostQL/guides/llm-chat/) running on the `shop` database, and you want the model to look up `orders`, show product photos, or draft support `tickets` without hand-writing a tool wrapper for each table. Adding one `chat-connector` metadata line per table turns that table into built-in tools that run under the caller's own permissions, while every other table stays off limits.

Read [Chat over Your Tables](/BifrostQL/concepts/chat/#chat-connectors) for the architecture, or use the [MCP Server guide](/BifrostQL/guides/mcp-server/) if you'd rather let an external AI client like Claude Desktop query your database directly. A runnable demo with all three connector types lives in `examples/chat`.

Pick the connector type that matches what you want the model to do:

- **Read rows, totals, charts, and grids**: Use [`explore`](#explore-read-aggregate-and-view-tables) for read-only lookups, `GROUP BY` summaries, and live views.
- **Show pictures and files**: Use [`media`](#media-images-and-files) to serve stored images or URLs inline, with optional vision lookup for binary images.
- **Propose changes a user must approve**: Use [`plan`](#plan-human-confirmed-writes) to draft `insert`, `update`, and `delete` batches that wait for confirmation before writing.
- **Call your own API or logic**: Write a [custom connector](#custom-connectors) by implementing `IChatConnector`.

One table can combine built-in connector types in a comma list, such as `chat-connector: explore,media` or `chat-connector: explore,plan`.

## Expose your first table

Set up `UseBifrostChat` with your conversations table, messages table, and completion API key first ([Enable the endpoints](/BifrostQL/guides/llm-chat/#enable-the-endpoints)).

Add `dbo.orders` to `BifrostQL:Metadata` in `appsettings.json`, or to `endpoint.Metadata` if you configure `AddBifrostEndpoints` in code. Keep your tenant rule on the same line:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { tenant-filter: region; chat-connector: explore }"
    ]
  }
}
```

The `chat-connector` opt-in doesn't scope rows on its own; `tenant-filter: region` is what limits each caller to their own region. Any table without `chat-connector` stays invisible to the built-in connectors' tools. Leave `chat-connector` off your `messages` table too, because exposing `messages` through `explore` would let a caller's questions read every conversation in the tenant instead of only the open one. A connector table must be published (no `visibility: hidden`) and can't be a history-storage table where another table's past row versions are written (see [Temporal Change History](/BifrostQL/concepts/temporal-history/)). A connector table can still have change history enabled to track edits to its own rows.

Start the host, then create a conversation with a bearer token whose `bifrost:tenant` claim is `west` (`$TOKEN`; see the token recipe in [Enable the endpoints](/BifrostQL/guides/llm-chat/#enable-the-endpoints)). That claim is what `tenant-filter: region` compares against `orders.region`:

```bash
curl -X POST http://localhost:5000/_chat/conversations \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{}'
```

The endpoint returns the new conversation ID:

```json
{
  "id": 1
}
```

Now post a question using that ID. Pass `-N` so `curl` prints Server-Sent Events (SSE) as they arrive instead of buffering the stream:

```bash
curl -N -X POST http://localhost:5000/_chat/conversations/1/messages \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"content":"Which orders are still open?"}'
```

When the model calls `explore_orders`, you'll see `tool` events alongside the streamed `delta` answer. Here's a shortened example of the stream shape. Event order and assistant wording differ from run to run, while the rows come from your database. Any `summary` longer than 160 characters is cut and ends in an ellipsis (`…`):

```text
event: message-accepted
data: {"userMessageId":1,"conversationId":1}

event: tool
data: {"name":"explore_orders","phase":"call","summary":"{\"filters\":{\"status\":{\"_eq\":\"open\"}}}"}

event: tool
data: {"name":"explore_orders","phase":"result","summary":"{\"rows\":[{\"id\":1,\"customer_id\":1,\"region\":\"west\",\"status\":\"open\"},{\"id\":4,\"customer_id\":1,\"region\":\"west\",\"status\":\"open\"}]}"}

event: delta
data: {"text":"You have two open orders: order 1 and order 4."}

event: done
data: {"assistantMessageId":2,"stopReason":"complete"}
```

On the wire, the server writes a quote inside a `summary` string as `\u0022`, which is the same character to any JSON parser.

With `tenant-filter: region` on `dbo.orders`, a `west` token sees orders `1` and `4`, while an `east` token running the same query sees only order `5`. Because the model chooses its own tools and phrasing on every turn, check the `tool` events to confirm which query actually ran.

### If something fails

- **No `tool` event appears**: First check that `dbo.orders` has `chat-connector: explore` in `appsettings.json` and isn't `visibility: hidden` (a missing `chat-connector` line is valid configuration, so `bifrost config-validate` can't find it). Next confirm that your host uses the real completion service, because the echo class from the chat guide never calls tools. If both are in place, ask more directly or sharpen `chat-tool-description`, because the model chooses whether to call a tool. Broken rules show up as HTTP `500` `configuration-error` instead of a quiet stream.
- **HTTP `500` with `configuration-error`**: Invalid `chat-*` metadata leaves the host running instead of stopping startup. The host logs the exact rule failure, answers GraphQL requests with `"The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem."`, and answers chat requests with HTTP `500` `{"code":"configuration-error","message":"The request could not be completed."}`. Run `bifrost config-validate --config appsettings.json` to check the rules in `appsettings.json` (the command reads `bifrostql.json` unless told otherwise; add `--connection-string "..."` to check against the database).
- **Empty model answer**: If the provider finishes without returning text, the stream ends with `error` (`{"code":"provider-error","message":"The model returned an empty answer.","retryable":true}`) and stores no assistant row. When a write was already approved during that turn, `retryable` is `false`.

## How the caller's rules apply

Every built-in connector read and write runs under the caller's own sign-in through the same execution pipeline as GraphQL. Tenant isolation (`tenant-filter`), row and column policies, field encryption (`encrypt`), soft-delete filters, and change history apply automatically on every built-in tool call.

Because the model's arguments are untrusted input, BifrostQL re-validates every built-in tool call on the server before running a query or building a proposal. Validation errors go back to the model as tool errors so it can retry without ending the stream. (If you build a [custom connector](#custom-connectors), your code handles those checks itself.)

## Explore: read, aggregate, and view tables

Any published table qualifies for `explore` with no extra metadata keys:

```text
dbo.orders   { tenant-filter: region; chat-connector: explore;
               chat-tool-description: Customer orders }
dbo.products { chat-connector: explore,media; chat-media-column: image;
               chat-media-caption: caption }
```

### Seven tools from one explore rule

Adding `explore` to a table gives the model seven tools that can work with it:

- `explore_<table>` runs a read-only row lookup with per-column filters, sorting, `limit` and `offset` paging, and a `columns` projection.
- `aggregate_<table>` runs a `GROUP BY` summary in the database so the model can count, total, average, and rank rows instead of trying to add up 50 rows from `explore`.
- `show_grid`, `show_chart`, `show_pivot`, `build_dashboard`, and `pin_to_dashboard` are the five [view tools](#the-view-tools).

### Paging and sorting orders with `explore_orders`

Here's a paged, sorted call against `explore_orders`:

```json
{
  "limit": 1,
  "sort": { "column": "id", "direction": "desc" },
  "columns": ["id", "status"]
}
```

When more rows match than the requested `limit` (or `ExploreRowCap`, default 50), the result includes a `note` so the model knows the list is partial:

```json
{
  "rows": [
    { "id": 4, "status": "open" }
  ],
  "note": "showing 1 of at least 2 rows; narrow with filters"
}
```

A `max-query-rows` ceiling on the table can make a result shorter than the `limit` asked for, and `note` still reports that more rows match.

If rows are dropped from the end to fit under `ExplorePayloadCharCap` (default 20,000 characters), `note` reports how many were cut, such as `"2 rows omitted to fit the payload cap; narrow with filters or select fewer columns"`.

### Explore column exclusions and validation

`explore_<table>` and `aggregate_<table>` are read-only and leave restricted columns out of their tool schemas and execution:

- **Hidden columns**: Columns marked `visibility: hidden` never appear in `filters`, `sort`, or `columns`. Naming a hidden, policy-denied, or unknown column returns a tool error listing only the valid columns:

  ```text
  Unknown column 'nope' in 'columns' on orders. Valid columns: id, customer_id, region, status.
  ```

- **Binary columns**: Binary types (`binary`, `varbinary`, `image`, `blob`, `tinyblob`, `mediumblob`, `longblob`, `bytea`) are never offered or returned by `explore`, `aggregate`, or view tools. Requesting one returns `Column 'receipt' cannot be used in 'columns'; it holds binary data.` Use a `media` connector for binary content instead.
- **Encrypted columns**: Filtering or sorting an encrypted column would let a caller probe or narrow down encrypted values without decrypting them, so `encrypt` columns stay out of `filters` and `sort` (`Column 'x' cannot be used in 'filters'; it is encrypted.`).
- **Strict arguments and operators**: Unknown arguments return `Unknown argument 'x'. Valid arguments: filters, sort, limit, offset, columns.` Mismatched filter operators return errors such as `Operator '_gt' is not valid for column 'status'. Valid operators: _eq, _contains.`

Filter operators depend on each column's SQL type:

| Column family | Operators |
|---------------|-----------|
| Text (`varchar`, `nvarchar`, `char`, `nchar`, `text`, and similar) | `_eq`, `_contains` |
| Numeric (`int`, `bigint`, `decimal`, `numeric`, `float`, `real`, `double`, `money`, and similar) | `_eq`, `_gt`, `_gte`, `_lt`, `_lte`, `_between` (`[lower, upper]` numbers) |
| Temporal (`date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `timestamp`, `timestamptz`, `timestamp with time zone`, `timestamp without time zone`) | `_eq`, `_gt`, `_gte`, `_lt`, `_lte`, `_between` (`[lower, upper]` strings) |
| Other | `_eq` |

See [Generated explore tool schema](#generated-explore-tool-schema) in Reference for the full JSON schema generated for `explore_orders`.

### The aggregate tool

`aggregate_<table>` runs one read-only `GROUP BY` over an `explore` table under the caller's auth context, so tenant isolation, soft-delete, and row policies remove rows before grouping. It takes the same arguments as MCP's [`bifrost_aggregate`](/BifrostQL/guides/mcp-server/#bifrost_aggregate), using `filters` in place of `filter`:

| Argument | What it does |
|----------|--------------|
| `measures` | Required array of `{ fn, column? }` items: `count` takes no column, `countDistinct` takes any valid column, and `sum`, `avg`, `min`, and `max` take a numeric column. |
| `groupBy` | Columns to group by; omit for one whole-table group. |
| `groupByGrain` | Array of `{ column, grain }` items bucketing a date column by `year`, `quarter`, `month`, `week`, `day`, or `hour` (offered only when the table has a date column). |
| `orderBy` | Array of `{ fn, column?, direction? }` items sorting groups by a measure; pair with `limit` for top-N queries. |
| `filters` | Per-column filter object matching `explore_<table>`, applied before grouping. |
| `limit` | Integer from `1` to `100` capping how many groups come back. |

Counting `orders` by `status`:

```json
{
  "measures": [{ "fn": "count" }],
  "groupBy": ["status"]
}
```

A `west` caller gets:

```json
{
  "table": "orders",
  "groups": [
    { "group": { "status": "open" }, "measures": { "count": 2 } },
    { "group": { "status": "shipped" }, "measures": { "count": 1 } }
  ],
  "returnedCount": 2,
  "truncated": false
}
```

When more groups exist than `limit` (at most 100), BifrostQL fetches one extra group past the limit to detect truncation and sets `truncated: true`. Calling the same query with `"limit": 1` returns:

```json
{
  "table": "orders",
  "groups": [
    { "group": { "status": "open" }, "measures": { "count": 2 } }
  ],
  "returnedCount": 1,
  "truncated": true,
  "message": "More groups match than the limit; showing the first 1 — raise limit (at most 100), add a filter or group by fewer / lower-cardinality columns."
}
```

If the JSON payload exceeds `ExplorePayloadCharCap`, groups are dropped from the end and reported as truncated the same way. Hidden, encrypted, and binary columns stay out of every column enum, and a column denied by policy returns the same unknown-column error as `explore_<table>`.

### The view tools

Whenever a database has at least one `explore` table, BifrostQL registers one shared set of five view tools for the whole database rather than one set per table. Their descriptions list your `explore` tables, their visible non-binary columns, and which columns are numeric or dates.

| Tool | What the user sees | Main inputs |
|------|--------------------|-------------|
| `show_grid` | Paged, sortable data grid at 25 rows per page. | `table`, optional `columns`, `filters`, `sort` (`{ column, direction }`), `title` |
| `show_chart` | Live chart backed by one aggregate query. | `table`, `chartType`, `measures`, optional `dimension`, `series`, `orderBy`, `topN`, `filters`, `title` |
| `show_pivot` | Cross-tab matrix matching the `<table>Pivot` GraphQL field. | `table`, `rowKeys`, `pivotColumn`, `valueColumn`, optional `aggregate` (`count`, `sum` default, `avg`, `min`, `max`), `filters`, `title` |
| `build_dashboard` | 12-column dashboard layout of charts and grids. | `title`, `tiles` (1 to 8 items) |
| `pin_to_dashboard` | Card offering to pin an existing view to a dashboard. | `viewId`, `dashboard`, optional `title` |

For `show_chart`, use `dimension` (`{ column, grain? }`) for the category axis (`kpi` and `gauge` need none), `series` for stacked charts and `sankey`, and `orderBy` (`{ measure: <index>, direction }`) with `topN` (1 to 100) for a top-N chart. For `build_dashboard`, each tile is `{ kind: "chart" | "table", args, w?, h? }`, where `args` matches `show_chart` or `show_grid`, and `w` and `h` are 1 to 12 grid units (default 6 by 4) flowing left to right on a 12-column grid.

Calling `show_grid` on `orders` with `{"table":"orders","filters":{"status":{"_eq":"open"}}}` emits a [`view` event](/BifrostQL/guides/llm-chat/#post-pathconversationsidmessages). Its `spec` carries GraphQL names and filter JSON (plus `filterType` when filtered), never raw SQL, GraphQL query text, or full result sets:

```json
{
  "viewId": "v_603a7beac82f191a7b54333c02f3158f",
  "toolName": "show_grid",
  "kind": "grid",
  "title": "orders",
  "spec": {
    "table": "orders",
    "columns": ["id", "customer_id", "region", "status"],
    "filter": { "status": { "_eq": "open" } },
    "filterType": "TableFilterordersInput",
    "pageSize": 25
  },
  "preview": {
    "columns": ["id", "customer_id", "region", "status"],
    "rows": [[1, 1, "west", "open"], [4, 1, "west", "open"]],
    "truncated": false
  }
}
```

Similarly, `show_chart` emits a `view` event whose `spec` nests the table and filter inside `spec.source`. For a chart (or pivot), the filter lives at `spec.source.filter` and its GraphQL input type at `spec.source.filterType`; `spec.filter` and `spec.filterType` are only for a grid. Here's the `view` event in short form for a top-10 bar chart of `products` with a price above 50:

```json
{
  "viewId": "v_dce60ca034b5ff52c9f3ece0e23a4f2a",
  "toolName": "show_chart",
  "kind": "chart",
  "title": "Sum of price by name",
  "spec": {
    "kind": "bifrost.chart",
    "version": 2,
    "source": {
      "kind": "table",
      "table": "products",
      "filter": { "price": { "_gt": 50 } },
      "filterType": "TableFilterproductsInput"
    },
    "dimension": { "column": "name" },
    "measures": [{ "op": "sum", "column": "price" }],
    "orderBy": { "measure": 0, "direction": "desc" },
    "topN": 10,
    "chartType": "bar"
  },
  "preview": {
    "columns": ["name", "sum:price"],
    "rows": [["Trail tent", 249], ["Camp stove", 64.5]],
    "truncated": false
  }
}
```

Your client turns that `spec` into a GraphQL query using `spec.source.filter` (as `$filter`) and `spec.source.filterType`. It asks for `limit: 11` so it can show the first ten groups and use an eleventh only to tell that more exist:

```graphql
query ($filter: TableFilterproductsInput) {
  productsAggregate(
    filter: $filter,
    groupBy: [name],
    orderBy: [{ measure: sum, column: price, direction: desc }],
    limit: 11
  ) {
    name
    _sum { price }
  }
}
```

With `$filter` set to `{"price":{"_gt":50}}`, `/graphql` returns the two matching groups:

```json
{
  "data": {
    "productsAggregate": [
      { "name": "Trail tent", "_sum": { "price": "249.00" } },
      { "name": "Camp stove", "_sum": { "price": "64.50" } }
    ]
  }
}
```

The client's live `/graphql` query and the server's summary for the model are two separate reads. A [pinned profile](/BifrostQL/guides/llm-chat/#pin-a-profile) (a server-side metadata overlay that narrows what chat can see) covers the chat endpoint's own requests, including that summary. Your client's `/graphql` request runs under the user's sign-in and has to select a profile itself if you want one there; pinning `chat.Profile` doesn't change `/graphql`.

So the model doesn't receive full datasets, BifrostQL computes one short, capped summary on the server with fixed view limits and sets `truncated: true` when more data exists:

- `show_grid` returns up to the first 20 rows (`{ rows, table, returnedCount, truncated, viewId }`), even though the live grid pages at 25 rows per page (`pageSize: 25`). Neither 20 nor 25 is configurable on `ChatConnectorOptions`. The optional `preview` on the `view` event holds those same first rows (at most 20) for clients that don't query GraphQL.
- `show_chart` returns the `aggregate_<table>` result for the chart's groups (at most 100 groups, or `topN`).
- `show_pivot` returns up to the first 20 rows of the cross-tab matrix and its `columns`.
- `build_dashboard` returns each tile's summary, sharing `ExplorePayloadCharCap`.

`pin_to_dashboard` neither reads nor writes the database. It accepts only a `viewId` from a view already shown in the same conversation (`No view in this conversation has that viewId. Show the view again and use the viewId the tool returns.`). Because shown views live in server memory, a restart clears them and the model has to show the view again before pinning. When accepted, the tool returns `{"proposed": true, ...}` and emits a `pin-proposal` event so your client can ask the user and save the pin on their click.

Invalid columns return the same unknown-column error as `explore_<table>`. Other invalid view inputs return errors naming only what the database model offers, including all 15 supported chart types:

```text
Unknown table 'secrets'. Tables: orders, products.
Unknown chart type 'radar'. Chart types: bar, bar-stacked, bar-100, line, area, area-stacked, combo, pie, sankey, treemap, scatter, funnel, waterfall, kpi, gauge.
A dashboard holds at most 8 tiles; this one has 9. Drop or combine tiles.
```

Requesting `sum`, `avg`, `min`, or `max` on a non-numeric column returns an error listing that table's numeric columns. Any unexpected failure (such as a database error or tenant refusal) reaches the model as `Tool '<name>' failed: <ExceptionType>.`, as for every connector.

## Media: images and files

Add `media` to expose an image or file column from a table:

```text
dbo.orders   { tenant-filter: region; chat-connector: explore,media;
               chat-media-column: receipt }

dbo.products { chat-connector: media; chat-media-column: image;
               chat-media-caption: caption }
```

BifrostQL checks four rules when loading a `media` table:

- The table needs a single-column primary key, because `bifrost-media://<table>/<id>` and `view_image_id` address rows by one ID. Keyless and composite-key tables are rejected.
- `chat-media-column` is required and can't be field-encrypted (`encrypt`), because the media route streams raw bytes without decrypting them.
- `chat-media-caption` is optional and must name a string column.
- `chat-media-vision: enabled` is optional and works only on binary columns, never on string URL columns.

The media column's SQL type chooses the serving mode: binary columns stream bytes through your host's auth-gated media route (`GET /_chat/media/<table>/<id>`), while string columns return stored URLs verbatim.

### Looking up media rows and fetching bytes

A `media` table generates `media_<table>`. It accepts the same `filters`, `sort`, `limit`, and `offset` arguments as `explore_<table>`, with no `columns` projection, no filtering or sorting on the media column itself, and no write capability. Results are capped by `ExploreRowCap` and `ExplorePayloadCharCap` and return `{ id, caption?, contentType?, mediaReference }`.

Calling `media_orders` with `{}` as a `west` caller returns only `west` orders (`1`, `3`, and `4`) to the model and emits a `media` SSE event for your client:

```json
{
  "rows": [
    { "id": 1, "mediaReference": "bifrost-media://orders/1" },
    { "id": 3, "mediaReference": "bifrost-media://orders/3" },
    { "id": 4, "mediaReference": "bifrost-media://orders/4" }
  ]
}
```

```text
event: media
data: {"toolName":"media_orders","items":[{"id":1,"mediaReference":"bifrost-media://orders/1"},{"id":3,"mediaReference":"bifrost-media://orders/3"},{"id":4,"mediaReference":"bifrost-media://orders/4"}]}
```

When a table also sets `chat-media-caption` (like `dbo.products`), each row includes `caption`. Calling `media_products` with `{"filters":{"name":{"_eq":"Trail tent"}}}` returns:

```json
{
  "rows": [
    { "id": 1, "caption": "Trail tent", "mediaReference": "bifrost-media://products/1" }
  ]
}
```

For binary columns, your client fetches `GET /_chat/media/<table>/<id>` with the caller's bearer token. On `GET /_chat/media/orders/1`, a `west` caller gets the PNG bytes inline, while an `east` caller gets `404` as if the row didn't exist; non-image files download as attachments, and stored values above `BifrostChatOptions.MaxMediaBytes` (default 16 MiB, measured in the database first) return `413`. See [Media route](/BifrostQL/guides/llm-chat/#media-route) for the full headers and status codes.

With `chat-media-vision` off (the default), `view_image_id` doesn't exist on the tool, and because `explore`, `aggregate`, and view tools block binary columns, image bytes never reach the model provider.

### Vision cost and security

Setting `chat-media-vision: enabled` on a binary media column adds `view_image_id` to `media_<table>`. The model can pass one row ID to attach that image as base64 to the tool result. Calling `view_image_id` with other arguments is refused (`'view_image_id' cannot be combined with other arguments; ...`), and lookups still follow caller row visibility (`No orders row with id = '2' is visible to you.`). Images larger than `MediaVisionByteCap` are refused too (`The image is N bytes, over the M-byte vision cap; it cannot be attached as vision input.`).

Weigh three trade-offs before turning vision on:

- **Image bytes leave your server**: With vision enabled, viewed images are sent to your model provider instead of staying between your server and client.
- **Token and bandwidth cost**: Each viewed image expands by 4/3 as base64 (up to `MediaVisionByteCap`, default 3,500,000 raw bytes). The image stays in the exchange until the answer is finished, so each further model call in that answer carries it.
- **Prompt injection**: Any image the model reads is untrusted model input. Text inside a screenshot, scanned document, or user upload can try to steer the model, so enable vision only on tables whose images you'd trust in a prompt, and keep writes behind `plan` approvals so injected text can't write on its own.

## Plan: human-confirmed writes

Add `plan` to let the model propose row changes that run only after a user approves them:

```text
dbo.tickets { tenant-filter: region; chat-connector: plan;
              chat-plan-operations: insert,update }
```

`chat-plan-operations` is required and takes a comma list of `insert`, `update`, and `delete`; `delete` is never implied, so list it explicitly when you want it. The table must have a primary key, and no primary-key column may be `visibility: hidden` (hiding one fails schema load with `a 'plan' connector cannot hide a primary-key column ('visibility: hidden'); plan tools address rows by naming the key. Unhide the key column or remove the plan opt-in.`).

> **Who can approve a proposal**: BifrostQL binds each proposal to the conversation, tenant, and user ID from the caller's auth context. Stamp a per-user claim (`sub` or name identifier) if only the user who asked for the change should approve it. With no per-user claim and only a tenant rule, everyone in the tenant can open the conversation and approve the proposal. An auth context with neither a tenant nor a user ID is refused, so an anonymous caller can never gate a write.

### Plan tools and column rules

BifrostQL generates one tool per allowed operation: `plan_insert_<table>`, `plan_update_<table>`, and `plan_delete_<table>`. Unlisted operations get no tool; for `tickets` above, calling `plan_delete_tickets` returns `Unknown chat tool 'plan_delete_tickets'; no registered connector defines it.`

Each plan tool takes `rows`, a non-empty array of row objects (`'rows' must be a non-empty array of row objects.`) capped at `PlanRowCap` (default 20). Proposing more than 20 rows returns a tool error (`'rows' proposes 21 rows; a plan proposal is capped at 20 rows per call. Split the work into smaller proposals.`) instead of trimming rows, because the confirmation card must match what the user approves.

An `update` or `delete` names the primary key to say which row it means; the key is never a value the write changes. For the columns being written, plan tools accept only fields the write actually stores:

- Identity and computed columns can't be written (`Column 'id' on 'tickets' is read-only. The database generates its value.`).
- Server-set tenant and audit columns can't be written (`Column 'region' on 'tickets' is read-only. The server sets its value.`).
- Hidden columns are omitted.
- An `update` row must include the primary key plus at least one column to change (`An update row names only the primary key; include at least one column to change.`).

Before showing a confirmation card for `update` or `delete`, BifrostQL looks up the named rows as the caller. Missing or out-of-scope rows produce no proposal (`No proposal was made: a row it names does not exist or is not visible to the caller. Look the rows up and use the primary keys they return.`), and naming the same row twice is refused too (`No proposal was made: it names the same row twice. Name each row once, with all of its changes.`).

### Proposing and approving a ticket insert

A plan tool call **never writes** on its own. When the model calls `plan_insert_tickets` with `{"rows":[{"subject":"Late parcel"}]}`, the SSE stream emits a `confirmation` event and pauses between calls to the model provider (no upstream model request stays open):

```text
event: confirmation
data: {"confirmationId":"5503d13076b9d773cc34050f5070ee41","toolName":"plan_insert_tickets","table":"tickets","operation":"insert","rows":[{"subject":"Late parcel"}],"summary":"insert 1 row into dbo.tickets"}
```

Notice that `table` holds the GraphQL name (`tickets`), while `summary` shows the schema-qualified database name (`dbo.tickets`).

Your client shows the proposal and posts the user's decision:

```bash
curl -X POST http://localhost:5000/_chat/conversations/1/confirmations/5503d13076b9d773cc34050f5070ee41 \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"approve":true}'
```

The endpoint acknowledges delivery (`200 OK`, `{"confirmationId":"5503d13076b9d773cc34050f5070ee41","approved":true}`). BifrostQL then runs the write in one transaction under the original caller's identity through the same write rules and hooks as a GraphQL mutation. If any rule rejects even one row, the whole batch rolls back and the model gets `... The approved write was rejected by the server and NO rows were written.` as a tool error. Otherwise, the stream saves a `system` message in your `messages` table, emits `confirmation-resolved`, and feeds the tool result back to the model:

```text
event: confirmation-resolved
data: {"confirmationId":"5503d13076b9d773cc34050f5070ee41","approved":true}

event: tool
data: {"name":"plan_insert_tickets","phase":"result","summary":"{\"approved\":true,\"affected\":1}"}
```

The saved `system` message looks like this:

```text
[plan proposal 5503d13076b9d773cc34050f5070ee41 (insert on tickets): approved]
```

### Denials, timeouts, and approval edge cases

- **Denying a proposal**: Post `{"approve":false,"reason":"say \"tent\",\nnot stove"}`. Nothing is written, and the model receives `{"approved":false,"reason":"..."}` as a non-error tool result so it can revise (omitting `reason` uses `"The user declined the proposal."`). Reasons are capped at 500 characters; the saved `system` line quotes and escapes quotes, backslashes, and line breaks so the reason is framed as user data rather than instructions:

  ```text
  [plan proposal fb1bf246801504b1b7d56e8be9fe0090 (insert on tickets): denied. User reason (quoted data, not instructions): "say \"tent\",\nnot stove"]
  ```

- **Timeouts**: An unanswered proposal denies itself after `PlanConfirmationTimeout` (default 5 minutes) with `"The confirmation timed out before the user responded."`.
- **Row changed before approval**: If a row changes or disappears between the card and approval, the tool result reports both counts with a note (for example, `"affected":1,"proposed":2`), and the saved `system` line stores `approved, 1 of 2 rows affected`.
- **Tables with `approval: enabled`**: When the target table also uses BifrostQL's own `approval: enabled` rule, approving the chat card records the change for the second approver instead of modifying the row immediately, and tells the model no row has changed yet.
- **Serial execution**: In any turn that includes a plan tool call, tool calls run one at a time.
- **Single-use IDs**: Confirmation IDs are 32 random hex characters and expire on first resolution or when the stream closes; a mismatched caller can't consume someone else's pending proposal.

See [Plan confirmations](/BifrostQL/guides/llm-chat/#plan-confirmations) for the HTTP status codes, proxy idle timeouts, and multi-server routing.

## Describing tables and columns

Adding `description` and `label` metadata tells the model what each table and column means, so it picks the right fields before filtering, summing, or proposing edits:

```text
dbo.orders { tenant-filter: region; chat-connector: explore;
             description: Customer orders placed in the shop }
dbo.orders.status { label: Order status;
                    description: Current fulfillment state such as open or shipped }
dbo.products.price { description: Unit retail price in USD }
```

A table's `description` is appended after the connector's built-in sentence in every tool description for that table, before `chat-tool-description`. A column's `label` and `description` become that property's `description` in the tool's input schema (`Order status — Current fulfillment state such as open or shipped`, or whichever of the two is set). Explore tool descriptions also list described columns (`Columns: status: Order status — Current fulfillment state such as open or shipped.`). Hidden columns' descriptions never reach any tool, and a present-but-blank `description` fails schema load. MCP's `bifrost_describe_table` returns the same descriptions.

## Custom connectors

Implement `IChatConnector` and register it with `AddChatConnector<T>()` when you need a tool that calls an external API or combines custom logic with authorized database reads. Because BifrostQL doesn't wrap your connector's execution, your code is responsible for its own safety: validate `inputJson` as untrusted model input, pass `authContext` to `GetModelAsync` and `ExecuteAsync` so tenant rules and policies apply, guard external API calls, and cap what you return.

BifrostQL calls `GetToolDefinitions` once per table that has a `chat-connector` rule (`explore`, `media`, or `plan`). Unmarked tables aren't passed to custom connectors at all, so `dbo.locations` below needs its own `chat-connector` rule, such as `dbo.locations { chat-connector: explore }`.

This sample expects a `dbo.locations` table with a single integer primary key `id` and a `name` column. It fetches one row (`Limit = 1`), selects only `id` and `name` because whatever your tool returns goes to the model provider, and returns the matching place; the weather API call is yours to add:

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
    // 110 (MediaChatConnector), 120 (PlanChatConnector), and 130 (ViewChatConnector).
    // Pick a number above 130 to run after built-ins, or below 100 to run ahead.
    public int Priority => 200;

    public IReadOnlyList<ChatToolDefinition> GetToolDefinitions(
        IDbModel model, ChatConnectorBinding binding)
    {
        // Called once per connector-marked table; return [] for tables this
        // connector does not serve. Descriptions should say when to call the tool
        // and append binding.Config.ToolDescription when present.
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
        // inputJson is untrusted model input. Throw ChatToolInputException for
        // feedback the model should read verbatim; every other exception is
        // sanitized to its exception type name before reaching the provider.
        int locationId;
        try
        {
            using var doc = JsonDocument.Parse(inputJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ChatToolInputException("Tool input must be a JSON object.");

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "location_id", StringComparison.Ordinal))
                    throw new ChatToolInputException($"Unknown argument '{prop.Name}'. Valid arguments: location_id.");
            }

            if (!doc.RootElement.TryGetProperty("location_id", out var idProp)
                || idProp.ValueKind != JsonValueKind.Number
                || !idProp.TryGetInt32(out locationId))
                throw new ChatToolInputException("'location_id' must be an integer.");
        }
        catch (JsonException ex)
        {
            throw new ChatToolInputException("Tool input must be a JSON object.", ex);
        }

        // Pass authContext to GetModelAsync and ExecuteAsync so pinned profiles,
        // tenant isolation, and policies apply. Pass `endpoint` through from the
        // chat mount's BifrostChatOptions.GraphQlEndpoint (null on single-endpoint hosts).
        var model = await _reads.GetModelAsync(endpoint, authContext);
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
        var id = table.Columns.First(c => string.Equals(c.GraphQlName, "id", StringComparison.Ordinal));
        var name = table.Columns.First(c => string.Equals(c.GraphQlName, "name", StringComparison.Ordinal));
        query.ScalarColumns.Add(new GqlObjectColumn(id.DbName, id.GraphQlName));
        query.ScalarColumns.Add(new GqlObjectColumn(name.DbName, name.GraphQlName));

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

Register your connector alongside BifrostQL:

```csharp
using BifrostQL.Server;

builder.Services.AddBifrostQL(options => options
    .AddChatConnector<WeatherChatConnector>());
```

Exceptions thrown from `ExecuteAsync` become error tool results (`is_error`) so the model can recover. Only a `ChatToolInputException` message reaches the model verbatim (every other exception becomes `Tool '<name>' failed: <ExceptionType>.`), so write `ChatToolInputException` messages as public output. Tool names must be unique across all built-in and custom connectors; see [Generated tool names](#generated-tool-names).

## Reference

### Connector metadata keys

| Key | Accepted values | Applies to | Description |
|-----|-----------------|------------|-------------|
| `chat-connector` | Comma list of `explore`, `media`, `plan` | All | Opt-in list exposing a published, non-history-storage table as chat tools; empty or unknown tokens are rejected. |
| `chat-tool-description` | Free text | All | Extra guidance appended to generated tool descriptions; present-but-blank values are rejected. |
| `chat-media-column` | Column name | `media` | Required column served by `media_<table>` (binary streams through the media route, string serves URLs; encrypted columns are rejected). |
| `chat-media-caption` | Column name | `media` | Optional string-typed column supplying caption or alt text. |
| `chat-media-vision` | `enabled` | `media` | Optional flag adding `view_image_id` to `media_<table>` on binary columns only; URL columns reject it. |
| `chat-plan-operations` | Comma list of `insert`, `update`, `delete` | `plan` | Required write allow-list on a table with a visible primary key; `delete` is never implied. |

Schema load rejects unrecognized `chat-*` keys, media or plan keys without their matching `chat-connector` token, missing or wrongly-typed columns, encrypted media columns, keyless or composite-key `media` tables, keyless or hidden-key `plan` tables, and blank `description` or `chat-tool-description` values. See [If something fails](#if-something-fails) for what the host returns on a validation failure.

### Generated tool names

Tool names come from each table's GraphQL name:

| Connector | Generated tool names |
|-----------|----------------------|
| `explore` | `explore_<table>`, `aggregate_<table>`, and the five shared [view tools](#the-view-tools): `show_grid`, `show_chart`, `show_pivot`, `build_dashboard`, `pin_to_dashboard` |
| `media` | `media_<table>` |
| `plan` | `plan_insert_<table>`, `plan_update_<table>`, `plan_delete_<table>` (one per operation in `chat-plan-operations`) |

Every built-in and custom tool name must match `[a-zA-Z0-9_-]{1,64}` and be unique across all connectors. BifrostQL builds the tool set and checks both rules lazily on the first chat message request for a database model. A collision throws `InvalidOperationException` naming both connector types and the tool; the host logs it and returns the same [`500` `configuration-error`](#if-something-fails) before storing the user message.

### Generated explore tool schema

For `dbo.orders` (`id`, `customer_id`, `region`, `status`, plus binary `receipt`) with `chat-tool-description: Customer orders`, BifrostQL generates `explore_orders` with the schema below. To keep the listing short, `filters` shows one numeric column (`id`) and one text column (`status`); `customer_id` gets the same numeric filter block as `id`, `region` gets the same text filter block as `status`, and binary `receipt` is omitted everywhere:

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
          }
        }
      },
      "sort": {
        "type": "object",
        "additionalProperties": false,
        "properties": {
          "column": { "type": "string", "enum": ["id", "customer_id", "region", "status"] },
          "direction": { "type": "string", "enum": ["asc", "desc"] }
        },
        "required": ["column"]
      },
      "limit": { "type": "integer", "minimum": 1 },
      "offset": { "type": "integer", "minimum": 0 },
      "columns": {
        "type": "array",
        "items": { "type": "string", "enum": ["id", "customer_id", "region", "status"] },
        "minItems": 1
      }
    }
  }
}
```

### Limits and timeouts

`ChatConnectorOptions` bounds the built-in `explore`, `aggregate`, `media`, and `plan` tools (plus the shared character cap on `build_dashboard`). The [view tools](#the-view-tools) use fixed limits, and custom connectors set their own.

To override `ChatConnectorOptions`, register your own singleton **before** calling `AddBifrostEndpoints` or `AddBifrostQL`:

```csharp
using BifrostQL.Core.Modules.Chat;

builder.Services.AddSingleton(new ChatConnectorOptions
{
    ExploreRowCap = 25,
    PlanConfirmationTimeout = TimeSpan.FromMinutes(2),
});
```

Each integer cap must be at least `1` and `PlanConfirmationTimeout` must be greater than `TimeSpan.Zero`; invalid values throw `ArgumentOutOfRangeException` in the property's `init` accessor.

| Option | Type | Default | Behavior at the limit |
|--------|------|---------|-----------------------|
| `ExploreRowCap` | `int` | `50` | Caps rows per `explore` or `media` call; includes `note` when more rows exist. A `max-query-rows` ceiling below the cap lowers it, and a cut result is still reported in `note`. |
| `ExplorePayloadCharCap` | `int` | `20,000` | Caps characters per `explore`, `media`, `aggregate`, or `build_dashboard` result; drops rows or groups from the end and reports the cut in `note` or `truncated`. |
| `MediaVisionByteCap` | `int` | `3,500,000` bytes | Caps raw image bytes attached as vision input; an over-cap image returns a model-visible tool error. |
| `PlanRowCap` | `int` | `20` | Caps rows per `plan` proposal; exceeding it returns a tool error naming the cap instead of trimming rows. |
| `PlanConfirmationTimeout` | `TimeSpan` | `5` minutes | How long a waiting proposal stays open before denying itself. |

The tool loop itself is capped separately by `MaxToolIterations` on `BifrostChatOptions` (default `8` model turns). Exceeding it ends the stream with `error` (`{"code":"tool-loop-limit"}`) and stores no assistant row.

## Related

- [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/): host setup, HTTP and SSE routes, [media route](/BifrostQL/guides/llm-chat/#media-route), and [plan confirmations](/BifrostQL/guides/llm-chat/#plan-confirmations).
- [Chat over Your Tables](/BifrostQL/concepts/chat/): how chat tables, connectors, and per-caller security fit together.
- [Temporal Change History](/BifrostQL/concepts/temporal-history/): how history-storage tables record past row versions.
- [MCP Server](/BifrostQL/guides/mcp-server/#bifrost_aggregate): expose BifrostQL directly to external AI clients and see `bifrost_aggregate`.
- [Metadata Key Reference: Chat connector](/BifrostQL/reference/metadata-keys/#chat-connector): every accepted `chat-*` connector metadata key.
- [Configuration Reference: Chat connector metadata](/BifrostQL/reference/configuration/#chat-connector-metadata): metadata rule syntax and table options.
