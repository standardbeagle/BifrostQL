---
title: "BifrostQL Declarative MCP Tool Document Reference"
description: "JSON reference for BifrostQL declarative MCP tools: parameters, root byId reads, relation includes, role gating, off-by-default writes, and startup checks."
---

The declarative MCP tool document defines domain-specific agent tools
(`get_customer_context`, `create_support_ticket`) on top of the generic MCP
surface described in the [MCP Server guide](/BifrostQL/guides/mcp-server/).
Each tool is declared in JSON — a table, a key parameter, and optional related
includes or write values — and compiled against the live schema. Compiled reads
run through the same per-request transformer pipeline as every other query, so a
declared tool can only restrict what the caller's identity already allows and
cannot run arbitrary SQL.

Register a document with [`AddBifrostMcpTools`](#registration). The host loads
it once at startup and validates its shape, tables, columns, relations, and
parameter references against the live model. Remaining compile-time and
filter-operator checks run on session creation, the first `tools/list`, or the
first call (see [Validation stages](#validation-stages)).

## Separate configuration documents

The tool document is separate from schema metadata and the app-metadata overlay,
and is never merged with either:

| Document | Controls | Audience |
| --- | --- | --- |
| **Schema metadata** (`tenant-filter`, `soft-delete`, …) | Server-enforced security & semantics | The query pipeline |
| **[App-metadata overlay](/BifrostQL/concepts/app-metadata-overlay/)** | Client presentation (labels, forms, grids) | SPA / React Native clients |
| **Declarative tool document** (this page) | Which agent tools exist and what they read/write | LLM agents over MCP |

## Document shape

```jsonc
{
  "version": 1,
  "tools": [ /* one object per tool */ ]
}
```

Every object in the document uses case-sensitive `camelCase` property names. Any
unknown property on any object fails the document load.

| Key | Type | Required | Default | Notes |
| --- | --- | --- | --- | --- |
| `version` | `integer` | yes | — | Must be `1`. Any other value is rejected at load. |
| `tools` | `object[]` | yes | — | Array of tool definitions. Names must be unique and must not collide with a built-in tool (`bifrost_query`, `bifrost_row_context`, `bifrost_aggregate`, `bifrost_search`, `bifrost_insert`, `bifrost_update`, `bifrost_delete`, `bifrost_schema_overview`, `bifrost_describe_table`). |

## Tool definition

A tool declares either a read `root` or a write `mutation`, not both. A tool
with `mutation` must not declare `root` or `include`.

| Key | Type | Applies to | Required | Default | Notes |
| --- | --- | --- | --- | --- | --- |
| `name` | `string` | all | yes | — | Unique non-empty tool name (the MCP tool id). |
| `description` | `string` | all | yes | — | Non-empty string, at least 10 trimmed characters. The agent reads this to pick the tool. |
| `params` | `object` | all | no | `{}` | Map of parameter name to parameter definition. |
| `root` | `object` | read tools | yes (read) | — | The row the tool fetches. See [Root](#root-read-tools). |
| `include` | `object[]` | read tools | no | `[]` | Related data to fold into the response. See [Includes](#includes-read-tools). |
| `policy` | `object` | all | no | `{}` | Per-tool role gating. See [Policy](#policy). |
| `mutation` | `object` | write tools | yes (write) | — | The single write the tool performs. See [Mutation tools](#mutation-tools-write). |

### Params

```json
"params": {
  "customerId": { "type": "id", "table": "dbo.Customers", "description": "Customer primary key." },
  "detail":     { "type": "enum", "values": ["summary", "full"], "default": "summary", "description": "…" }
}
```

| Key | Type | Required | Default | Notes |
| --- | --- | --- | --- | --- |
| `type` | `string` | yes | — | `id`, `string`, `int` (alias `integer`), `number`, `bool` (alias `boolean`), or `enum`, lower-case. Any other value fails the document load. |
| `table` | `string` | no | `null` | For `type: "id"` only: schema-qualified table the key belongs to; validated against the model. |
| `description` | `string` | no | `null` | Recommended. A parameter with no description logs a load-time warning. |
| `values` | `string[]` | no | `null` | For `type: "enum"` only: the allowed string values. |
| `default` | `any` | no | `null` | When present, the parameter is optional and omitted from the tool's `required` input-schema list. For `enum`, the default must be a string in `values`. |

Call-time binding and validation differ between write and read tools:

- **Mutation tools:** any parameter referenced from `mutation.values` as
  `"$param"` binds its declared `default` when absent. A supplied argument that
  violates `values` or `type` is rejected before any intent is built. The
  `mutation.byId` parameter is always required at call time and does not use
  `default`.
- **Read tools:** only the `root.byId` parameter and `detail` are read at call
  time. `root.byId` is always required and validates key arity and primary-key
  column coercion. A string `detail` outside `"summary"` or `"full"` is
  rejected; a non-string JSON `detail` value falls back to the declared default
  (`"summary"` if unset). Any other declared parameter on a read tool is
  advertised in the input schema but has no effect at execution, and
  `include[].filter` cannot reference parameters.

A parameter named `detail` is reserved for [detail gating](#detail-gating): if
any include declares `"detailGate": "full"`, a declared `detail` parameter must
be `"type": "enum"` with `"values": ["summary", "full"]`.

### Root (read tools)

```json
"root": {
  "table": "dbo.Customers",
  "byId": "customerId",
  "fields": ["Id", "Name", "Email", "City"]
}
```

| Key | Type | Required | Default | Notes |
| --- | --- | --- | --- | --- |
| `table` | `string` | yes | — | Schema-qualified table name, e.g. `dbo.Customers` on SQL Server or `main.Customers` on SQLite (the examples on this page use `dbo`). Validated against the model. |
| `byId` | `string` | yes | — | Parameter name (must have `type: "id"`) carrying the primary key. Composite keys accept an array in key-column order or a `v1\|v2` string. |
| `fields` | `string[]` | yes | — | Columns to return. Accepts either the database column name or the GraphQL name; response keys use the database column name. |

The root is fetched by primary key through `IQueryIntentExecutor`, so tenant
scoping, soft-delete hiding, and column policies apply per request. An
out-of-scope key returns `found: false` and `data: null`.

### Includes (read tools)

Each `include` folds one related record set into `data`, keyed by `as`.

```json
"include": [
  { "relation": "orders", "as": "recentOrders",
    "fields": ["Id", "OrderDate", "Total", "Status"], "sort": "-Id", "limit": 5 },
  { "relation": "orders", "as": "openOrders",
    "filter": { "Status": { "_eq": "open" } },
    "fields": ["Id", "OrderDate", "Total", "Status"], "sort": "-Id", "limit": 20, "detailGate": "full" }
]
```

| Key | Type | Required | Default | Notes |
| --- | --- | --- | --- | --- |
| `relation` | `string` | yes | — | Model relationship name on the root table (single-, multi-, or many-to-many link). Validated against the model. |
| `as` | `string` | yes | — | Output key for this include in `data`. Uniqueness is not validated; a duplicate `as` overwrites the earlier include. |
| `fields` | `string[]` | no | `null` | Columns of the related table to return (accepts database or GraphQL column names). Composite foreign keys match on every column pair. |
| `filter` | `object` | no | `null` | Structured `{ "column": { "_op": value } }` predicate ANDed onto the relation, with `and`/`or` arrays. Cannot reference parameters. Supported column operators: `_eq`, `_neq`, `_lt`, `_lte`, `_gt`, `_gte`, `_contains`, `_ncontains`, `_starts_with`, `_nstarts_with`, `_ends_with`, `_nends_with`, `_like`, `_nlike`, `_in`, `_nin`, `_between`, `_nbetween`, `_null` (see [Filter operators](/BifrostQL/reference/graphql-api/#filter-operators)). Column names are validated at host start; operators are validated at call time. All values bind as SQL parameters. |
| `sort` | `string` | no | `null` | A single column on the related table, ascending; prefix `-` for descending (`"-Id"`). Accepts database or GraphQL column names; validated when the tool compiles. |
| `limit` | `integer` | no | `200` | Maximum related rows to return. Values of `0` or less are treated as absent (`200`), and values above `200` clamp to `200`. Many-to-many junction reads are capped at `50`. The server's `max-query-rows` ceiling narrows both further. Any collection cut by these bounds is named in the response's top-level `truncated` array. |
| `aggregate` | `object` | no | `null` | Returns `<as>_<measure>` values in `data`, computed over the related rows the include's `filter` and the caller's scope allow. See [Aggregate](#aggregate). |
| `detailGate` | `string` | no | `null` | `"full"` omits this include unless the call passes `"detail": "full"`. See [Detail gating](#detail-gating). |

#### Aggregate

```json
"aggregate": { "count": true, "sum": "Total", "avg": "Total", "min": "Total", "max": "Total" }
```

| Key | Type | Required | Default | Notes |
| --- | --- | --- | --- | --- |
| `count` | `boolean` | no | `false` | `true` to declare an `<as>_count` integer measure. |
| `sum` / `avg` / `min` / `max` | `string` | no | `null` | Related column to aggregate; validated against the related table. |

Each measure adds an `<as>_<measure>` field (for example `orderStats_count`) to
`data` and to the tool's output schema. The measure covers the related rows that
pass the include's `filter` and the caller's tenant, soft-delete and policy
scope. When the root row has no such related rows, every measure, `count`
included, is `null`, as on the GraphQL `_agg` field. The root table needs a
single-column primary key; a composite-key root fails the call.

#### Detail gating

An include with `"detailGate": "full"` is omitted from the default (`summary`)
response and included only when the caller passes `"detail": "full"`. When any
include is detail-gated, either declare a `detail` enum parameter
(`["summary", "full"]`) or let the tool surface add one automatically.

### Policy

```json
"policy": { "allowedRoles": ["support"] }
```

| Key | Type | Required | Default | Notes |
| --- | --- | --- | --- | --- |
| `allowedRoles` | `string[]` | no | `null` | Non-empty role names permitted to see and call the tool (matched case-insensitively). Omitting the key leaves the tool ungated; an empty array `[]` hides the tool from all callers. |

`allowedRoles` is enforced on both `tools/list` and `tools/call` through the
same gate as [`McpToolPolicyOptions.RoleToolAllowList`](/BifrostQL/reference/host-options/#mcptoolpolicyoptions).
An identity holding none of the listed roles does not see the tool in
`tools/list` and is refused if it invokes the name directly. Roles come only
from the shared `IBifrostAuthContextFactory` projection; an identity whose roles
cannot be resolved (such as a token from an unmapped OIDC issuer) has no roles,
so every role-gated tool stays hidden.

:::caution[`hiddenFieldBehavior` is not a supported key]
Declaring `hiddenFieldBehavior` fails the document load with a validation error;
the key is reserved and not enforced.

How a policy-hidden field is handled belongs to the server's transformer
pipeline, which rejects a read that selects a denied column with an
authorization error rather than omitting the column. Declare only the fields the
tool's audience is permitted to read.
:::

## Mutation tools (write)

A tool with a `mutation` block is a write tool. The entire declared-write
surface is off by default; declared write tools are listed and callable only
when the server opts in with
[`McpAuthOptions.EnableWrites = true`](/BifrostQL/reference/host-options/#mcpauthoptions)
(and an `IMutationIntentExecutor` is registered). Enabling writes logs a startup
warning.

Insert example:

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

Update example (destructive actions address one row by `byId` and require
`"confirm": true` at call time):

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

| Key | Type | Required | Default | Notes |
| --- | --- | --- | --- | --- |
| `table` | `string` | yes | — | Schema-qualified target table; validated against the model. |
| `action` | `string` | yes | — | `"insert"`, `"update"`, or `"delete"`. |
| `values` | `object` | `insert`, `update` | `{}` | Column-to-value map (database or GraphQL column names). A string `"$param"` binds the named parameter's call-time value; any other JSON value is a fixed literal. Insert and update require at least one entry; delete must not declare `values`. |
| `byId` | `string` | `update`, `delete` | `null` | Name of a declared `type: "id"` parameter carrying the positional primary key. Insert must not declare `byId`. |

Write-path safeguards:

- Every declared write runs only through `IMutationIntentExecutor` — the full
  mutation pipeline (tenant scoping, audit actor, soft-delete, field encryption,
  history hooks). The tool renders no SQL and builds no `WHERE` predicate: it
  supplies only column values, the positional primary key, and the caller's
  identity, so an out-of-scope key affects zero rows.
- A fixed literal for a security-pinned column cannot widen scope. If a document
  hard-codes `tenant_id`, the tenant transformer still pins the caller's tenant.
- Destructive actions (`update` and `delete`) carry `destructiveHint: true` and
  add a boolean `confirm` argument to the tool's input schema. An unconfirmed
  call builds no intent; pass `"confirm": true` to proceed.
- The enable gate runs before argument parsing, model lookup, or intent
  construction, so a disabled server never builds a write intent even when a
  tool is invoked by name.

## Response shape

Successful tool calls return their JSON payload in `structuredContent` and as
serialized JSON in `content[0].text`.

### Read tools

When the root row exists within the caller's scope:

```json
{
  "found": true,
  "data": {
    "Id": 42,
    "Name": "Acme Corp",
    "Email": "ops@acme.example",
    "City": "Austin",
    "recentOrders": [
      { "Id": 108, "OrderDate": "2026-04-01", "Total": 420.0, "Status": "open" }
    ]
  },
  "truncated": []
}
```

When no row matches or the key is outside the caller's scope:

```json
{
  "found": false,
  "data": null,
  "truncated": []
}
```

If any include hits its declared `limit`, the `200`-row cap, the `50`-row
many-to-many junction cap, or the server's `max-query-rows` ceiling, its `as`
name appears in `truncated` (for example `"truncated": ["recentOrders"]`).

### Write tools

```json
{
  "table": "dbo.Tickets",
  "action": "update",
  "result": 1
}
```

- `table` echoes the declared `mutation.table`.
- `action` is `"insert"`, `"update"`, or `"delete"`.
- `result` is the generated identity for `insert`, or the affected row count
  within the caller's access scope for `update` and `delete` (`0` when the row
  is missing or out of scope).

### Tool errors

Argument errors, gate refusals, and pipeline denials return an MCP tool result
with `isError: true` and the message in `content[0].text`:

| Condition | Message |
| --- | --- |
| Missing `byId` (read tool) | `Missing required parameter '<byId>' for tool '<name>'.` |
| Missing `byId` (write tool) | `Tool '<name>' requires the primary-key parameter '<byId>'.` |
| Wrong key arity (read tool) | `Table '<table>' has a primary key of <n> column(s) (<cols>) but '<byId>' supplied <m> value(s). Pass an array in that column order, or a '\|'-delimited string.` |
| Invalid `detail` string | `Invalid detail '<value>'. Allowed values: summary, full.` |
| Invalid mutation parameter type or enum value | `Parameter '<param>' of tool '<name>' must match its declared type.` / `Parameter '<param>' of tool '<name>' must be one of the declared values.` |
| Unconfirmed `update` or `delete` | `Tool '<name>' is destructive (<action>). Re-invoke with "confirm": true to proceed; no change was made.` |
| Write surface disabled | `Tool '<name>' is a write tool and the MCP write surface is disabled. Enable writes on the server to use it.` |
| Role-refused tool | `Tool '<name>' is not available for the current identity.` |
| Policy or tenant denial in pipeline | `access_denied: the server refused this request on authorization grounds — a policy denial, or a missing identity/tenant context. Try a table you are permitted to read, or ask the user to supply the missing context. The specific reason is recorded server-side only.` |

## Tool budget

Declared tools count against the same [tool budget](/BifrostQL/guides/mcp-server/)
as the built-in tools. Built-ins count first: **6** read and schema tools when
writes are off, or **9** when `EnableWrites = true` and an
`IMutationIntentExecutor` is registered. Disabled declared write tools are
neither listed nor counted toward the budget.

The defaults in
[`McpToolBudgetOptions`](/BifrostQL/reference/host-options/#mcptoolbudgetoptions)
warn past **12** total tools (`WarnThreshold`) and fail session initialization
past **24** (`HardCap`):

- **Writes off (6 built-ins):** warning starts at the 7th declared read tool;
  load fails past 18.
- **Writes enabled (9 built-ins):** warning starts at the 4th declared tool;
  load fails past 15.

Fold related lookups into one tool to stay within the budget — see the
[authoring guide](/BifrostQL/guides/mcp-tool-authoring/).

## Registration

`AddBifrostMcpTools` registers the document loader and startup validator; it
serves no endpoint on its own. Pair it with `AddBifrostQL` and an MCP transport
(`AddBifrostMcpHttp` + `MapBifrostMcp` for Streamable HTTP, or
`AddProtocolAdapter<BifrostMcpAdapter>()` for stdio):

```csharp
using BifrostQL.Mcp;
using BifrostQL.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostMcpHttp(new McpAuthOptions
{
    Mode = McpAuthMode.Bearer,
    ValidateBearerToken = token => MyJwt.Validate(token),
    EnableWrites = true, // optional; off by default
});
builder.Services.AddBifrostMcpTools("mcp-tools.json");

var app = builder.Build();
app.UseBifrostQL();
app.MapBifrostMcp(); // default route: /mcp

await app.RunAsync();
```

`AddBifrostMcpTools` has three source overloads:

```csharp
builder.Services.AddBifrostMcpTools("mcp-tools.json");        // from a file path
builder.Services.AddBifrostMcpTools(                           // from a stream, opened at host start
    ct => blobClient.OpenReadAsync(cancellationToken: ct),
    description: "blob mcp-tools.json");
// or a custom IDeclarativeToolDocumentSource
```

`AddBifrostMcpTools` reads nothing during service registration. It registers
`DeclarativeToolDocumentProvider` and the hosted `DeclarativeToolDocumentValidator`
service. The first call to `DeclarativeToolDocumentProvider.GetAsync` (started
by the validator at host start) reads the document once with async I/O and
caches the task for later callers (the stdio adapter, HTTP sessions, or host
code); a failed load stays failed. The stream overload calls its factory once at
host start and disposes the returned stream. A custom
`IDeclarativeToolDocumentSource` implements `OpenReadAsync` and must not block
on I/O.

### Validation stages

Checks run at four points in the lifecycle:

1. **Host start (`DeclarativeToolDocumentValidator`):** parses the JSON with
   async I/O, enforces strict camelCase and unknown-property rejection, checks
   tool shape (`version`, `description` length, `root` vs `mutation`, `detail`
   reservation, `policy`, `mutation` rules), and validates against the single
   default endpoint's live model (`IQueryIntentExecutor.GetModelAsync()` with no
   endpoint argument): `params.<name>.table` and enum `default`, `root.table`,
   `root.fields`, `root.byId` parameter existence, `include[].relation`,
   `include[].fields`, `include[].filter` column names, `include[].aggregate`
   columns, `mutation.table`, `mutation.values` columns and `$param` references,
   and `mutation.byId` (parameter existence, `type: "id"`, and table primary
   key). On a multi-endpoint host, this validator does not target a named
   endpoint.
2. **Server / session creation (`BifrostMcpServerFactory.CreateServerOptions`,
   at stdio startup or HTTP `initialize`):** rejects duplicate tool names,
   collisions with built-in tool names, and tool counts past
   `McpToolBudgetOptions.HardCap`.
3. **First `tools/list` (or first `tools/call` if invoked without listing):**
   compiles every read tool (`DeclarativeQueryToolCompiler.Compile`), checking
   that `root.byId` has `type: "id"`, that its `table` (if set) matches
   `root.table`, that `root.table` has a primary key, and that each
   `include[].sort` column exists on the related table. A failure here fails the
   `tools/list` response.
4. **First `tools/call`:** validates `include[].filter` operators and operator
   value shapes (`QueryToolCompiler.CompileFilter`).

After the endpoint's model changes, the model checks from stage 1 run again:

- **Schema reload** (`POST /_schema-reload`, `schema-reload-channel`,
  `IBifrostSchemaReloader`): the reload runs the stage 1 model checks on the new
  model before swapping it in. A model that host start would have refused fails
  the reload the same way. The host logs the mismatch as a server error, the
  reload reports a failure, and the previous model, which the tools match, keeps
  serving.
- **Schema reset** (`ResetSchema`, the desktop UI switching connection): the next
  model loads without a reload, so no check refuses it. Before each list and
  call, each tool is checked against the model being served (once per model). A
  tool the model breaks is left out of `tools/list` and logged at Warning with
  the mismatch. A call to it answers a tool error, "Tool '<name>' is
  unavailable: the current schema no longer has a table, column or relation it
  declares. The server log names the mismatch." The other tools keep serving.

## Complete example

A complete `mcp-tools.json` combining a detail-gated read tool and a confirmed
update tool:

```json
{
  "version": 1,
  "tools": [
    {
      "name": "get_customer_context",
      "description": "Fetch a customer with recent orders and optional open orders.",
      "params": {
        "customerId": { "type": "id", "table": "dbo.Customers", "description": "Customer primary key." },
        "detail": { "type": "enum", "values": ["summary", "full"], "default": "summary", "description": "Use full to include openOrders." }
      },
      "root": {
        "table": "dbo.Customers",
        "byId": "customerId",
        "fields": ["Id", "Name", "Email", "City"]
      },
      "include": [
        {
          "relation": "orders",
          "as": "recentOrders",
          "fields": ["Id", "OrderDate", "Total", "Status"],
          "sort": "-Id",
          "limit": 5
        },
        {
          "relation": "orders",
          "as": "openOrders",
          "filter": { "Status": { "_eq": "open" } },
          "fields": ["Id", "OrderDate", "Total", "Status"],
          "sort": "-Id",
          "limit": 20,
          "detailGate": "full"
        }
      ],
      "policy": { "allowedRoles": ["support"] }
    },
    {
      "name": "close_support_ticket",
      "description": "Mark a support ticket closed with a resolution note.",
      "params": {
        "ticketId": { "type": "id", "table": "dbo.Tickets", "description": "Ticket primary key." },
        "resolution": { "type": "string", "description": "Closing note." }
      },
      "mutation": {
        "table": "dbo.Tickets",
        "action": "update",
        "byId": "ticketId",
        "values": { "status": "closed", "resolution": "$resolution" }
      },
      "policy": { "allowedRoles": ["support"] }
    }
  ]
}
```

Sample `tools/call` request for `get_customer_context`:

```json
{
  "name": "get_customer_context",
  "arguments": {
    "customerId": "42",
    "detail": "full"
  }
}
```

Sample response (`structuredContent`):

```json
{
  "found": true,
  "data": {
    "Id": 42,
    "Name": "Acme Corp",
    "Email": "ops@acme.example",
    "City": "Austin",
    "recentOrders": [
      { "Id": 108, "OrderDate": "2026-04-01", "Total": 420.0, "Status": "open" }
    ],
    "openOrders": [
      { "Id": 108, "OrderDate": "2026-04-01", "Total": 420.0, "Status": "open" }
    ]
  },
  "truncated": []
}
```

Sample `tools/call` request for `close_support_ticket` (requires `"confirm": true`):

```json
{
  "name": "close_support_ticket",
  "arguments": {
    "ticketId": "17",
    "resolution": "Replaced card.",
    "confirm": true
  }
}
```

Sample response (`structuredContent`):

```json
{
  "table": "dbo.Tickets",
  "action": "update",
  "result": 1
}
```

## Related

- [MCP Server (Agent Tools)](/BifrostQL/guides/mcp-server/) — stdio and Streamable HTTP hosting, authentication modes, and built-in tools.
- [Authoring MCP Tools](/BifrostQL/guides/mcp-tool-authoring/) — tool design guidelines, consolidation patterns, and budget planning.
- [Host Options Reference](/BifrostQL/reference/host-options/) — `McpAuthOptions`, `McpToolPolicyOptions`, `McpToolBudgetOptions`, and registration methods.
- [App Metadata Overlay](/BifrostQL/concepts/app-metadata-overlay/) — client UI presentation overlay kept separate from tool documents.
- [Authorization Policies](/BifrostQL/guides/authorization/) — tenant scoping, row scope, and column policies enforced under every tool.
