---
title: "Authoring Declarative MCP Tools in BifrostQL"
description: "Design declarative BifrostQL MCP tools in JSON: consolidate lookups with includes, manage the 12/24 tool budget, gate destructive writes, and validate at boot."
---

BifrostQL ships a fixed set of generic MCP tools (schema, query, aggregate,
search — see the [MCP Server guide](/BifrostQL/guides/mcp-server/)). On top of
those you can author domain-specific tools with the
[declarative tool document](/BifrostQL/reference/mcp-declarative-tools/).

## Consolidate, don't proliferate

Prefer one rich tool over many thin ones.

An agent picks tools from their names and descriptions. Five near-identical
customer getters (`get_customer`, `get_customer_orders`, `get_customer_address`,
`get_customer_tickets`, `get_customer_invoices`) force the agent to fan out
several calls, burn context re-reading envelopes, and guess which tool to start
with. One consolidated tool answers the question in a single call.

Save the document as a JSON object with `version` (`1`) and a `tools` array.
Table names must be schema-qualified (`schema.Table`): `dbo.Customers` on SQL
Server, `public.customers` on PostgreSQL, `main.Customers` on SQLite (the schema
is always `main`), and `<database>.customers` on MySQL. The examples on this
page use SQL Server's `dbo`.

```json
{
  "version": 1,
  "tools": [
    {
      "name": "get_customer_context",
      "description": "Fetch a customer with their open orders and, when detail is full, recent order history.",
      "params": {
        "customerId": { "type": "id", "table": "dbo.Customers", "description": "Customer primary key." }
      },
      "root": {
        "table": "dbo.Customers",
        "byId": "customerId",
        "fields": ["Id", "Name", "Email", "City"]
      },
      "include": [
        {
          "relation": "orders",
          "as": "openOrders",
          "filter": { "Status": { "_eq": "open" } },
          "fields": ["Id", "OrderDate", "Total", "Status"],
          "sort": "-Id",
          "limit": 5
        },
        {
          "relation": "orders",
          "as": "orderHistory",
          "fields": ["Id", "OrderDate", "Total", "Status"],
          "sort": "-Id",
          "limit": 20,
          "detailGate": "full"
        }
      ]
    }
  ]
}
```

When an agent calls `get_customer_context` with default `summary` detail:

```json
{ "customerId": "42" }
```

The tool returns the root row and its non-gated `fields` includes inside a
`{ "found", "data", "truncated" }` envelope (`data` is `null` when `found` is
`false`):

```json
{
  "found": true,
  "data": {
    "Id": 42,
    "Name": "Acme Corp",
    "Email": "ops@acme.example",
    "City": "Austin",
    "openOrders": [
      { "Id": 108, "OrderDate": "2026-04-01", "Total": 420.0, "Status": "open" }
    ]
  },
  "truncated": []
}
```

Because `orderHistory` sets `"detailGate": "full"`, it is omitted above and the
tool's input schema automatically adds a `detail` enum (`"summary"` or `"full"`,
default `"summary"`). Passing `{ "customerId": "42", "detail": "full" }`
includes `orderHistory` in `data`. With generic tools, the same lookup takes
separate `bifrost_query` calls for the customer and each related table; a
consolidated declared tool folds the root row and its `fields` includes into
one call and one response envelope. BifrostQL's eval suite measures this on a
"customer's open orders and their total" task: the generic tools take two calls
(`bifrost_query`, then `bifrost_aggregate`) and 237 response bytes, and one
declared tool with a filtered `fields` include takes one call and 120 bytes.

### Signs you should consolidate

- Two tools that are almost always called together.
- A tool whose name is `<entity>_<one_field>` — fold the field into the entity tool.
- An agent transcript that repeatedly calls tool A, then immediately tool B with A's output.

## Mind the tool budget

Declared tools share a budget with the built-ins. The 6 built-in read and schema
tools count first (9 when `EnableWrites = true` and an `IMutationIntentExecutor`
is registered). Declared write tools count only when writes are enabled.

By default BifrostQL logs a warning once the total passes 12 tools and fails
load past 24 (`McpToolBudgetOptions.WarnThreshold` and `.HardCap`):

