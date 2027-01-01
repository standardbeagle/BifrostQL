---
title: "Authoring Declarative MCP Tools in BifrostQL"
description: "Define domain-specific MCP tools in JSON for BifrostQL: fold related tables, gate writes and roles, stay within the tool budget, and validate at startup."
---

Suppose your AI assistant already knows a customer's ID (for example `1` for Ada Park) and somebody asks which of Ada's orders are still open. `bifrost_row_context`, one of BifrostQL's built-in MCP tools, can't filter related rows. You want domain tools like `get_customer_context` that return one row with its filtered child rows and totals in a single call, or scoped writes like `ship_order`. A declarative tool document (`mcp-tools.json`) defines those tools in JSON over the [Model Context Protocol](https://modelcontextprotocol.io) (MCP, the JSON-RPC protocol assistants use to call server tools).

If you only want general exploration across every table without maintaining a tool file, use the built-in tools in the [MCP Server guide](/BifrostQL/guides/mcp-server/). For every JSON key, startup check, and filter operator, see the [Declarative MCP Tool Document Reference](/BifrostQL/reference/mcp-declarative-tools/).

## Add your first read tool

This walkthrough builds on `ShopMcpHost` from [Add MCP to your own host with sign-in](/BifrostQL/guides/mcp-server/#add-mcp-to-your-own-host-with-sign-in). Because `BifrostQL.Mcp` isn't on NuGet yet, finish that section first so these pieces are in place:

- **Host project:** `ShopMcpHost` references the source projects and configures `McpAuthMode.Bearer` in `Program.cs`.
- **Database:** Your SQL Server `shop` database is loaded from [`shop.sql`](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql).
- **Tenant rule:** `appsettings.json` keeps `dbo.orders { tenant-filter: region }` so callers only see orders in their own region (see [Row and Column Authorization Policies](/BifrostQL/guides/authorization/)).
- **Local token:** `$BIFROST_MCP_TOKEN` holds a `west`-region bearer token (`"bifrost:tenant": "west"`), and `JwtSettings__Bearer__SigningKey` is exported in the host's shell.

In `shop.sql`, customer `1` (Ada Park) has two open orders in `west` (`1` and `4`), and customer `2` (Ben Ortiz) has orders in `east` (`2` and `5`).

### Define the tool in `mcp-tools.json`

Create `mcp-tools.json` in your `ShopMcpHost` directory. Every tool document is a JSON object with `"version": 1` and a `"tools"` array. Table names must be schema-qualified (`schema.table`, matched ignoring case), so the SQL Server samples below use `dbo.customers` and `dbo.orders`; see [schema prefixes for PostgreSQL, SQLite, and MySQL](/BifrostQL/reference/mcp-declarative-tools/) in the reference.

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
    }
  ]
}
```

Because `get_customer_context` looks up a row by primary key, the caller must already know the customer ID. When an assistant only has a name such as `Ada`, it finds the ID first with `bifrost_search` or `bifrost_query` and then calls `get_customer_context`.

Here's how this JSON connects to your schema:

- `"type": "id"` marks `customerId` as a primary-key parameter, and `"table": "dbo.customers"` names its table so BifrostQL validates the key type at startup and coerces incoming values at call time.
- `byId` points the root lookup at that `id` parameter (`"customerId"`). See [composite primary keys](/BifrostQL/reference/mcp-declarative-tools/) in the reference.
- `relation` names the foreign-key relationship on `dbo.customers` (`"orders"`). Call `bifrost_describe_table` from the MCP Server guide (which lists `foreignKeysOut` and `foreignKeysIn`) if you aren't sure what BifrostQL named a relationship.
- `as` chooses the output property name in the returned JSON (`"openOrders"` and `"orderHistory"`), which lets you include `orders` twice with different filters or limits.

Every include must declare a non-empty `fields` list or at least one `aggregate` measure; an include with neither stops startup. Leave `fields` out when you only want totals; an empty `fields` array stops startup.

### Register the file and start the host

Open `Program.cs` in `ShopMcpHost` and add one line right after `AddBifrostMcpHttp(...)`:

```csharp
builder.Services.AddBifrostMcpTools("mcp-tools.json");
```

`AddBifrostMcpTools` opens a relative path from the process working directory, so running `dotnet run` inside `ShopMcpHost` loads `ShopMcpHost/mcp-tools.json` (a missing file stops startup). Start the host with `JwtSettings__Bearer__SigningKey` exported in that shell:

```bash
dotnet run --urls http://127.0.0.1:5000
```

At startup, BifrostQL parses `mcp-tools.json` and validates every tool against the live database model on each GraphQL endpoint that serves MCP, including any endpoint pinned to a [profile](/BifrostQL/guides/profiles/) (a named set of metadata rules that narrows what callers can see). If you misspell a table, column, or relation, the host stops at startup and names the tool and mistake:

```text
Declarative MCP tool document validation failed:
- Tool 'get_customer_context' at root.fields references unknown column 'nam' on table 'dbo.customers'.
```

See [What stops startup](#what-stops-startup) for the other common startup errors.

### Call the tool

BifrostQL serves MCP over HTTP statelessly, so a single `tools/list` or `tools/call` request with your bearer token works without an `initialize` step or a session header. With `ShopMcpHost` running and `$BIFROST_MCP_TOKEN` exported for the `west` caller, check `tools/list` to confirm `get_customer_context` appears alongside the built-in tools:

```bash
curl -s -X POST http://127.0.0.1:5000/mcp \
  -H "Authorization: Bearer $BIFROST_MCP_TOKEN" \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
