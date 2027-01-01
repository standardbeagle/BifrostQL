---
title: "Declarative MCP Tool Document Reference"
description: "JSON reference for mcp-tools.json: parameters, byId reads, related includes, aggregates, role gates, writes, responses, and validation errors."
---

`mcp-tools.json` declares domain-specific MCP (Model Context Protocol) tools alongside BifrostQL's built-in ones. A read tool starts at one row, found by primary key, and adds related rows and totals with filters fixed in the file. A write tool performs one `insert`, `update`, or `delete`. Every declared tool runs under the caller's GraphQL [authorization policies](/BifrostQL/guides/authorization/), including tenant rules, soft-delete hiding (filtering out rows marked deleted), and column policies (rules that deny reading specific columns). A tool only narrows what that identity can already reach and never runs arbitrary SQL.

Use this page as the lookup reference for every key in `mcp-tools.json`, host registration, response shapes, and validation errors. If you're designing your first tools or choosing between declared tools and the built-in ones, start with [Authoring MCP Tools](/BifrostQL/guides/mcp-tool-authoring/) or the [MCP Server guide](/BifrostQL/guides/mcp-server/).

## Complete document

The examples on this page use the sample SQL Server `shop` database with the metadata rule `dbo.orders { tenant-filter: region }` in `appsettings.json`, which scopes `orders` rows to the caller's region claim. A caller signed in with the `west` region claim only sees and writes `west` orders. Follow [Add MCP to your own host with sign-in](/BifrostQL/guides/mcp-server/#add-mcp-to-your-own-host-with-sign-in) for the host project, database script, and local bearer token.