- With writes off (6 built-ins): the warning fires at the 7th declared tool and
  load fails past 18.
- With writes enabled (9 built-ins): the warning fires at the 4th declared tool
  and load fails past 15.

Treat the warning as a prompt to consolidate thin tools before raising
`HardCap`. Configure custom thresholds on `McpAuthOptions.ToolPolicy`:

```csharp
var mcpAuth = new McpAuthOptions
{
    Mode = McpAuthMode.Bearer,
    ValidateBearerToken = token => MyJwt.Validate(token),
    ToolPolicy =
    {
        Budget = { WarnThreshold = 16, HardCap = 32 },
    },
};
```

### Restrict tools by role

To hide a declared tool from callers who lack a role, add `policy.allowedRoles`
to its JSON definition:

```json
"policy": { "allowedRoles": ["support"] }
```

You can also map role names to tool names in C# through
`McpAuthOptions.ToolPolicy.RoleToolAllowList`:

```csharp
mcpAuth.ToolPolicy.RoleToolAllowList = new Dictionary<string, IReadOnlyList<string>>
{
    ["support"] = ["get_customer_context", "close_support_ticket"],
};
```

Both settings feed the same fail-closed gate on `tools/list` and `tools/call`.
A caller without a matching role does not see the tool and receives
`Tool '<name>' is not available for the current identity.` on a direct call.
An empty `allowedRoles` array hides the tool from all callers. Tools named by
neither setting stay ungated.

## Fold related data with includes

Choose the include shape that matches what the agent needs from the related
table:

| Include key | Behavior |
| --- | --- |
| `fields`, `sort`, `limit` | Returns a bounded array of related rows under `as` (such as `"openOrders"`, newest five). `limit` can only narrow the built-in cap of 200 rows (50 for a many-to-many junction read) and the server's `max-query-rows` ceiling. Any cut include is named in the response's `truncated` array. |
| `filter` | Scopes the related rows with a structured `{ "Column": { "_op": value } }` predicate (supports `and`/`or` groups). Column names are validated at startup and values bind as SQL parameters. |
| `detailGate: "full"` | Keeps expensive or rarely needed relations out of the default `summary` response and returns them only when the caller passes `"detail": "full"`. |
| `aggregate` | Returns `<as>_<measure>` values (such as `openOrders_count`, `openOrders_sum`) in `data`, computed over the related rows the include's `filter` and the caller's scope allow. A root row with no such related rows gets `null`. |

The compiler matches every column of a composite primary key or composite
foreign key automatically. Pass composite `id` values as an array in key-column
order or as a `v1|v2` delimited string.

## Write tools: off by default, and confirmed

Declared mutation tools map parameters onto a single write through the full
mutation pipeline (`IMutationIntentExecutor`).

1. **They are off by default.** Declared write tools are neither listed nor
   callable until the server sets `McpAuthOptions.EnableWrites = true`; enabling
   writes logs a startup warning. A read-only deployment never exposes them.
2. **Supply values and a key, without a `WHERE` clause.** For `update` and
   `delete`, declare a `byId` parameter (`"type": "id"`) for the positional
   primary key; the pipeline ANDs the caller's scope onto the write, so an
   out-of-tenant key writes zero rows. The DSL has no predicate field for writes.
3. **Destructive actions require confirmation.** `update` and `delete` tools
   carry `destructiveHint: true`, add a boolean `confirm` argument to their input
   schema, and build no intent unless the call passes `"confirm": true`.

An `insert` tool omits `byId` and maps parameters (`$param`) or fixed literals
in `values`:

```json
{
  "name": "create_support_ticket",
  "description": "File a support ticket for the caller's tenant.",
  "params": {
    "subject": { "type": "string", "description": "Ticket subject." },
    "body":    { "type": "string", "description": "Ticket body." }
  },
  "mutation": {
    "table": "dbo.Tickets",
    "action": "insert",
    "values": { "subject": "$subject", "body": "$body", "status": "open" }
  }
}
```

A fixed literal like `"status": "open"` sets a default. A fixed literal for a
security column (such as `tenant_id`) cannot widen scope because the pipeline's
transformer still pins the caller's tenant.

