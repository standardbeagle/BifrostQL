---
title: "LLM Chat and Tool Connectors over SQL Tables"
description: "Configure BifrostQL's LLM chat module over your own conversations and messages tables, with explore, binary/URL media, and human-confirmed plan write tools."
---

The chat module runs LLM chat over your own database tables. You bring a
conversations table and a messages table (any names, any extra columns), and metadata
maps them onto the roles the chat surface needs. Because the tables are ordinary
published tables you own, the rest of BifrostQL composes with them unchanged:
`tenant-filter` scopes conversations per tenant, `encrypt` protects message content at
rest, and `history` records a change trail of the chat itself.

The built-in completion provider is the Anthropic API (`AnthropicChatCompletionService`), from
the `BifrostQL.Anthropic` package and its `AddBifrostAnthropic()` call,
configured under `BifrostQL:Chat` with `ANTHROPIC_API_KEY` as a fallback and an optional
`BaseUrl` for Anthropic-Messages-compatible gateways. To use another LLM provider,
register your own `IChatCompletionService` and leave out `AddBifrostAnthropic()`.

:::note
This page covers the **chat pair metadata, fail-fast validation, and connector
architecture** (the tool-use loop, media tools, and human-gated plan writes). The
HTTP/SSE endpoint contract is covered in the
[LLM Chat Endpoints guide](/BifrostQL/guides/llm-chat/).
:::

## Metadata

Exactly **one conversations table paired with one messages table** per model:

```text
dbo.conversations {
  chat-conversations: enabled;
  chat-title: Title
}

dbo.messages {
  chat-messages: enabled;
  chat-role: Role;
  chat-content: Content;
  chat-conversation-fk: ConversationId;
  chat-created-at: CreatedAt
}
```

| Key | Table | Description |
|-----|-------|-------------|
| `chat-conversations` | conversations | Opt-in marker; the only valid value is `enabled` |
| `chat-title` | conversations | Optional title column |
| `chat-messages` | messages | Opt-in marker; the only valid value is `enabled` |
| `chat-role` | messages | Role column (`user`/`assistant`/...); string-typed |
| `chat-content` | messages | Message body column; string-typed |
| `chat-conversation-fk` | messages | Column referencing the conversations table's primary key |
| `chat-created-at` | messages | Message timestamp column; date/time-typed |

A conforming schema (SQL Server syntax; any supported dialect works with an integer
identity primary key, string role/content columns, a date/time timestamp, and a
single-column foreign key):

```sql
CREATE TABLE dbo.conversations (
    Id    INT IDENTITY PRIMARY KEY,
    Title NVARCHAR(256) NULL
);

CREATE TABLE dbo.messages (
    Id             INT IDENTITY PRIMARY KEY,
    ConversationId INT NOT NULL REFERENCES dbo.conversations(Id),
    Role           NVARCHAR(16) NOT NULL,
    Content        NVARCHAR(MAX) NULL,
    CreatedAt      DATETIME2 NOT NULL
);
```

Enable the chat endpoints in your ASP.NET Core pipeline after `UseAuthentication`, and
configure the provider key through `BifrostQL:Chat:ApiKey` or the `ANTHROPIC_API_KEY`
environment variable (`BifrostQL:Chat:Model` defaults to `claude-opus-4-8`;
`BifrostQL:Chat:MaxTokens` defaults to `64000`; `BifrostQL:Chat:BaseUrl` accepts an
optional `https` URL for Anthropic-Messages-compatible gateways):

```csharp
app.UseAuthentication();
app.UseBifrostChat(chat =>
{
    chat.Path = "/_chat";
    chat.SystemPrompt = "Answer questions about the order database.";
});
app.UseBifrostEndpoints();
```

## Validation

Model load rejects an invalid configuration:

- Unknown `chat-*` keys and unknown opt-in tokens are rejected; present-but-empty
  values are errors, not omissions.
- The messages mapping is all-or-nothing: `chat-role`, `chat-content`,
  `chat-conversation-fk`, and `chat-created-at` are required together.
- Exactly one conversations table and one messages table — and never one without
  the other.
- Every mapped column must exist on its table; role/content must be string-typed and
  created-at date/time-typed.
- Both chat tables need a **single-column, integer-typed primary key**. Composite and
  non-integer keys (including GUIDs) are rejected. Conversations list newest first by
  key descending, and message paging breaks `created-at` ties by key ascending; that
  ordering reflects creation order only for a monotonic integer identity key.