In `shop`, `dbo.orders` has a foreign key to `dbo.customers`, which BifrostQL exposes on `dbo.customers` as the relationship `orders`. This complete `mcp-tools.json` declares one read tool (`get_customer_context`) and one role-gated write tool (`ship_order`). Calling `ship_order` requires [`EnableWrites = true`](#mutation-tools-write) on the host and a caller in the `manager` role; drop its `policy` block if you don't need that document-level restriction.

```json
{
  "version": 1,
  "tools": [
    {
      "name": "get_customer_context",
      "description": "One customer with their open orders; detail full adds the order history.",
      "params": {
        "customerId": {
          "type": "id",
          "table": "dbo.customers",
          "description": "Customer primary key."
        }
      },
      "root": {
        "table": "dbo.customers",
        "byId": "customerId",
        "fields": ["id", "name"]
      },
      "include": [
        {
          "relation": "orders",
          "as": "openOrders",
          "filter": { "status": { "_eq": "open" } },
          "fields": ["id", "status"],
          "sort": "-id",
          "limit": 5,
          "aggregate": { "count": true }
        },
        {
          "relation": "orders",
          "as": "orderHistory",
          "fields": ["id", "status"],
          "sort": "-id",
          "limit": 20,
          "detailGate": "full"
        }
      ]
    },
    {
      "name": "ship_order",
      "description": "Mark one order as shipped.",
      "params": {
        "orderId": {
          "type": "id",
          "table": "dbo.orders",
          "description": "Order primary key."
        }
      },
      "mutation": {
        "table": "dbo.orders",
        "action": "update",
        "byId": "orderId",
        "values": { "status": "shipped" }
      },
      "policy": { "allowedRoles": ["manager"] }
    }
  ]
}
```

In `get_customer_context`, `"detailGate": "full"` on `orderHistory` leaves that include out by default and adds an optional `detail` parameter to the tool's input schema; see [Detail gating](#detail-gating).

## Registration

`BifrostQL.Mcp` isn't on NuGet yet, so reference the source projects from a clone of the repository as shown in the host setup from the MCP Server guide.

`AddBifrostMcpTools` registers the document loader and startup checks without serving an endpoint on its own. Add it to that Streamable HTTP host (which mounts `/mcp` with `AddBifrostMcpHttp` and `MapBifrostMcp`), or pair it with `AddProtocolAdapter<BifrostMcpAdapter>()` for stdio:

```csharp
builder.Services.AddBifrostMcpTools("mcp-tools.json");
```

`AddBifrostMcpTools` opens a path as given, so a relative path is resolved relative to the directory the process runs in (the project directory when you run `dotnet run` there). If the file is missing, host startup stops with `Failed to load declarative MCP tool document from 'mcp-tools.json':` followed by the file error.

To load the document from a stream or a custom `IDeclarativeToolDocumentSource` (whose `OpenReadAsync` shouldn't block on I/O) instead of a file path, pass either of the other overloads:

```csharp
// Stream factory opened once at host startup and disposed after reading
// (blobClient is your own storage client)
builder.Services.AddBifrostMcpTools(
    ct => blobClient.OpenReadAsync(cancellationToken: ct),
    description: "blob mcp-tools.json");

// Custom IDeclarativeToolDocumentSource (mySource is your own implementation)
builder.Services.AddBifrostMcpTools(mySource);
```

`AddBifrostMcpTools` reads nothing during service registration. When the host starts, BifrostQL reads the document once with async I/O, validates every tool against the live schema, and caches the result for later sessions. A failed load stops startup and stays failed.

### Verify the tools are registered

Once the host starts cleanly, check that your declared tools appear in `tools/list` or in your assistant's tool list. Over HTTP, one request with your bearer token from [Mint a local token and run your first read](/BifrostQL/guides/mcp-server/#mint-a-local-token-and-run-your-first-read) is enough, with no `initialize` handshake or session header:

```bash
curl -i -X POST http://127.0.0.1:5000/mcp \
  -H "Authorization: Bearer $BIFROST_MCP_TOKEN" \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
```

You should see `get_customer_context` listed alongside the built-in tools, and `ship_order` as well when [`EnableWrites = true`](#mutation-tools-write) and your caller holds the `manager` role (with the local token recipe, add `"role": ["manager"]` to the token payload). Calling `get_customer_context` with `{ "customerId": "1" }` as a `west` caller returns Ada Park and two open orders (see [Read tool responses](#read-tool-responses) for the complete payload); calling `ship_order` also requires `"confirm": true`.

If the host stops before listening, check the startup log against [Stage 1: Host startup](#stage-1-host-startup). If the host is running and `ship_order` doesn't appear in `tools/list`, confirm `EnableWrites = true` and check that the caller's roles satisfy both `policy.allowedRoles` and `McpAuthOptions.ToolPolicy.RoleToolAllowList`.

## Document shape

The top-level JSON object holds `version` and `tools`. Document keywords (`version`, `tools`, `detailGate`, `allowedRoles`, and the other keys in the tables below) are case-sensitive `camelCase`, and any unknown keyword stops host startup. Keys inside `params`, `filter`, and `values` are your own parameter names or column names, so they keep the casing you declare.

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `version` | `integer` | yes | none | Document format version; only `1` is valid. |
| `tools` | `object[]` | yes | none | Array of tool definitions for this host. |

Every tool name in `tools` must be unique and can't reuse any of the nine built-in tool names: `bifrost_query`, `bifrost_row_context`, `bifrost_aggregate`, `bifrost_search`, `bifrost_insert`, `bifrost_update`, `bifrost_delete`, `bifrost_schema_overview`, and `bifrost_describe_table`.

## Tool definition

Each object in `tools` declares either a read `root` or a write `mutation`, never both. A write tool can't declare `root` or `include`.

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes | none | Unique MCP tool name callers invoke. |
| `description` | `string` | yes | none | Tool summary the assistant reads to decide when to call it. |
| `params` | `object` | no | `{}` | Map of parameter names to parameter definitions. |
| `root` | `object` | yes (read) | none | Primary row lookup for a read tool. |
| `include` | `object[]` | no (read) | `[]` | Related row sets or aggregates folded into a read response. |
| `mutation` | `object` | yes (write) | none | Single write operation for a write tool. |
| `policy` | `object` | no | `{}` | Document-level role restrictions for listing and calling the tool. |

`description` must contain at least 10 characters after trimming whitespace.

## Parameters

Each key under `params` names one tool argument, such as `customerId` on `get_customer_context` or `orderId` on `ship_order`.

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `type` | `string` | yes | none | Parameter type in lower case: `id`, `string`, `int` (alias `integer`), `number`, `bool` (alias `boolean`), or `enum`. |
| `table` | `string` | no | none | Schema-qualified table that a `type: "id"` key belongs to, checked against the live schema. BifrostQL reads the key's type from that table so each value is checked and converted. |
| `description` | `string` | no | none | Argument description published in the tool's input schema. |
| `values` | `string[]` | no | none | Allowed string values for a `type: "enum"` parameter. |
| `default` | `any` | no | none | Fallback value that makes a normal parameter optional in the input schema. The value must match `type` (and appear in `values` for an `enum`). Parameters named in `root.byId` or `mutation.byId` must be sent on every call and can't declare a `default`. |

A read tool takes its one `id` parameter and, with a gated include, `detail`. Filters take fixed values, so a `status` parameter for a read isn't possible; the other types are for write tools' `values`.

- Every parameter must be used as `root.byId` or `mutation.byId`, referenced as `"$param"` in `mutation.values`, or named `detail` on a tool whose include sets `"detailGate": "full"`. An unused parameter stops host startup.
- A parameter without `description` still loads, and the host logs a warning once at startup.
- A write parameter referenced as `"$param"` in `mutation.values` uses its declared `default` when omitted, and any supplied argument that violates `type` or `values` is refused before any write runs.
- An argument name the tool doesn't declare fails the call and runs nothing; built-in MCP tools enforce the same rule.
- The parameter name `detail` is reserved for [detail gating](#detail-gating). When an include sets `"detailGate": "full"`, declaring `detail` yourself requires `"type": "enum"`, `"values": ["summary", "full"]`, and a `default` of `"summary"` or `"full"`. Without a gated include, a `detail` parameter counts as unused, and an unused parameter stops host startup.

This `update` tool uses an `enum` parameter with a `default` inside `mutation.values`; omitting `status` writes `"shipped"`, and passing a value outside `values` fails the call:

```json
{
  "name": "set_order_status",
  "description": "Update an order status, defaulting to shipped.",
  "params": {
    "orderId": {
      "type": "id",
      "table": "dbo.orders",
      "description": "Order primary key."
    },
    "status": {
      "type": "enum",
      "values": ["open", "shipped"],
      "default": "shipped",
      "description": "New order status."
    }
  },
  "mutation": {
    "table": "dbo.orders",
    "action": "update",
    "byId": "orderId",
    "values": { "status": "$status" }
  }
}
```

## Root (read tools)

The `root` object defines the single row a read tool fetches by primary key.

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `table` | `string` | yes | none | Schema-qualified table to read, matched ignoring case. |
| `byId` | `string` | yes | none | Name of the `type: "id"` parameter carrying the primary key (see [Parameters](#parameters)). |
| `fields` | `string[]` | yes | none | Non-empty list of columns to return. |

Table names use your engine's schema prefix: `dbo.customers` on SQL Server, `public.customers` on PostgreSQL, `main.customers` on SQLite, or `<database>.customers` on MySQL. `fields` accepts either database or GraphQL column names, and the response always uses the database column names.

The root table must have a primary key. For a composite primary key, callers pass either a JSON array in key-column order or a `v1|v2` string.

Tenant scoping and soft-delete hiding run on every call, so a missing or out-of-scope root row returns `found: false` and `data: null`. Reading a column denied by a column policy, or reading a tenant-scoped table without a tenant claim, fails the call with `access_denied` instead of returning `found: false`.

## Includes (read tools)

Each entry in `include` folds one related record set, aggregate summary, or both into `data` under its `as` name.

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `relation` | `string` | yes | none | Relationship name on the root table (one-to-many, many-to-one, or many-to-many); call `bifrost_describe_table` on the root table to see its names under `foreignKeysOut` and `foreignKeysIn`. |
| `as` | `string` | yes | none | Output key (or aggregate prefix) for this include in `data`. |
| `fields` | `string[]` | no | none | Related columns to return; omitting `fields` returns no row array for this include. |
| `filter` | `object` | no | none | Fixed structured predicate ANDed onto the relation. |
| `sort` | `string` | no | none | Single column on the related table, ascending by default or prefixed with `-` for descending (`"-id"`). |
| `limit` | `integer` | no | `200` | Maximum related rows to return; values must be at least `1`, and values above `200` clamp to `200`. |
| `aggregate` | `object` | no | none | Summary measures added to `data` as `<as>_<measure>` keys. |
| `detailGate` | `string` | no | none | Gate string (`"full"` only) that omits this include unless the call's effective `detail` value is `"full"`. |

Every include needs a non-empty `fields` array, at least one `aggregate` measure, or both. An empty `fields` array stops startup; omit `fields` for an aggregate-only include that adds only `<as>_<measure>` keys to `data`.

- Output keys within one tool must be unique (ignoring case), or host startup stops. The checked names are `root.fields`, the `as` of each include that declares `fields`, and each `<as>_<measure>` key; an aggregate-only include doesn't place its bare `as` name in `data`.
- A many-to-one include also comes back as a JSON array, just like a one-to-many include (for example, `"customer": [{ "name": "Ada Park" }]`).
- One-to-many and many-to-one includes, along with aggregates over them, work with composite keys and join on every key column pair. A many-to-many include over a composite key stops host startup.
- Many-to-many includes (reads through a junction table) cap at `50` rows, and the server's `max-query-rows` setting narrows both the `200`-row and `50`-row limits further. Whenever one of these limits cuts an include, BifrostQL puts its `as` name in the response's `truncated` array.
- `sort` accepts either a database or GraphQL column name on the related table and is checked at startup.
- `filter` uses structured `{ "column": { "_op": value } }` predicates with optional `and` and `or` arrays. Filters are fixed in the file, so putting `"$param"` inside a filter stops startup because it would match literal text instead of a parameter. Supported column operators are `_eq`, `_neq`, `_lt`, `_lte`, `_gt`, `_gte`, `_contains`, `_ncontains`, `_starts_with`, `_nstarts_with`, `_ends_with`, `_nends_with`, `_icontains`, `_istarts_with`, `_iends_with`, `_like`, `_nlike`, `_in`, `_nin`, `_between`, `_nbetween`, and `_null` (see [Filter operators](/BifrostQL/reference/graphql-api/#filter-operators)).

This `orders` include filter combines `and` and `or` arrays:

```json
"filter": {
  "and": [
    { "region": { "_eq": "west" } },
    {
      "or": [
        { "status": { "_eq": "open" } },
        { "status": { "_eq": "shipped" } }
      ]
    }
  ]
}
```

### Aggregate

In `shop`, `dbo.order_items` has a foreign key to `dbo.orders`, exposed on `dbo.orders` as the `order_items` relation. On an `order_summary` read tool whose `root.table` is `dbo.orders`, this aggregate-only include summarizes line-item quantities without returning the individual rows:

```json
{
  "relation": "order_items",
  "as": "items",
  "aggregate": {
    "count": true,
    "sum": "quantity",
    "avg": "quantity",
    "min": "quantity",
    "max": "quantity"
  }
}
```

Each measure adds an `<as>_<measure>` key to `data` (the column name isn't part of the output key). For order `1` (one trail tent and two headlamps), `items_sum` is `3`, alongside `items_count`, `items_avg`, `items_min`, and `items_max`.

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `count` | `boolean` | no | `false` | Boolean flag that adds an `<as>_count` integer measure to `data` when `true`. |
| `sum` | `string` | no | none | Numeric column on the related table summed into `<as>_sum`. |
| `avg` | `string` | no | none | Numeric column on the related table averaged into `<as>_avg`. |
| `min` | `string` | no | none | Related column whose smallest value is returned in `<as>_min`. |
| `max` | `string` | no | none | Related column whose largest value is returned in `<as>_max`. |

`sum` and `avg` require a numeric column; naming a non-numeric column stops host startup.

Each measure covers every related row that passes both the include's `filter` and the caller's tenant, soft-delete, and policy scope. `limit` doesn't cap the measure: with `"limit": 1` over Ada Park's two open orders, `openOrders` holds one row, `truncated` lists `["openOrders"]`, and `openOrders_count` stays `2`.

When the root row has no matching related rows, `<as>_count` is `0`, while `sum`, `avg`, `min`, and `max` are `null`, matching GraphQL's `_agg` field.

### Detail gating

Only `"full"` is valid for `detailGate`; any other string stops host startup. When a tool has at least one detail-gated include and doesn't declare its own `detail` parameter, BifrostQL automatically adds a `detail` enum parameter with values `["summary", "full"]` and default `"summary"` to the input schema.

A gated include runs only when the call's effective `detail` value is `"full"`, whether the caller passed `"detail": "full"` or left `detail` out on a tool whose declared `detail` default is `"full"`. Passing any value other than `"summary"` or `"full"`, including a non-string JSON value, returns an error.

## Mutation tools (write)

A tool with a `mutation` block performs one `insert`, `update`, or `delete`. Write tools are off by default: BifrostQL doesn't list or run them until you set [`McpAuthOptions.EnableWrites = true`](/BifrostQL/reference/host-options/#mcpauthoptions), which logs a startup warning. Calling a write tool while writes are off is refused and leaves the database unchanged.

:::caution[`EnableWrites = true` also turns on the built-in write tools]
Setting `EnableWrites = true` turns on `bifrost_insert`, `bifrost_update`, and `bifrost_delete` for every caller who can reach the server, alongside your declared write tools. A `policy.allowedRoles` list on a declared tool like `ship_order` doesn't cover those built-in tools. Use [`McpAuthOptions.ToolPolicy.RoleToolAllowList`](/BifrostQL/reference/host-options/#mcptoolpolicyoptions) to gate built-in tools by name; your database table policies still apply to all writes.
:::

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `table` | `string` | yes | none | Schema-qualified target table, matched ignoring case. |
| `action` | `string` | yes | none | Write operation: `"insert"`, `"update"`, or `"delete"`. |
| `values` | `object` | yes (`insert`, `update`) | none | Map of database or GraphQL column names to `"$param"` bindings or fixed JSON literals. |
| `byId` | `string` | yes (`update`, `delete`) | none | Name of the `type: "id"` parameter carrying the target primary key (see [Parameters](#parameters)). |

`insert` requires at least one entry in `values` and forbids `byId`. `update` requires both `byId` and at least one entry in `values`. `delete` requires `byId` and forbids `values`.

- Every declared write runs through BifrostQL's standard write handling, enforcing the caller's tenant scope and soft-delete rules. The tool builds no custom `WHERE` clause: it passes only the column values, the primary key, and the caller's identity, so a key outside the caller's scope affects `0` rows.
- A fixed literal can't widen tenant scope. On `shop` (`dbo.orders { tenant-filter: region }`), hard-coding `"region": "east"` in `values` still writes `"west"` when a `west` caller invokes the tool.
- `update` and `delete` tools carry `destructiveHint: true` and automatically add a boolean `confirm` argument to the tool's input schema. Omitting `confirm`, passing `false`, or passing a string like `"true"` makes no change and tells the caller to re-invoke with `"confirm": true`.

`ship_order` in the opening document shows an `update` tool. Here are `insert` and `delete` examples on the same `dbo.orders` table:

```json
{
  "name": "create_order",
  "description": "Open a new order for a customer.",
  "params": {
    "customerId": { "type": "int", "description": "Customer the order belongs to." }
  },
  "mutation": {
    "table": "dbo.orders",
    "action": "insert",
    "values": { "customer_id": "$customerId", "status": "open" }
  }
}
```

```json
{
  "name": "delete_order",
  "description": "Delete one order by primary key.",
  "params": {
    "orderId": { "type": "id", "table": "dbo.orders", "description": "Order primary key." }
  },
  "mutation": {
    "table": "dbo.orders",
    "action": "delete",
    "byId": "orderId"
  }
}
```

## Policy

The optional `policy` object restricts which roles can see and call a tool.

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `allowedRoles` | `string[]` | no | none | Role names permitted to see and call the tool, matched ignoring case. |

Omitting `allowedRoles` adds no document-level role restriction, while an empty array `[]` hides the tool from everyone.

Both `policy.allowedRoles` and the host's [`McpAuthOptions.ToolPolicy.RoleToolAllowList`](/BifrostQL/reference/host-options/#mcptoolpolicyoptions) feed the same role gate on `tools/list` and `tools/call`, and database authorization still applies underneath. A caller who doesn't hold an allowed role doesn't see the tool in `tools/list` and is refused if it invokes the name directly.

Roles come only from `IBifrostAuthContextFactory`, which turns a sign-in into BifrostQL roles. If an authenticated manager can't see a role-gated tool, check how your `IBifrostAuthContextFactory` maps the token's role claims (or check that your local test token includes the `manager` role as shown in [Verify the tools are registered](#verify-the-tools-are-registered)).

:::caution[`hiddenFieldBehavior` is not a supported key]
Declaring `hiddenFieldBehavior` in `policy` stops host startup because the key is reserved and isn't enforced.

When a column policy denies a read, BifrostQL rejects the call with `access_denied` instead of dropping the column. List only fields in `fields` that the tool's audience is permitted to read.
:::

## Responses

Successful tool calls return their JSON payload in `structuredContent` (inside the JSON-RPC result) and as serialized JSON in `content[0].text`. The request snippets below show the `params` object of a JSON-RPC `tools/call` request (`name` and `arguments`).

### Read tool responses

`tools/call` params for `get_customer_context` with the default `summary` view:

```json
{
  "name": "get_customer_context",
  "arguments": {
    "customerId": "1"
  }
}
```

Response (`structuredContent`) for a `west` caller:

```json
{
  "found": true,
  "data": {
    "id": 1,
    "name": "Ada Park",
    "openOrders_count": 2,
    "openOrders": [
      { "id": 4, "status": "open" },
      { "id": 1, "status": "open" }
    ]
  },
  "truncated": []
}
```

Passing `"detail": "full"` adds `"orderHistory": [{ "id": 4, "status": "open" }, { "id": 1, "status": "open" }]` to `data`.

When the root row exists and has no related rows in the caller's scope (here, customer `2` has only `east` orders while the caller is `west`), `openOrders` is `[]` and `openOrders_count` is `0`:

```json
{
  "found": true,
  "data": {
    "id": 2,
    "name": "Ben Ortiz",
    "openOrders_count": 0,
    "openOrders": []
  },
  "truncated": []
}
```

When no row matches the primary key or the root row is outside the caller's scope:

```json
{
  "found": false,
  "data": null,
  "truncated": []
}
```

See [Includes](#includes-read-tools) for relationship shapes and row caps, and [Aggregate](#aggregate) for how `limit` interacts with `truncated` and counts.

### Write tool responses

`tools/call` params for `ship_order` (with `"confirm": true`):

```json
{
  "name": "ship_order",
  "arguments": {
    "orderId": "1",
    "confirm": true
  }
}
```

Response (`structuredContent`):

```json
{
  "table": "dbo.orders",
  "action": "update",
  "result": 1
}
```

- `table` echoes `mutation.table`.
- `action` is `"insert"`, `"update"`, or `"delete"`.
- `result` is the generated identity for `insert` (for example, `create_order` returns `6`), or the count of affected rows within the caller's scope for `update` and `delete`. A key that matches no row, or a row in another tenant, returns `0`, so a `west` caller shipping or deleting `east` order `2` gets `"result": 0`. Leaving the key argument out returns an error instead.

## Tool budget

Declared tools count against the same [tool budget](/BifrostQL/guides/mcp-server/#limits) as the built-in MCP tools. Built-in tools count first: **6** read and schema tools when writes are off, or **9** when [`EnableWrites = true`](#mutation-tools-write). Disabled declared write tools are neither listed nor counted.

By default, BifrostQL logs a warning once at startup past **12** total tools and stops startup past **24**:

- **Writes off (6 built-ins):** Startup warns at 7 declared read tools and stops past 18.
- **Writes enabled (9 built-ins):** Startup warns at 4 declared tools and stops past 15.

Change these limits with `McpAuthOptions.ToolPolicy.Budget.WarnThreshold` and `McpAuthOptions.ToolPolicy.Budget.HardCap` (see [`McpToolBudgetOptions`](/BifrostQL/reference/host-options/#mcptoolbudgetoptions)). Fold related lookups into includes on one tool to stay within the budget; see [Authoring MCP Tools](/BifrostQL/guides/mcp-tool-authoring/).

## Validation stages

BifrostQL validates declared tools at two points: once at host startup, and on each tool call.

### Stage 1: Host startup

At host startup, BifrostQL parses the JSON, checks document shape, parameter usage, and tool names, and enforces the tool budget. It then validates every tool against every GraphQL endpoint and pinned [profile](/BifrostQL/guides/profiles/) that serves MCP (a profile is a named set of metadata rules locking an endpoint to a narrower schema view), so hosts with multiple endpoints are checked too. Startup warnings write to your application log once, covering a parameter without `description`, exceeding `WarnThreshold`, or setting `EnableWrites = true`.

Document-load and shape failures open with `Failed to load declarative MCP tool document from '<file>':`, where `<file>` is the file path or stream description. Schema and rule failures open with `Declarative MCP tool document validation failed:` followed by one `- ` line per mistake. In those lines, `<location>` is the JSON path inside the tool, such as `root.fields`, `include[0].filter`, or `params.customerId`. Name collisions and tool-budget cap failures appear directly at startup without either prefix.

| Mistake | Prefix | Message |
| --- | --- | --- |
| Unknown property inside a tool | Failed to load | `Unknown property '<prop>' in tool '<name>'.` |
| `hiddenFieldBehavior` in `policy` | Failed to load | `Tool '<name>' policy declares 'hiddenFieldBehavior', which is reserved and NOT enforced` (followed by guidance) |
| `include[].detailGate` set to anything other than `"full"` | Failed to load | `Tool '<name>' include property 'detailGate' must be "full" or absent.` |
| `include[].limit` less than `1` | Failed to load | `Tool '<name>' include property 'limit' must be at least 1.` |
| Include with neither `fields` nor an `aggregate` measure | Failed to load | `Tool '<name>' include declares neither 'fields' nor an 'aggregate' measure, so it returns nothing.` |
| Unknown column on a table | Validation failed | `Tool '<name>' at <location> references unknown column '<col>' on table '<table>'.` |
| Unknown `include[].filter` operator | Validation failed | `Tool '<name>' at include[<i>].filter: Unknown filter operator '<op>' on column '<col>'.` (followed by the list of supported operators) |
| Parameter reference (`$param`) inside `include[].filter` | Validation failed | `Tool '<name>' at include[<i>].filter uses '$<param>', but a filter cannot use parameters; the text would be matched as written.` |
| `root.byId` parameter without `type: "id"` | Validation failed | `Tool '<name>' root.byId parameter '<param>' must have type 'id'.` |
| Declared parameter never used by the tool | Validation failed | `Tool '<name>' at params.<param> is declared but never used.` |
| `default` declared on a `byId` parameter | Validation failed | `Tool '<name>' at params.<param>.default is ignored: a byId parameter must be sent on every call.` (despite the wording, the host still stops) |
| `default` value doesn't match parameter `type` | Validation failed | `Tool '<name>' at params.<param>.default must be a value of the declared type '<type>'.` |
| `aggregate.sum` or `aggregate.avg` on a non-numeric column | Validation failed | `Tool '<name>' at include[<i>].aggregate.<fn> column '<col>' is not numeric.` |
| Two outputs in one tool sharing a key name | Validation failed | `Tool '<name>' returns the name '<key>' more than once.` |
| Duplicate tool name in `tools` | None | `Declarative MCP tool name '<name>' is declared more than once.` |
| Tool name matching a built-in tool | None | `Declarative MCP tool '<name>' conflicts with a built-in tool name.` |
| Total tools past `McpToolBudgetOptions.HardCap` (default `24`) | None | `MCP tool surface declares <n> tools, exceeding the hard cap of 24 (warn threshold 12). Consolidate related operations into fewer, richer tools, or raise McpToolBudgetOptions.HardCap deliberately.` |

Other load and shape mistakes also stop startup under the `Failed to load` prefix, naming the file, tool, or property:

- The document file is missing or unreadable.
- The top-level object or another nested object contains an unknown property, or `version` isn't `1`.
- A tool's `description` is shorter than 10 characters after trimming whitespace.
- A tool declares both `root` and `mutation`, or a write tool declares `include`.
- A parameter declares an unknown `type`, or an include declares an empty `fields` array (`[]`).
- A `mutation` has invalid keys for its action (`byId` on `insert`, `values` on `delete`, or missing `values` or `byId`).

Other schema checks stop startup under `Declarative MCP tool document validation failed:`, naming the tool and invalid item:

- A tool references an unknown table, relation, or `include[].sort` column.
- A `detail` parameter sets a `default` other than `"summary"` or `"full"`.
- A many-to-many include crosses a composite key.

### Stage 2: Tool call

At call time, BifrostQL checks arguments, the number of key columns, key value conversion, `confirm` on destructive writes, write and role gates, and authorization rules. Any failure returns an MCP tool result with `isError: true` and the message in `content[0].text`:

| Condition | Message |
| --- | --- |
| Missing `byId` (read tool) | `Missing required parameter '<byId>' for tool '<name>'.` |
| Missing `byId` (write tool) | `Tool '<name>' requires the primary-key parameter '<byId>'.` |
| Missing required value parameter (write tool) | `Tool '<name>' requires parameter '<param>' for column '<column>'.` |
| Argument the tool doesn't declare | `Tool '<name>' does not take the argument '<arg>'. It takes: <params>. Nothing was run.` |
| Wrong number of key columns (read tool) | `Table '<table>' has a primary key of <n> column(s) (<cols>) but '<byId>' supplied <m> value(s). Pass an array in that column order, or a '\|'-delimited string.` |
| Key value can't be converted to the primary-key column type | `id value '<value>' is not valid for primary-key column '<col>' (<type>).` |
| Invalid `detail` value (unknown string or non-string) | `Invalid detail '<value>'. Allowed values: summary, full.` |
| Mutation argument fails type check | `Parameter '<param>' of tool '<name>' must match its declared type.` |
| Mutation argument fails enum check | `Parameter '<param>' of tool '<name>' must be one of the declared values.` |
| Unconfirmed `update` or `delete` | `Tool '<name>' is destructive (<action>). Re-invoke with "confirm": true to proceed; no change was made.` |
| Write surface disabled | `Tool '<name>' is a write tool and the MCP write surface is disabled. Enable writes on the server to use it.` |
| Caller lacks an allowed role | `Tool '<name>' is not available for the current identity.` |
| Policy denial (such as a denied column) or missing identity/tenant claim | `access_denied: the server refused this request on authorization grounds — a policy denial, or a missing identity/tenant context. Try a table you are permitted to read, or ask the user to supply the missing context. The specific reason is recorded server-side only.` |
| Database constraint or execution failure (such as a foreign-key violation) | `execution_error: the request could not be completed. Retrying the identical call is unlikely to help. The specific reason is recorded server-side only.` |
| Schema change broke the tool | `Tool '<name>' is unavailable: the current schema no longer has a table, column or relation it declares. The server log names the mismatch.` |

## Schema changes

When your database schema changes while the host is running, BifrostQL handles a broken tool in one of two ways:

- When the host checks the new schema before switching to it, any mismatch with a declared tool fails that update, and callers keep seeing the previous schema and tools.
- When a new schema takes effect without that pre-switch check, any tool whose table, column, or relation is missing disappears from `tools/list`. Calling that tool directly returns the `unavailable` error from [Stage 2: Tool call](#stage-2-tool-call), while the remaining tools keep serving.

## Separate configuration documents

The tool document is separate from schema metadata and the app-metadata overlay, and BifrostQL never merges it with either:

| Document | Responsibility | Audience |
| --- | --- | --- |
| **Schema metadata** (such as `tenant-filter` and `soft-delete`) | Server-enforced security and data rules. | BifrostQL query and write handling |
| **[App-metadata overlay](/BifrostQL/concepts/app-metadata-overlay/)** | Client presentation such as labels, forms, and grids. | SPA and React Native clients |
| **Declarative tool document** (`mcp-tools.json`) | Declared agent tools and what they read or write. | AI assistants over MCP |

## Related

- [Authoring MCP Tools](/BifrostQL/guides/mcp-tool-authoring/): design patterns, folding lookups into fewer tools, and planning around the tool budget.
- [MCP Server (Agent Tools)](/BifrostQL/guides/mcp-server/): stdio and Streamable HTTP hosting, authentication modes, and the nine built-in tools.
- [Host Options Reference](/BifrostQL/reference/host-options/): `McpAuthOptions`, `McpToolPolicyOptions`, `McpToolBudgetOptions`, and registration methods.
- [Profiles](/BifrostQL/guides/profiles/): named metadata rule sets for pinning an MCP endpoint to a restricted schema view.
- [App Metadata Overlay](/BifrostQL/concepts/app-metadata-overlay/): client UI presentation settings kept separate from tool documents.
- [Authorization Policies](/BifrostQL/guides/authorization/): tenant scoping, row filters, and column policies enforced under every tool.