An `update` (or `delete`) tool addresses one row with `byId`:

```json
{
  "name": "close_support_ticket",
  "description": "Mark a support ticket closed with a resolution note.",
  "params": {
    "ticketId":   { "type": "id", "table": "dbo.Tickets", "description": "Ticket primary key." },
    "resolution": { "type": "string", "description": "Closing note." }
  },
  "mutation": {
    "table": "dbo.Tickets",
    "action": "update",
    "byId": "ticketId",
    "values": { "status": "closed", "resolution": "$resolution" }
  }
}
```

Calling `close_support_ticket` without `"confirm": true`:

```json
{ "ticketId": "17", "resolution": "Replaced card." }
```

returns an `isError` tool result without touching the database:

```text
Tool 'close_support_ticket' is destructive (update). Re-invoke with "confirm": true to proceed; no change was made.
```

Re-invoking with `"confirm": true`:

```json
{ "ticketId": "17", "resolution": "Replaced card.", "confirm": true }
```

executes the update and returns the affected row count (`0` if the row is
outside the caller's scope):

```json
{ "table": "dbo.Tickets", "action": "update", "result": 1 }
```

## Write for the agent

- **Descriptions are prompts.** Every description must be at least 10 characters.
  Say what the tool answers and when to use it, not just what table it hits.
- **Describe every parameter.** An undescribed parameter logs a load-time
  warning and leaves the agent guessing.
- **Name tools by intent.** Prefer task names (`get_customer_context`) over SQL
  shape (`select_customers_join_orders`).

## Ship it

Register the tool document alongside your BifrostQL endpoint and MCP transport.
For Streamable HTTP:

```csharp
var mcpAuth = new McpAuthOptions
{
    Mode = McpAuthMode.Bearer,
    ValidateBearerToken = token => MyJwt.Validate(token),
    // EnableWrites = true, // opt-in for insert/update/delete tools
};

builder.Services.AddBifrostQL(o => { /* configure database endpoint */ });
builder.Services.AddBifrostMcpHttp(mcpAuth, endpoint: "/graphql");
builder.Services.AddBifrostMcpTools("mcp-tools.json");

var app = builder.Build();
app.MapBifrostMcp("/mcp");
```

For stdio hosting, register `mcpAuth` as a singleton, add
`AddProtocolAdapter<BifrostMcpAdapter>()` inside `AddBifrostQL`, and call
`AddBifrostMcpTools(...)` the same way.

Two additional overloads load documents from non-file stores with async I/O at
host start:

- `AddBifrostMcpTools(Func<CancellationToken, Task<Stream>> openStream, string description = "stream")`
  opens a stream once at startup and disposes it after parsing.
- `AddBifrostMcpTools(IDeclarativeToolDocumentSource source)` accepts a custom
  source implementing `OpenReadAsync(CancellationToken)`.

Every table, column, relation, and parameter reference is checked against the
live model at host start. A reference to a missing table, column, relation, or
parameter stops the host at startup with the failing path:

```text
System.InvalidOperationException: Declarative MCP tool document validation failed:
- Tool 'get_customer_context' at root.fields references unknown column 'Emai' on table 'dbo.Customers'.
```

To verify a tool after the host starts cleanly, connect an MCP client (or MCP
Inspector) to `/mcp` with a valid bearer token (in `Bearer` mode), call
`tools/list` to confirm the tool and its generated schema appear, and invoke
`tools/call` with sample arguments to inspect the `{ "found", "data", "truncated" }`
or `{ "table", "action", "result" }` payload. See the
[DSL reference](/BifrostQL/reference/mcp-declarative-tools/) for every key.

## Related

- [MCP Server (Agent Tools)](/BifrostQL/guides/mcp-server/) — hosting over stdio or Streamable HTTP, auth modes, and the built-in tool surface.
- [Declarative MCP Tool Document Reference](/BifrostQL/reference/mcp-declarative-tools/) — full JSON schema, parameter types, filter operators, and policy keys.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — tenant pinning, row scope, and column policies enforced beneath every declared tool.