- `chat-conversation-fk` must reference the conversations primary key through a
  declared **single-column** foreign key or a [name-based match](/BifrostQL/guides/joins/#automatic-joins)
  (for example `ConversationId` matching a `conversation(s)` table whose key has the
  same type). The `join` metadata key does not create this link. A
  composite foreign key that includes the column is rejected by name.
- Both chat tables must be **published** (not `visibility: hidden`) and must not be
  change-history **targets**. They *may* be history-**enabled** — recording the chat's
  own change trail composes.

Example model-load validation errors:

```text
  dbo.conversations [chat-conversations]: 'enabled' - primary-key column 'Id' has type 'uniqueidentifier', but the chat surface lists conversations newest first by ordering on this key descending; that ordering is only creation order for a monotonic integer-typed key (bigint/bigserial/int/int2/int4/int8/integer/mediumint/serial/smallint/smallserial/tinyint). Use an integer identity key for this chat table.

  dbo.messages [chat-messages]: 'enabled' - incomplete 'chat-messages' mapping; missing chat-created-at (all of chat-role/chat-content/chat-conversation-fk/chat-created-at are required together).
```

## Chat connectors

Beyond the conversation store, any table can be exposed **to the chat LLM as an
LLM tool** by declaring connector types on it:

```text
dbo.orders { chat-connector: explore,plan; chat-plan-operations: insert,update }

dbo.documents {
  chat-connector: media;
  chat-media-column: Image;
  chat-media-vision: enabled;
  chat-media-caption: Caption;
  chat-tool-description: Scanned contract documents
}
```

- **`explore`** — the model can read and query the table. Any published table
  qualifies; no extra columns needed. `visibility: hidden` columns are excluded
  from the tool entirely, encrypted columns cannot be filter/sort predicates
  (their values still project, decrypted or masked per the caller's roles), and
  results are capped at `ExploreRowCap` (default `50` rows) and
  `ExplorePayloadCharCap` (default `20,000` characters) with explicit truncation notes.
  The table also gets an `aggregate_<table>` tool: a `GROUP BY` the database runs
  (count, distinct count, sum, average, min, max, by column or date period, top-N),
  at most 100 groups with `truncated: true` past that. See
  [The aggregate tool](/BifrostQL/guides/chat-connectors/#the-aggregate-tool).
  The messages-table caveat below applies to it too.
- **`media`** — the model can look up an image/file column (`chat-media-column`)
  and hand out references to it. The serving mode is derived from the column type
  — a binary column serves bytes through the auth-gated media route, a string
  column serves stored URLs — and `chat-media-vision: enabled` (binary mode only)
  lets the model view images itself. See [Media tools](#media-tools) below.
- **`plan`** — the model can propose gated writes, limited to the
  `chat-plan-operations` allow-list. `delete` is never implied; it must be listed
  explicitly, and the table must have a primary key.

Model load rejects invalid connector configuration as well: unknown tokens, stray
media/plan keys without their type token, missing or wrongly-typed columns,
encrypted `chat-media-column` columns, and unpublished or history-target tables are
all rejected.
The chat pair tables themselves **may** be connectors — "explore my own
conversation history" is a legitimate tool, and the row-scope transformers guard
connector reads exactly as they guard the chat store's. Note the scope that
implies: an explore tool on the **messages table is tenant-scoped, not
conversation-scoped** — the model can read messages from any conversation within
the caller's tenant, by design. If a chat surface must not see sibling
conversations, do not mark the messages table `explore`.

Custom connectors implement `IChatConnector` and register with
`AddChatConnector<T>()` (mirroring `AddFilterTransformer`). A connector owns both
the tool definitions the model sees — prescriptive *when-to-call* descriptions,
incorporating `chat-tool-description` when present — and the execution behind
them. Tool names must be unique across all connectors; a collision fails fast
with an error naming both connectors and the tool.

```csharp
builder.Services.AddBifrostQL(options => options
    .AddChatConnector<MyCustomConnector>());
```

### The tool-use loop

When any connector exposes tools, the completion becomes a **multi-turn tool
loop** inside the completion service:

1. The request carries every connector tool. When the model stops to call tools,
   **all** tool calls of the turn execute under the **caller's own auth
   context**: in parallel, or one at a time in tool-block order when the turn
   includes a confirmation-gated `plan_*` tool, so at most one write proposal waits
   for the user — reads and writes ride the intent executors with tenant
   isolation, policy, and the rest of the transformer pipeline applied, exactly
   like any other transport. There is no ambient identity.
2. All results return to the model in one message (the Anthropic `tool_result`
   contract) and the loop continues until the model finishes its answer.
3. A connector failure is fed back to the model as an `is_error` tool result —
   the model sees the error text (for an unexpected exception, only
   `Tool '<name>' failed: <ExceptionType>.`; the detail goes to the server log) and recovers; the stream itself never crashes on
   a tool fault.
4. The loop is capped at `MaxToolIterations` model turns (default **8**,
   configurable on `BifrostChatOptions`). Exceeding the cap is a **typed
   error** — the SSE stream ends with `error {code:"tool-loop-limit"}` and **no
   assistant row is persisted**.

Tool activity streams live as SSE `tool` events (`{name, phase, summary}`,
`phase` ∈ `call`/`result`) interleaved with the text deltas, so clients can show
progress. The persistence contract is unchanged by tools: the assistant row is
the **final answer text only** — the tool transcript is streamed, not stored.

A typical tool-backed SSE stream:

```text
event: message-accepted
data: {"userMessageId":7,"conversationId":42}

event: tool
data: {"name":"explore_orders","phase":"call","summary":"{\"filters\":{\"status\":{\"_eq\":\"pending\"}},\"limit\":10}"}

event: tool
data: {"name":"explore_orders","phase":"result","summary":"{\"rows\":[{\"id\":101,\"status\":\"pending\",\"total\":48.50}]}"}

event: delta
data: {"text":"There is 1 pending order (#101 for $48.50)."}

event: done
data: {"assistantMessageId":8,"stopReason":"complete"}
```

When a completion reaches `MaxToolIterations` without finishing, the stream ends with
a terminal `error` event and no assistant row is stored:

```text
event: error
data: {"code":"tool-loop-limit","message":"The completion exceeded the tool-use iteration cap of 8 model turns without finishing an answer."}
```

### Media tools

A `chat-connector: media` table becomes one `media_<table>` lookup tool. It
shares the explore tool's `filters`/`sort`/`limit`/`offset` input surface (same
hidden-column and encrypted-predicate rules; the media content column itself is
never a predicate) but its result shape is **fixed** — no columns projection:

```json
{"rows": [{"id": 7, "caption": "Contract page 1",
           "mediaReference": "bifrost-media://documents/7"}]}
```

The `chat-media-column` cannot be field-encrypted (`encrypt`). Media serving streams
the raw column value without decrypting it, so model load rejects encrypted media
columns.

The `mediaReference` depends on the serving mode derived from the media column's
type:

- **URL mode** (string column) — the stored URL, verbatim. The client uses it
  directly; the server never fetches it.
- **Binary mode** (binary column) — the opaque reference
  `bifrost-media://<table>/<id>`, resolved by `GET {Path}/media/{table}/{id}` on
  the chat endpoints. The route is **auth-gated and re-authorizing**: every fetch
  reads the row through the intent executor under the caller's own context, so
  tenant isolation and policy scope apply on each request and the reference
  carries no secret — it needs no signature, no expiry, and no token store.
  Unknown tables, non-media tables, URL-mode tables, cross-tenant rows, and
  nonexistent rows all answer the same 404. The route caps served values at
  `BifrostChatOptions.MaxMediaBytes` (default `16,777,216` bytes / 16 MiB), measured
  on the database side before reading the bytes; an oversized value returns `413`
  with `code: "media-too-large"`. The response content type is sniffed from the
  bytes' magic numbers (png/jpeg/gif/webp; `application/octet-stream` otherwise) —
  the media contract has no content-type column. The bytes themselves never ride
  the lookup payload or the model conversation.

Alongside the SSE `tool` events, a media-bearing tool result is followed by one
`media` event the client renders from:

```text
event: media
data: {"toolName":"media_documents","items":[
  {"id":7,"mediaReference":"bifrost-media://documents/7","caption":"Contract page 1"}]}
```

**Vision** — setting `chat-media-vision: enabled` adds a `view_image_id` input to the
media tool. This flag is valid only on binary-mode media columns; model load rejects
it on URL columns. When the model supplies a single row id (it cannot combine
`view_image_id` with lookup arguments), the connector reads that row's bytes under the
caller's auth context and attaches them to the tool result as a base64 image block so
the model sees the image.

Vision guard rails (all returned as model-visible errors):

- The row must be visible to the caller; cross-tenant and nonexistent ids fail
  identically.
- The bytes must sniff as `image/png`, `image/jpeg`, `image/gif`, or `image/webp`.
- Raw image size cannot exceed `ChatConnectorOptions.MediaVisionByteCap` (default
  `3,500,000` bytes, keeping base64 output under the provider's ~5 MB per-image
  limit).

With vision off, `view_image_id` does not exist in the tool schema and media bytes
never leave the server.

### Plan tools: human-gated writes

A `chat-connector: plan` table becomes one tool **per operation in its
`chat-plan-operations` allow-list** — `plan_insert_<table>`,
`plan_update_<table>`, `plan_delete_<table>`. A disallowed operation has no tool
in the schema, and `delete` is never implied.

Every plan write follows five rules in order:

1. **A plan tool call never writes.** It validates the proposed rows (rejecting
   unknown and hidden columns identically, blocking database-generated columns, and
   requiring the full primary key for updates and deletes) and sends an SSE
   `confirmation` event to the client. The stream then pauses between provider turns
   with no upstream request held open until the user responds. Cap: `20` rows per
   proposal (`ChatConnectorOptions.PlanRowCap`).
2. **An approved proposal runs under the original caller's identity in one
   transaction.** Confirmed rows execute through `IMutationIntentExecutor.ExecuteBatchAsync`
   with the full mutation transformer chain (tenant stamp, policy, validation, audit,
   encryption) and in-transaction hooks (change history, CDC outbox). All rows commit
   in one transaction. A transformer veto on any row rolls the proposal back, and the
   model receives a sanitized `is_error` result.
3. **A denied proposal writes nothing.** The model receives a declined (non-error)
   tool result carrying the user's reason so it can revise the proposal. An unanswered
   proposal denies itself after `5` minutes
   (`ChatConnectorOptions.PlanConfirmationTimeout`).
4. **Each confirmation id is single-use and scoped.** The id is cryptographically
   random, bound to the requesting identity (tenant and user) and conversation, and
   expires when the waiting stream ends. An unknown, reused, cross-identity, or
   cross-conversation id returns the same `404`.
5. **Both outcomes are recorded in the conversation.** Before the stream resumes, the
   middleware appends a system-role transcript row
   (`[plan proposal <id> (<operation> on <table>): approved/denied…]`) so the stored
   history records what the user authorized.

### Limits and options

Connector limits live on `ChatConnectorOptions` (register a custom singleton before
`AddBifrostEndpoints` or `AddBifrostQL` to override defaults). Endpoint limits live on
`BifrostChatOptions` (passed to `UseBifrostChat`).

| Option | Class | Type | Default | When exceeded |
|--------|-------|------|---------|---------------|
| `ExploreRowCap` | `ChatConnectorOptions` | `int` | `50` | Truncates the result set and notes the truncation in the payload |
| `ExplorePayloadCharCap` | `ChatConnectorOptions` | `int` | `20,000` | Drops rows from the end until the payload fits and notes the omission in the payload |
| `MediaVisionByteCap` | `ChatConnectorOptions` | `int` | `3,500,000` bytes | Returns a model-visible `ChatToolInputException` error; bytes are not attached |
| `PlanRowCap` | `ChatConnectorOptions` | `int` | `20` | Returns a model-visible error naming the cap; does not trim the proposal |
| `PlanConfirmationTimeout` | `ChatConnectorOptions` | `TimeSpan` | `5` minutes | Denies the waiting proposal, writes nothing, and sends a declined tool result to the model |
| `MaxToolIterations` | `BifrostChatOptions` | `int` | `8` | Ends the SSE stream with `error {code:"tool-loop-limit"}` and persists no assistant row |
| `MaxMediaBytes` | `BifrostChatOptions` | `int` | `16,777,216` bytes (16 MiB) | Returns HTTP `413` (`media-too-large`) before reading the blob into memory |

## Related

- [LLM Chat Endpoints guide](/BifrostQL/guides/llm-chat/) — HTTP routes, SSE event shapes, and [plan confirmations](/BifrostQL/guides/llm-chat/#plan-confirmations)
- [Chat Connectors guide](/BifrostQL/guides/chat-connectors/) — operator reference for connector metadata, tool generation, caps, confirmation protocol, vision caveats, and custom connectors
- [Chat metadata reference](/BifrostQL/reference/configuration/#chat-metadata) — key table for the conversations/messages pair
- [Chat connector metadata reference](/BifrostQL/reference/configuration/#chat-connector-metadata) — key table for `explore`, `media`, and `plan` connectors