```

Then call `get_customer_context` for Ada Park (`"customerId": "1"`):

```bash
curl -s -X POST http://127.0.0.1:5000/mcp \
  -H "Authorization: Bearer $BIFROST_MCP_TOKEN" \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_customer_context","arguments":{"customerId":"1"}}}'
```

The response JSON shown on this page is the `structuredContent` object inside the JSON-RPC `result`. For Ada Park, it returns the root row and `openOrders` inside a `{ "found", "data", "truncated" }` envelope:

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

These runtime rules shape what callers see in this response:

- **Missing or out-of-scope root row:** The tool returns `"found": false`, `"data": null`, and `"truncated": []`.
- **Sort order:** `sort: "-id"` orders by highest ID first (`4`, then `1`).
- **Row caps and `truncated`:** Each include is capped at 200 rows, or 50 through a many-to-many junction (a join table), narrowed further by `limit` and the server-wide `max-query-rows` ceiling. Any cut include has its `as` name listed in `truncated`, while `aggregate` counts still cover all matching rows the caller can see: with `"limit": 1`, `openOrders` returns one row and `truncated` is `["openOrders"]`, while `openOrders_count` stays `2`.
- **Many-to-one includes:** A many-to-one include comes back as an array too (for example `"customer": [{ "name": "Ada Park" }]`).
- **Tenant scoping on related rows:** When the same `west` caller asks for customer `2` (Ben Ortiz, whose orders are all in `east`), `dbo.customers` has no tenant filter, so `"found"` is still `true` with Ben's `id` and `name`, `"openOrders_count": 0`, and `"openOrders": []`. A caller signed in with no tenant value fails the whole call with an `isError` tool result (`access_denied: ...`).

## Return more detail on request and add totals

You don't have to return a large order history on every call or maintain a second tool just to fetch it.

### Hold back large includes with `detailGate`

In `get_customer_context`, `orderHistory` stayed out of the first response because it sets `"detailGate": "full"`. Whenever at least one include sets `"detailGate": "full"`, BifrostQL reserves the `detail` enum parameter (`"summary"` or `"full"`, default `"summary"`) and adds it to the tool's input schema automatically if you haven't declared it.

Calling the same tool with `"detail": "full"`:

```json
{ "customerId": "1", "detail": "full" }
```

returns the same envelope as before with one extra property inside `data`:

```json
"orderHistory": [
  { "id": 4, "status": "open" },
  { "id": 1, "status": "open" }
]
```

`orderHistory` has no status filter, so it returns all of Ada's visible orders. Both of Ada's orders in `shop.sql` are `open`, so `orderHistory` matches `openOrders` for customer `1`; for customer `3` (Chloe Webb, whose order `3` in `west` is `shipped`), `openOrders` is empty while `orderHistory` returns order `3`.

Passing any value for `detail` other than `"summary"` or `"full"` (including a non-string value) fails the call with `Invalid detail '...'. Allowed values: summary, full.`.

### Compute totals without fetching rows

The `openOrders` include asks for both `fields` and `"aggregate": { "count": true }`, which added `"openOrders_count": 2` to `data`. When the assistant only needs numbers and no child rows, leave out `fields` and keep `aggregate`; the include's `as` name isn't emitted as an array.

`aggregate` supports `count`, `sum`, `avg`, `min`, and `max` (`sum` and `avg` require a numeric column; trying to sum a text column like `status` stops startup). Each measure adds an `<as>_<measure>` property to `data` without the column's name (`<as>_count`, `<as>_sum`, `<as>_avg`, `<as>_min`, `<as>_max`). For example, on a tool rooted on `dbo.orders`, this aggregate-only include counts line items and sums their quantities:

```json
{
  "relation": "order_items",
  "as": "itemLines",
  "aggregate": { "count": true, "sum": "quantity" }
}
```

In `shop.sql`, order `1` has one trail tent and two headlamps, so that include adds two keys to `data`:

```json
"itemLines_count": 2,
"itemLines_sum": 3
```

When a root row has no matching related rows, `_count` is `0`, while `_sum`, `_avg`, `_min`, and `_max` are `null`. Every output name in one tool (root fields, each `as` that returns `fields`, and each `<as>_<measure>`) must be unique ignoring case.

The `openOrders` filter uses `{ "status": { "_eq": "open" } }`. BifrostQL validates every filter's columns and operators at startup, and include filters accept fixed values only (never `$param` references). See [aggregate keys, filter operators, and grouping syntax](/BifrostQL/reference/mcp-declarative-tools/) in the reference.

## Add write tools

Declared write tools are off by default, so read-only deployments never expose them. They don't appear in `tools/list` and can't be called until you add one property (`EnableWrites = true`) to the `McpAuthOptions` you already have in `Program.cs`:

```csharp
builder.Services.AddBifrostMcpHttp(new McpAuthOptions
{
    Mode = McpAuthMode.Bearer,
    ValidateBearerToken = _ => services!.GetRequiredService<IHttpContextAccessor>().HttpContext?.User
        is { Identity.IsAuthenticated: true } user ? user : null,
    EnableWrites = true,
});
```

Setting `EnableWrites = true` logs a startup warning and also turns on the three built-in write tools (`bifrost_insert`, `bifrost_update`, and `bifrost_delete`) for every caller who can reach the server. A role gate on your own declared tool doesn't cover those built-in tools; to restrict them by role, list them in `McpAuthOptions.ToolPolicy.RoleToolAllowList`. Your table policies still apply to every write tool.

To try each write tool below, append its JSON object to the `"tools"` array in `mcp-tools.json`, restart the host, and run `tools/list` to confirm the tool appears before calling it. Each call below goes into the `params` of the same `tools/call` request as before, as `"name"` and `"arguments"`.

### Insert a row

An `insert` tool omits `byId`, maps input parameters (`"$param"`) or fixed literals in `values`, and doesn't require `confirm`. Notice that `customerId` uses `"type": "int"` here because it fills a column in `values` rather than a `byId` primary-key lookup:

```json
{
  "name": "create_order",
  "description": "Open a new order for a customer.",
  "params": {
    "customerId": {
      "type": "int",
      "description": "Customer the order belongs to."
    }
  },
  "mutation": {
    "table": "dbo.orders",
    "action": "insert",
    "values": { "customer_id": "$customerId", "status": "open" }
  }
}
```

Calling `create_order` with `{"customerId": 2}` as the `west` caller inserts the row and returns the new identity:

```json
{ "table": "dbo.orders", "action": "insert", "result": 6 }
```

Every declared and built-in tool refuses arguments it doesn't declare and runs nothing. Sending `{"customerId": 2, "region": "east"}` to `create_order` returns an `isError` tool result:

```text
Tool 'create_order' does not take the argument 'region'. It takes: customerId. Nothing was run.
```

Because `dbo.orders` has `tenant-filter: region`, BifrostQL stamps `region = "west"` from the caller's identity automatically. Even if you hard-code `"region": "east"` in `values`, BifrostQL overwrites it with the caller's tenant. That protection depends on the table's tenant configuration, so configure [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) on any table that needs row isolation.

### Update or delete a row

`update` and `delete` tools address one row by primary key through `byId` (`"type": "id"`); the tool format has no `WHERE` clause. BifrostQL marks them with `destructiveHint: true` and adds a boolean `confirm` argument to their input schema.

`confirm` means the server requires the caller to send the JSON boolean `true`. No person is asked, and an assistant can send `"confirm": true` on its own. If you need a person to approve a change before it runs, have your MCP client ask the user first, or use BifrostQL's [chat `plan` connector](/BifrostQL/guides/chat-connectors/), which holds a proposed write until a person approves it.

```json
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
  }
}
```

Calling `ship_order` without `"confirm": true` (for example `{"orderId": "1"}`, or with the string `"confirm": "true"`) returns an `isError` tool result and leaves order `1` open:

```text
Tool 'ship_order' is destructive (update). Re-invoke with "confirm": true to proceed; no change was made.
```

Calling it with `"confirm": true`:

```json
{ "orderId": "1", "confirm": true }
```

updates the row and returns the affected row count:

```json
{ "table": "dbo.orders", "action": "update", "result": 1 }
```

When the same `west` caller sends `{"orderId": "2", "confirm": true}` for an `east`-region order, BifrostQL applies the table's tenant filter to the write, leaves order `2` unchanged, and returns `"result": 0`.

A `delete` tool omits `values` and follows the same `confirm: true` and tenant-scoping rules:

```json
{
  "name": "delete_order",
  "description": "Delete one order by primary key.",
  "params": {
    "orderId": {
      "type": "id",
      "table": "dbo.orders",
      "description": "Order primary key."
    }
  },
  "mutation": {
    "table": "dbo.orders",
    "action": "delete",
    "byId": "orderId"
  }
}
```

Calling `delete_order` with `{"orderId": "2", "confirm": true}` as `west` returns `{"table": "dbo.orders", "action": "delete", "result": 0}` because order `2` is in `east`; calling it on an order in `west` (such as order `6` created earlier) removes the row and returns `"result": 1`.

These calls changed the `shop` database (order `1` is shipped, and order `6` came and went), so reload `shop.sql` to see the earlier answers again.

## Restrict tools by role

BifrostQL gets a caller's roles from `IBifrostAuthContextFactory`, which turns each sign-in into an authenticated context (see [Authentication](/BifrostQL/guides/authentication/) for other role sources). An identity with no roles sees no role-gated tools.

The local `west` token from the MCP Server guide carries no `role` claim, so adding a role gate to `ship_order` makes `ship_order` disappear from your own `tools/list`. To try the gate locally as a manager, add `"role":["manager"]` to the payload line of the token recipe from the MCP Server guide and export the new `$BIFROST_MCP_TOKEN` (`b64url` is the helper function from that guide's recipe):

```bash
payload=$(printf '{"sub":"wes","bifrost:tenant":"west","role":["manager"],"iss":"shop-dev","aud":"shop","exp":%s}' $(($(date +%s) + 3600)) | b64url)
```

Then add `policy.allowedRoles` to `ship_order` in `mcp-tools.json` and restart the host:

```json
"policy": { "allowedRoles": ["manager"] }
```

Role matching ignores case (`Manager` matches `manager`), and an empty `allowedRoles` array (`[]`) hides the tool from every caller. You can also map role names to tool names (declared or built-in) in C# by adding `ToolPolicy` to the `McpAuthOptions` in `Program.cs` (keep the properties you already have):

```csharp
ToolPolicy =
{
    RoleToolAllowList = new Dictionary<string, IReadOnlyList<string>>
    {
        ["manager"] = ["bifrost_insert", "bifrost_update", "bifrost_delete"],
    },
},
```

Both settings feed the same check on `tools/list` and `tools/call`, which hides a tool unless the caller holds a listed role. A caller without the `manager` role doesn't see `ship_order` in `tools/list` and receives `Tool 'ship_order' is not available for the current identity.` on a direct call. Tools named by neither setting stay ungated.

## Keep your tool surface lean

An assistant picks tools from their names and descriptions, and every extra tool makes that choice harder.

### Fold related lookups together

Five thin getters (`get_customer`, `get_customer_orders`, `get_customer_address`, `get_customer_tickets`, `get_customer_invoices`) force the assistant to guess where to start and chain several calls. Fold tools together when you spot any of these patterns:

- Two tools are almost always called together.
- A tool's name looks like `<entity>_<one_field>`, meaning that field belongs on the entity tool.
- Transcripts repeatedly show the assistant calling tool A and immediately passing its output to tool B.

In BifrostQL's SQLite eval, getting a customer's open orders and their total takes two built-in calls (`bifrost_query`, then `bifrost_aggregate`) and 237 response bytes. One declared tool returns each open order's `id` and `total` in one call and 120 bytes, and the assistant adds them up.

### Write clear descriptions

- Every tool `description` must be at least 10 characters after trimming whitespace (shorter ones stop startup), and it should state what the tool answers and when to pick it instead of just naming a table.
- Every parameter should carry a `description`; leaving one out logs a warning to the application log once at startup and leaves the assistant guessing.
- Tool names should describe the business task (`get_customer_context`, `ship_order`) instead of the SQL shape (`select_customers_join_orders`).

### Stay within the tool budget

Declared tools share a budget with the built-ins. The 6 built-in read and schema tools count first, or 9 when `EnableWrites = true`. Declared write tools count only when writes are enabled.

By default, BifrostQL logs a startup warning once when the total passes 12 tools (`WarnThreshold`) and stops startup past 24 (`HardCap`):

| Writes | Built-in tools | First declared tool that warns | Maximum declared tools |
| --- | --- | --- | --- |
| Off | 6 | 7th | 18 |
| On | 9 | 4th | 15 |

Treat the warning as a prompt to consolidate thin tools before raising the cap. To change the thresholds, add `ToolPolicy` to the `McpAuthOptions` in `Program.cs`, and keep the properties you already have:

```csharp
ToolPolicy =
{
    Budget = { WarnThreshold = 16, HardCap = 32 },
},
```

## What stops startup

Every structural and schema check runs at startup, so mistakes show up in only two places: when the host starts, or as an `isError` tool result on a call. If a later schema reload would break a declared tool, the reload fails and the host keeps serving the old schema.

The table below lists the startup mistakes you're most likely to hit:

| Mistake | Startup message |
| --- | --- |
| Missing file or unknown JSON property | `Failed to load declarative MCP tool document from '<path>': ...` |
| Unknown table, column, or relation | `Declarative MCP tool document validation failed:` with `- Tool '<name>' at ... references unknown ...` |
| A parameter that nothing uses (a parameter counts as used when it is `byId`, referenced in mutation `values`, or `detail` with a `detailGate: "full"` include) | `Tool '<name>' at params.<p> is declared but never used.` |
| `default` set on a `byId` parameter | `Tool '<name>' at params.<p>.default is ignored: a byId parameter must be sent on every call.` |
| `sum` or `avg` on a non-numeric column | `... .aggregate.sum column '<col>' is not numeric.` |
| Parameter reference (`$param`) inside an include `filter` | `... .filter uses '$<p>', but a filter cannot use parameters; the text would be matched as written.` |
| Include with neither `fields` nor an `aggregate` measure | `... include declares neither 'fields' nor an 'aggregate' measure, so it returns nothing.` |
| Total tools past `HardCap` | `MCP tool surface declares <N> tools, exceeding the hard cap of 24 (warn threshold 12). Consolidate related operations into fewer, richer tools, or raise McpToolBudgetOptions.HardCap deliberately.` |

Invalid `limit` (below `1`), `detailGate` values other than `"full"`, wrong-typed `default` values, `root.byId` parameters whose type isn't `"id"`, duplicate tool or output names, built-in tool name collisions, and invalid `sort` or `filter` syntax also stop startup; see [every startup rule and message](/BifrostQL/reference/mcp-declarative-tools/) in the reference.

## Host over stdio

To run declared tools over stdio instead of HTTP, follow [Let the assistant launch the host (stdio)](/BifrostQL/guides/mcp-server/#let-the-assistant-launch-the-host-stdio) in the MCP Server guide, which registers `McpAuthOptions` as a singleton, sends console logs to stderr, and adds `AddProtocolAdapter<BifrostMcpAdapter>()` inside `AddBifrostQL`. Then add `builder.Services.AddBifrostMcpTools("mcp-tools.json");` the same way you do for HTTP.

## Load from a stream or custom source

Two additional `AddBifrostMcpTools` overloads load the tool document from non-file stores with async I/O at host start:

- `AddBifrostMcpTools(Func<CancellationToken, Task<Stream>> openStream, string description = "stream")` opens a stream once at startup and disposes it after parsing.
- `AddBifrostMcpTools(IDeclarativeToolDocumentSource source)` reads from a custom source implementing `OpenReadAsync(CancellationToken)`.

See [Registration](/BifrostQL/reference/mcp-declarative-tools/#registration) in the reference for stream-loading examples.

## Related

- [MCP Server (Agent Tools)](/BifrostQL/guides/mcp-server/): hosting over stdio or Streamable HTTP, project references, bearer token setup, and the built-in tool surface.
- [Declarative MCP Tool Document Reference](/BifrostQL/reference/mcp-declarative-tools/): full JSON schema, composite keys, parameter types, filter operators, and all startup rules.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/): tenant pinning, row scope, and column policies enforced beneath every declared tool.
- [Authentication](/BifrostQL/guides/authentication/): JWT bearer tokens, claim mapping, roles, and sign-in configuration.
- [Chat Connectors](/BifrostQL/guides/chat-connectors/): human-approved writes with the `plan` connector.
