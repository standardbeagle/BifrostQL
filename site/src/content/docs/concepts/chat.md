---
title: "How LLM Chat Works over Your Tables"
description: "How BifrostQL runs in-app LLM chat over your SQL tables, enforces caller permissions through connectors, and validates your chat configuration."
---

BifrostQL's chat module runs an in-app LLM assistant over two ordinary tables in your SQL database (`conversations` and `messages`). It stores chat history in those tables and exposes selected business tables to the language model as tools under each caller's own identity. If you want an external client such as Claude Desktop or an editor to query your database instead, use the [MCP Server](/BifrostQL/guides/mcp-server/).

## From question to stored answer

Suppose you have the `shop` database (`customers`, `products`, `orders`, `order_items`) and add `conversations` and `messages` tables to store chat history. Running chat on your ASP.NET Core host takes four pieces: sign-in settings, a provider key for the built-in Anthropic provider, `UseBifrostChat` in your pipeline (see [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/) for the working host setup), and metadata in `appsettings.json`. A host with its own completion service doesn't need that key.

Here is the metadata for `shop`. Both chat tables carry `tenant_id` and `orders` carries `region`, with `tenant-filter` comparing those columns against the caller's tenant (`"west"`), and `orders` opts into read access with `chat-connector: explore`:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.conversations { chat-conversations: enabled; chat-title: title; tenant-filter: tenant_id }",
      "dbo.messages { chat-messages: enabled; chat-role: role; chat-content: content; chat-conversation-fk: conversation_id; chat-created-at: created_at; tenant-filter: tenant_id }",
      "dbo.orders { tenant-filter: region; chat-connector: explore }"
    ]
  }
}
```

Here is what happens when a signed-in `west` user asks, "Which orders are still open?"

1. **Your UI creates a conversation and posts the question.** Your frontend calls `POST /_chat/conversations` to create conversation `1`, then sends the question to `POST /_chat/conversations/1/messages` with the caller's login cookie or bearer token. BifrostQL verifies the caller, checks that conversation `1` belongs to `west`, and inserts a `user` row into `messages` with a server-side timestamp. With only `tenant-filter` configured, everyone signed in for `west` can open conversation `1`; scoping a conversation to one user takes a policy rule of your own ([Authorization](/BifrostQL/guides/authorization/)).
2. **BifrostQL calls the model with recent history and tools.** BifrostQL loads up to 50 messages by default (`HistoryLimit`), including the message just posted, and prepends your system prompt on top if configured. It sends that history to the LLM provider along with the tools from every opted-in table, including `explore_orders` for `orders`.
3. **The model queries `orders` as the caller.** The model calls `explore_orders` filtered to `status = "open"`. BifrostQL runs that query under the `west` caller's identity, so open `west` orders `1` and `4` return while open `east` order `5` stays hidden. The model gets up to 8 model turns by default (`MaxToolIterations`). If a tool fails, BifrostQL returns a short error result to the model, while full exceptions stay in the server log.
4. **The answer streams back and lands in `messages`.** BifrostQL streams answer text and tool events over Server-Sent Events (SSE, a one-way HTTP stream), then stores the final answer text as an `assistant` row in `messages`. Each tool event carries the tool's name, its phase, and a summary of its arguments or result cut at 160 characters. A failed call's summary starts with `error: `. Tool events aren't saved to `messages`; aside from `user` and `assistant` rows, BifrostQL appends `system` rows only for write proposal outcomes.

If the model reaches that turn limit without finishing, BifrostQL ends the stream with a typed `tool-loop-limit` error and saves no assistant row. An empty model answer ends the turn with a `provider-error` and saves no assistant row either.

## What stays yours and what BifrostQL handles

Every chat request and built-in read or write applies the same [tenant filters](/BifrostQL/guides/modules/), [authorization policies](/BifrostQL/guides/authorization/), and hidden-column rules as a GraphQL request by that person. A custom connector gets the caller's context and has to pass it on itself.

| Part | Who owns it |
| --- | --- |
| Chat tables and business data | You own `conversations`, `messages`, and every business table in your database. Your backups, SQL tools, and GraphQL queries read them like any other table. |
| Frontend UI and authentication | You build the chat interface and configure ASP.NET Core authentication. BifrostQL requires a signed-in caller and uses your existing identity claims. |
| Chat endpoints and tool loop | BifrostQL serves the HTTP and SSE chat routes, writes message rows, runs the tool loop, and enforces table rules on every built-in tool call. |
| LLM provider | BifrostQL ships with an Anthropic Messages provider, or you can register your own completion service. See [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/) for setup and provider options. |

## Chat connectors

By default, the model can't reach any of your business tables. You opt individual tables in with `chat-connector` in `BifrostQL:Metadata`, choosing one or more of three types.

### `explore`

- **Can do:** The model queries rows with `explore_<table>`, capped by default at 50 rows (`ExploreRowCap`) and 20,000 characters (`ExplorePayloadCharCap`). It also runs database-side `GROUP BY` summaries with the [aggregate tool](/BifrostQL/guides/chat-connectors/#the-aggregate-tool) (`aggregate_<table>`, capped at 100 groups). Any `explore` table also brings view tools (grid, chart, and pin to dashboard) along with their `view` and `pin-proposal` events; see [Chat Connectors](/BifrostQL/guides/chat-connectors/). Pinning proposes a pin only for a view already shown in the same conversation, and the server forgets those views when it restarts.
- **Can't do:** The model can't read `visibility: hidden` columns, can't filter or sort on `encrypt` columns (projected values still decrypt or mask per caller), and never receives binary column bytes from `explore`, `aggregate`, or view tools.

:::caution[An `explore` connector on `messages` isn't limited to the active conversation]
You can add `chat-connector: explore` to `conversations` or `messages` so the model can search past chats. Both `explore_messages` and `aggregate_messages` follow the table's row rules, so the tool sees every message the caller may read across all their visible conversations. Leave `explore` off `messages` if one conversation must stay isolated from others.
:::

### `media`

- **Can do:** The model looks up rows with a `chat-media-column` and returns stored URLs for string columns or opaque references fetched through a signed-in chat route for binary columns. Turning on `chat-media-vision: enabled` on a binary column lets the model inspect an individual image up to 3,500,000 bytes by default (`MediaVisionByteCap`).
- **Can't do:** With vision off, image bytes don't reach the model, though your app can still fetch them through the signed-in media route. The model also can't read hidden columns or serve an `encrypt` media column.

### `plan`

- **Can do:** Nothing is written until somebody approves. The model proposes `insert`, `update`, or `delete` batches of up to 20 rows by default (`PlanRowCap`) for operations listed in `chat-plan-operations`, then pauses the stream until the user responds. When the user approves, BifrostQL tries the write in one transaction under the caller's identity, and the table's own rules still decide the outcome. See [Chat Connectors](/BifrostQL/guides/chat-connectors/) for pre-proposal row and column checks, `approval: enabled` tables, and rows that change before approval.
- **Can't do:** The model can't write on its own, can't call an operation you didn't allow-list (`delete` is never implied), and can't queue a second proposal while one is waiting. A denied proposal, or one left unanswered for 5 minutes by default (`PlanConfirmationTimeout`), writes no business data; the conversation gets a `system` row recording the denial and any reason the user gave, and the model receives that reason so it can revise. Approved proposals add a `system` row recording the outcome too.

If the model needs a tool outside SQL, such as calling an internal service, you can register custom connectors alongside the built-in ones. See [Chat Connectors](/BifrostQL/guides/chat-connectors/) for connector metadata keys, tool schemas, cap tuning, approval behavior, and custom connector registration.

## Your two chat tables

Each BifrostQL database configuration can declare one conversations table paired with one messages table, even if it spans multiple SQL schemas. You can use whatever table and column names you already have, mapped in `BifrostQL:Metadata` inside `appsettings.json` (or any ASP.NET Core configuration source) as shown in the `shop` example above.

| Key | Table | Purpose |
| --- | --- | --- |
| `chat-conversations` | `conversations` | The conversations table sets this key to `enabled` to opt in; no other value is valid. |
| `chat-title` | `conversations` | An optional column holds the conversation title. |
| `chat-messages` | `messages` | The messages table sets this key to `enabled` to opt in; no other value is valid. |
| `chat-role` | `messages` | A required string column stores `user`, `assistant`, or `system`. |
| `chat-content` | `messages` | A required string column stores the message text. |
| `chat-conversation-fk` | `messages` | A required single-column link points to the conversations primary key. |
| `chat-created-at` | `messages` | A required date/time column stores each message's timestamp. |

Both tables require a single-column integer primary key; composite keys and non-integer keys such as GUIDs are rejected. Use an auto-incrementing integer key (`IDENTITY` or `SERIAL`), because BifrostQL lists conversations newest first by key descending and breaks message timestamp ties by key ascending. The validator checks only that each key is an integer type.

For a single-tenant app, omit `tenant_id` from both chat tables and remove `tenant-filter: tenant_id` from their metadata. Without `tenant-filter`, every signed-in caller can open any conversation unless you add an authorization policy of your own ([Authorization](/BifrostQL/guides/authorization/)). Remove `tenant-filter: region` from `orders` as well, or a caller without a tenant claim is refused when the model queries `orders`.

You can add extra columns to either table as long as they're nullable or have a database default, because BifrostQL doesn't fill them. A `tenant-filter` column like `tenant_id` below is the exception: BifrostQL fills it from the caller's tenant on insert. The SQL below uses SQL Server syntax; other supported databases have their own syntax for identity keys, string columns, and timestamps.

```sql
CREATE TABLE dbo.conversations (
    id        INT IDENTITY PRIMARY KEY,
    tenant_id NVARCHAR(64) NOT NULL,
    title     NVARCHAR(256) NULL
);

