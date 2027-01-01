---
title: "Change Data Capture with a Transactional Outbox"
description: "BifrostQL writes an outbox event in the same transaction as each insert, update, or delete, then delivers it at least once to webhooks or NATS as CloudEvents."
---

Change data capture from SQL tables lets BifrostQL emit a **domain event**
every time a row is inserted, updated, or
deleted, so downstream systems — webhooks, message queues, search indexers —
stay in sync without polling the database.

Events are written through a **transactional outbox**: the event row is written
in the *same database transaction* as the data change. Either both commit or
neither does, so an event can never be lost or fabricated relative to the write
it describes.

:::note
The feature consists of three components:

- **Outbox writer** — inserts an outbox row inside the mutation's transaction across single-row, batch, and nested writes.
- **Dispatcher** — drains the outbox in the background and wraps each row in a [CloudEvents 1.0](https://cloudevents.io/) envelope.
- **Sinks** — delivers each envelope to an HTTP webhook or NATS JetStream target.

See [Emitting Change Events](/BifrostQL/guides/cdc-events/) for sink configuration and the envelope fields.
:::

:::caution[Only mutations through the Bifrost pipeline are captured]
Events are emitted only for writes that flow through Bifrost's mutation
pipeline — GraphQL mutations and protocol adapters routed through the mutation
executor. Bifrost is not log-based CDC:

- **Out-of-band SQL writes emit nothing.** Writes from other applications, bulk
  loads, and manual SQL produce no events.
- **DB-native triggers and log-based replication are out of scope.** Bifrost does
  not read the transaction log (SQL Server CDC, Postgres logical replication / WAL)
  and does not install database triggers.

A consumer that assumes every row change produces an event will silently miss
changes made outside Bifrost. If a table is written both through Bifrost and
out-of-band, only the Bifrost writes are captured.
:::

## Metadata

A table opts in by declaring which mutations emit events. The model names the
outbox table those events are written to.

```text
dbo.orders {
  emit-events: insert,update,delete;
  event-sink: outbox;
  event-payload: changed
}

:root {
  outbox-table: dbo.__outbox;
  webhook-secret: <shared-signing-secret>
}
```

Metadata alone only writes rows to the outbox table. `AddBifrostQL` registers the
background `OutboxDispatcher` automatically, but the dispatcher stays idle until
you configure a delivery sink (`Cdc:WebhookUrl` or `Cdc:NatsUrl`, with NATS taking
precedence if both are set, and the `Cdc:Postmark` email sink in front of either for
rows whose `aggregate` starts with its prefix) or register a custom `IEventSink` in DI before
`AddBifrostQL`. See [Delivery](/BifrostQL/guides/cdc-events/#delivery) for sink
configuration.

### Table-level keys

- **`emit-events`** — comma-separated list of operations that emit an event:
  `insert`, `update`, `delete` (case-insensitive). Presence of this key is what
  opts the table in. A subset is allowed (e.g. `emit-events: insert,update`).
- **`event-sink`** — the durable sink. The only value today is `outbox`. Omitting
  the key defaults to `outbox`. (Webhook and queue delivery are drained *from* the
  outbox by the dispatcher, not named here.)
- **`event-payload`** — how much of the row is captured. Defaults to `full`.

### Model-level keys

- **`outbox-table`** — qualified name of the transactional outbox table (e.g.
  `dbo.__outbox`). **Required** once any table sets `emit-events`. The table must
  already exist in the database and carry the [outbox column contract](#outbox-table-schema).
  In versions after NuGet 0.4.1326, API callers cannot read or write it unless you
  [open it for reading](/BifrostQL/guides/cdc-events/#1-create-the-outbox-table).
- **`webhook-secret`** — comma-separated signing secret(s) the webhook sink uses
  to HMAC-sign deliveries. Multiple values enable zero-downtime
  [secret rotation](/BifrostQL/guides/cdc-events/#secret-rotation).

### Payload modes

| Mode | Captured in `payload` |
|------|-----------------------|
| `full` | The columns the mutation wrote plus the primary key (same as `changed` today). |
| `changed` | Only the columns the mutation wrote plus the primary key. |
| `keys` | Primary key columns only (consumer re-reads the row). |

`keys` is the smallest and safest for sensitive tables; `changed` and `full`
capture the mutation's written columns plus the primary key. For an `INSERT` that
includes the database-generated primary key; for an `UPDATE` it includes only the
updated columns plus the key.

:::caution
The writer runs after the write inside the same transaction, so its event commits
atomically with the change and captures database-generated primary keys on an
`INSERT` without re-reading the stored row. A full post-image re-read of
database-defaulted columns for `full` mode is a planned refinement.
:::

## Outbox table schema

Because BifrostQL publishes an existing database, you create the outbox table
yourself. Model load validates that all nine contract columns exist by name; the
writer and dispatcher expect these runtime types:

| Column | Expected type | Purpose |
|--------|---------------|---------|
| `id` | Auto-increment integer primary key | Surrogate primary key, monotonic — defines drain order. |
| `aggregate` | Non-null string | Qualified source table, e.g. `dbo.orders`. |
| `op` | Non-null string | `insert` / `update` / `delete`. |
| `payload` | Non-null JSON or text | JSON event body per the payload mode. |
| `tenant` | Nullable string | Tenant id captured from the user context. |
| `created_at` | Non-null UTC timestamp (or ISO-8601 text on SQLite) | Write timestamp. |
| `dispatched_at` | Nullable UTC timestamp (or text on SQLite) | Set by the dispatcher on delivery or subscription filtering (`NULL` = undelivered). |
| `attempts` | Non-null integer (default `0`) | Delivery attempt counter. |
| `dead` | Non-null boolean or 0/1 integer (default `false`/`0`) | Dead-letter flag once attempts are exhausted. |
| `claimed_by` | Optional. Nullable string (64 characters is enough) | The dispatcher pass that claimed the row for delivery. |
| `claimed_until` | Optional. Nullable UTC timestamp (or text on SQLite) | When that claim lapses and another host may take the row. |

The two claim columns are needed only when more than one host runs the
dispatcher against the same outbox (see
[Several hosts](#several-hosts)). Add both or neither: model load refuses an
outbox with only one of them.

### DDL

SQL Server:

```sql
CREATE TABLE dbo.__outbox (
    id             BIGINT IDENTITY(1,1) PRIMARY KEY,
    aggregate      NVARCHAR(256)   NOT NULL,
    op             NVARCHAR(16)     NOT NULL,
    payload        NVARCHAR(MAX)    NOT NULL,
    tenant         NVARCHAR(128)    NULL,
    created_at     DATETIME2        NOT NULL DEFAULT SYSUTCDATETIME(),
    dispatched_at  DATETIME2        NULL,
    attempts       INT              NOT NULL DEFAULT 0,
    dead           BIT              NOT NULL DEFAULT 0,
    -- Optional: needed only when several hosts run the dispatcher.
    claimed_by     NVARCHAR(64)     NULL,
    claimed_until  DATETIME2        NULL
);
-- Drain index: undelivered, non-dead rows in write order.
CREATE INDEX IX___outbox_undispatched ON dbo.__outbox (id) WHERE dispatched_at IS NULL AND dead = 0;
```

Postgres:

```sql
CREATE TABLE public.__outbox (
    id             BIGSERIAL PRIMARY KEY,
    aggregate      TEXT        NOT NULL,
    op             TEXT        NOT NULL,
    payload        JSONB       NOT NULL,
    tenant         TEXT        NULL,
    created_at     TIMESTAMPTZ NOT NULL DEFAULT now(),
    dispatched_at  TIMESTAMPTZ NULL,
    attempts       INT         NOT NULL DEFAULT 0,
    dead           BOOLEAN     NOT NULL DEFAULT false,
    -- Optional: needed only when several hosts run the dispatcher.
    claimed_by     TEXT        NULL,
    claimed_until  TIMESTAMPTZ NULL
);
CREATE INDEX ix___outbox_undispatched ON public.__outbox (id) WHERE dispatched_at IS NULL AND dead = false;
```

MySQL:

```sql
CREATE TABLE __outbox (
    id             BIGINT AUTO_INCREMENT PRIMARY KEY,
    aggregate      VARCHAR(256) NOT NULL,
    op             VARCHAR(16)  NOT NULL,
    payload        JSON         NOT NULL,
    tenant         VARCHAR(128) NULL,
    created_at     DATETIME(6)  NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    dispatched_at  DATETIME(6)  NULL,
    attempts       INT          NOT NULL DEFAULT 0,
    dead           TINYINT(1)   NOT NULL DEFAULT 0,
    -- Optional: needed only when several hosts run the dispatcher.
    claimed_by     VARCHAR(64)  NULL,
    claimed_until  DATETIME(6)  NULL
);
CREATE INDEX ix___outbox_undispatched ON __outbox (dead, dispatched_at, id);
```

SQLite:

```sql
CREATE TABLE __outbox (
    id             INTEGER PRIMARY KEY,
    aggregate      TEXT    NOT NULL,
    op             TEXT    NOT NULL,
    payload        TEXT    NOT NULL,
    tenant         TEXT    NULL,
    created_at     TEXT    NOT NULL DEFAULT (datetime('now')),
    dispatched_at  TEXT    NULL,
    attempts       INTEGER NOT NULL DEFAULT 0,
    dead           INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX ix___outbox_undispatched ON __outbox (id) WHERE dispatched_at IS NULL AND dead = 0;
```

## Outbox row and CloudEvents envelope

Each outbox row stores one captured change in the database (`payload` holds the
row body; the surrounding columns are the outbox metadata):

```json
{
  "id": 4821,
  "aggregate": "dbo.orders",
  "op": "update",
  "tenant": "acme",
  "created_at": "2026-07-11T22:04:11Z",
  "payload": {
    "id": 1007,
    "status": "shipped"
  }
}
```

The example uses `event-payload: changed`, so `payload` carries only the changed
column (`status`) plus the key (`id`).

Webhook and NATS consumers do not receive the raw outbox row. `OutboxDispatcher`
transforms each row into a [CloudEvents 1.0](https://cloudevents.io/) JSON
envelope before handing it to the sink:

```json
{
  "specversion": "1.0",
  "id": "4821",
  "source": "dbo.orders",
  "type": "bifrostql.dbo.orders.update",
  "subject": "1007",
  "time": "2026-07-11T22:04:11.0000000Z",
  "datacontenttype": "application/json",
  "tenant": "acme",
  "data": {
    "id": 1007,
    "status": "shipped"
  }
}
```

`subject` is the row's primary key (composite keys are joined with `:`), and the
`tenant` extension attribute is omitted when the outbox row has no tenant. See
[The CloudEvents envelope](/BifrostQL/guides/cdc-events/#the-cloudevents-envelope)
for the complete field mapping.

## Delivery guarantees

The dispatcher drains undelivered, non-dead outbox rows in `id` order and stamps
`dispatched_at` on success. Its contract:

- **At-least-once.** A crash after a sink accepts an event but before
  `dispatched_at` is stamped causes that event to be redelivered on the next pass.
  Consumers dedupe on the CloudEvents `id` (the outbox row `id`), which is
  stable across redeliveries.
- **Per-key ordering.** Events for the same `(aggregate, primary key)` are
  delivered in `id` order. Different keys are delivered concurrently, up to
  `Cdc:Delivery:MaxConcurrency` (default 4), so there is no order across keys. A transient failure head-of-line-blocks only that
  key — other keys keep flowing, so one slow row never stalls the whole stream.
  When a stuck key's pending rows fill a whole batch, the pass reads on past
  them, up to 1,000 rows, to reach the keys behind. A stuck key with more than
  1,000 queued rows still delays the keys after them until its head row is
  delivered or dead-lettered.
- **Dead-letter.** A transiently failing row is retried for its budget: 72 hours
  from `created_at` (`Cdc:Delivery:RetryFor`), with at least 10 failed attempts of
  its own, or an attempt cap when `Cdc:Delivery:MaxAttempts` is set. Then it is
  flagged `dead`: never re-dispatched, never deleted. It stays in the outbox for
  operator inspection. `aggregate`, `op`, and attempt count are logged; the
  payload and secrets never are. To replay dead-lettered rows after fixing the
  downstream failure, call `OutboxRequeue.RequeueAsync` (see
  [Diagnosing and replaying failed deliveries](/BifrostQL/guides/cdc-events/#diagnosing-and-replaying-failed-deliveries));
  to clear a row, delete or archive it in SQL.
- **Backoff.** Between retry passes the dispatcher waits a bounded exponential
  backoff with equal jitter: the cap starts at 1s (`Cdc:Delivery:BaseBackoff`), doubles
  per attempt up to 5m (`Cdc:Delivery:MaxBackoff`), and
  each wait is drawn between half the cap and the full cap (so the first retry waits
  0.5-1s).
- **Cadence.** A pass reads 100 rows, and more only past a stuck key (above). When it delivers a full batch with no
  failure, the next pass starts at once, so a backlog drains as fast as the sink
  accepts events. Once a pass comes back short, the dispatcher polls every 5 seconds.
- **Configurability.** The retry budget and back-off bounds come from the
  `Cdc:Delivery` section (see [Delivery](/BifrostQL/guides/cdc-events/#delivery)).
  Batch size (100) and poll interval (5s) are fixed constants.
- **Outbox retention.** The dispatcher never deletes rows — neither dispatched
  rows nor dead-lettered rows. Pruning rows where `dispatched_at IS NOT NULL` is
  an operator maintenance task.

### Several hosts

Every host that registers BifrostQL runs the dispatcher. When several hosts
share one database, give the outbox the two claim columns. Each pass then
claims the rows it is about to deliver. It locks them briefly, skipping rows
another host is claiming at that moment (`FOR UPDATE SKIP LOCKED` on Postgres
and MySQL 8, `UPDLOCK, READPAST, ROWLOCK` on SQL Server), and stamps them with
its token and a two-minute lease:

- **No row is delivered twice by two live hosts.** A row under another host's
  claim is left alone.
- **Per-key order holds across hosts.** A row another host holds also holds back
  every later event of its key on this host, so a key's events are delivered in
  `id` order whichever host delivers them.
- **A stopped host's rows are retried.** A pass renews a row's claim just before
  delivering it. Once a host stops, its claims lapse after two minutes and
  another host delivers those rows. A delivery that runs longer than the lease
  can be repeated, which the at-least-once contract already allows.
- **Clocks.** Claims are stamped and compared with the database server's clock
  (`SYSUTCDATETIME()` on SQL Server, `CURRENT_TIMESTAMP` on Postgres,
  `UTC_TIMESTAMP(6)` on MySQL), inside the claim statement. Host clocks need not
  agree: a host whose clock runs ahead never takes a live claim, and one whose
  clock runs behind still takes a lapsed one.

To add the columns to an existing outbox:

```sql
-- SQL Server
ALTER TABLE dbo.__outbox ADD claimed_by NVARCHAR(64) NULL, claimed_until DATETIME2 NULL;
-- Postgres
ALTER TABLE public.__outbox ADD COLUMN claimed_by TEXT NULL, ADD COLUMN claimed_until TIMESTAMPTZ NULL;
-- MySQL
ALTER TABLE __outbox ADD COLUMN claimed_by VARCHAR(64) NULL, ADD COLUMN claimed_until DATETIME(6) NULL;
```

Without the columns, only one host may drain the outbox: a second host reads and
delivers the same rows. On SQL Server, Postgres and MySQL the dispatcher logs a
warning once when the outbox has no claim columns.

:::caution[Single-endpoint dispatcher]
On a multi-database host, `OutboxDispatcher` drains only the first registered
endpoint's outbox and `WebhookEventSink` reads `webhook-secret` from that same
first endpoint. When more than one endpoint is registered, the dispatcher logs a
warning once and leaves other endpoints' outboxes undrained.
:::

## Subscription routing

A model-level **subscription** filters what the sink receives. Filtering happens
in routing, before any sink sees the event.

```text
:root {
  subscription-tables: dbo.orders,dbo.invoices;
  subscription-tenant: acme;
  subscription-redact: card_number
}
```

- **Opt-in.** With no `subscription-*` key, every event is delivered. Declaring
  any `subscription-*` key activates the subscription.
- **Fail-closed table allow-list (`subscription-tables`).** Comma-separated list
  of qualified source-table names (`schema.table`). When a subscription is active,
  an event is delivered only if its `aggregate` is listed in `subscription-tables`.
  An empty allow-list (with a subscription otherwise active) delivers nothing.
- **Tenant scoping (`subscription-tenant`).** Single tenant id, compared
  ordinally after trimming. A subscription bound with `subscription-tenant`
  receives only rows whose outbox `tenant` equals that id. A null- or
  unknown-tenant row is never delivered to a tenant-bound subscription.
- **Redaction (`subscription-redact`).** Comma-separated list of column names
  (matched case-insensitively) stripped from the payload before the sink sees
  them. A primary-key column is never stripped, even if listed — removing it
  would corrupt the CloudEvents `subject` and consumer identity.

Rows excluded by an active subscription are stamped `dispatched_at` immediately
so they are consumed and do not recirculate on later passes. Unknown
`subscription-*` keys and a `subscription-tables` entry naming a non-existent
table fail at model load, not at delivery time.

## Validation

Misconfiguration fails fast at model load rather than aborting a real write later:

- An unrecognized `emit-events` operation, `event-sink`, or `event-payload` value
  is rejected (a typo would otherwise silently never emit).
- If any table sets `emit-events` but no `outbox-table` is configured, or the
  named outbox table does not exist, or it is missing any contract column, model
  load fails with a descriptive error listing the problem.