CREATE TABLE dbo.messages (
    id              INT IDENTITY PRIMARY KEY,
    tenant_id       NVARCHAR(64) NOT NULL,
    conversation_id INT NOT NULL REFERENCES dbo.conversations(id),
    role            NVARCHAR(16) NOT NULL,
    content         NVARCHAR(MAX) NULL,
    created_at      DATETIME2 NOT NULL
);
```

## What stops a bad configuration

A missing key for the built-in Anthropic provider, invalid chat options, or an unregistered profile stops the host at startup. Chat and connector metadata are validated when BifrostQL loads your database schema; `UseBifrostChat` doesn't load the schema at startup. If that metadata is invalid, the host stays up, logs the problem, and refuses requests: GraphQL returns a configuration-invalid message, and chat returns HTTP `500` with code `configuration-error`. Run `bifrost config-validate --config appsettings.json --connection-string "<your connection string>"` before deploying to check both your rules and your live schema with the same validator ([Validating configuration](/BifrostQL/reference/configuration/#validating-configuration)); without `--connection-string`, it only parses the rules.

Schema load refuses your chat-table configuration if any of these fail:

- **Paired tables:** Your configuration must declare one conversations table and one messages table together, never one alone or more than one of either.
- **All four message keys:** `chat-messages: enabled` must appear with `chat-role`, `chat-content`, `chat-conversation-fk`, and `chat-created-at` together.
- **Known keys and values:** Every `chat-*` key must be recognized (prefix custom keys with `x-`), every opt-in token must be valid, and no value may be empty.
- **Existing columns and types:** Every mapped column must exist on its table, with string types for `chat-role` and `chat-content` and a date/time type for `chat-created-at`.
- **Single-column conversation link:** `chat-conversation-fk` must match the conversations primary key through a single-column foreign key or a [name-based match](/BifrostQL/guides/joins/#automatic-joins); composite foreign keys and `join`-only links are rejected.
- **Published, non-history tables:** Both tables must stay published (no `visibility: hidden`) and can't be change-history storage targets (history-enabled tables pass validation).

Schema load also validates connector metadata and rejects misconfigured `explore`, `media`, or `plan` tables; see [Chat Connectors](/BifrostQL/guides/chat-connectors/) for the connector validation rules.

Here is the validation error in the server log when `chat-created-at` is left out:

```text
dbo.messages [chat-messages]: 'enabled' - incomplete 'chat-messages' mapping; missing chat-created-at (all of chat-role/chat-content/chat-conversation-fk/chat-created-at are required together).
```

Add `chat-created-at: created_at` to the `dbo.messages` metadata entry and run `bifrost config-validate` again to confirm the fix.

## Related

- [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/): host setup with `UseBifrostChat`, sign-in and provider configuration, pinned profiles, and the HTTP, SSE, and [plan confirmation](/BifrostQL/guides/llm-chat/#plan-confirmations) contract.
- [Chat Connectors](/BifrostQL/guides/chat-connectors/): `explore`, `media`, and `plan` configuration, view tools, cap tuning, validation rules, and custom connectors.
- [Chat metadata reference](/BifrostQL/reference/configuration/#chat-metadata): key reference for the conversations and messages pair.
- [Chat connector metadata reference](/BifrostQL/reference/configuration/#chat-connector-metadata): key reference for `explore`, `media`, and `plan` connectors.
