---
title: "Change Data Capture with a Transactional Outbox"
description: "How BifrostQL saves outbox events in each mutation's transaction and delivers them at least once to webhooks, NATS, Postmark, or an HTTP connector."
---

Suppose Ada Park's order 1 changes to `shipped` in `dbo.orders`, and a warehouse webhook, email sender, or message queue needs to react. If your app saves the row first and calls the service afterward, a crash between the two leaves the order shipped while the warehouse never hears about it. If it calls the service first and saves afterward, a SQL rollback leaves the warehouse with news of a shipment that never happened. BifrostQL prevents both failure modes with a **transactional outbox** (a table in the same database that holds pending events): it records each **domain event** (one insert, update, or delete) inside the mutation's transaction and delivers it in the background.

If you need log-based replication, use your database engine's native replication instead. To watch the outage walkthrough video and configure a sink step by step, see [Emitting Change Events](/BifrostQL/guides/cdc-events/).

## How the transactional outbox works

When a client updates order 1 in `dbo.orders`, BifrostQL writes a row to your outbox table (`dbo.__outbox`) inside the same SQL transaction. Both statements commit together or roll back together:

- **A rollback leaves no event.** If a batch updates order 1 to `shipped` and a second action in the same batch breaks a foreign key check, SQL rolls back both the order change and the outbox insert. Order 1 stays `open`, and no event row exists.
- **A crash leaves no committed change without its event.** If the host crashes before commit, SQL rolls back the transaction with the same result. The event row is committed together with the change, so a host crash afterward can't lose it.

Once a mutation runs, the outbox writer inserts the event row inside the mutation's SQL transaction. After commit, a background dispatcher registered automatically by `AddBifrostQL` reads undelivered rows and wraps each one in a [CloudEvents 1.0](https://cloudevents.io/) envelope (a standard JSON format for event metadata and payloads). A delivery sink then sends that envelope to an HTTP webhook (`Cdc:WebhookUrl`), NATS JetStream (`Cdc:NatsUrl`), or a custom `IEventSink` registered before `AddBifrostQL`, or turns the event into a Postmark email (`Cdc:Postmark`) or an outbound request through the PostgreSQL HTTP connector (`Cdc:Http`).

### What gets captured

:::caution[Only mutations through BifrostQL are captured]
BifrostQL emits events only for writes that pass through its mutation pipeline: GraphQL mutations and BifrostQL's other front doors, such as OData, gRPC, and the PostgreSQL wire protocol (see [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/)). It doesn't install database triggers or read the transaction log (such as SQL Server CDC or PostgreSQL logical replication and WAL). Direct SQL writes from other applications, bulk loads, or manual queries produce no outbox rows, so downstream consumers silently miss those changes.
:::

A few rules decide which mutations write an outbox row and what goes in it:

- **Generated keys appear in insert events.** Because the outbox row is written after the insert in the same transaction, insert events include database-generated primary keys even when the client didn't send one.
- **Zero-row writes emit nothing.** An update or delete that matches no rows produces no outbox event.
- **A failed event write cancels the data change.** If BifrostQL can't write the outbox row, SQL rolls back the data change so no row commits without its event.
- **Single, batch, and nested writes all capture.** Single-row mutations, batches, and nested writes (a parent and its children in one mutation) all record events, with each child's foreign key filled in from its parent's generated key.
- **Repeated updates to one row in a batch give one event.** Updating order 1 to `packed` and then `shipped` in one `orders_batch` call writes a single `update` event carrying `"status": "shipped"`.
- **Filtered updates (`updateWhere`) are refused.** Because capture works one row at a time, BifrostQL rejects `updateWhere` on event-emitting tables; use a batch mutation instead (see [Configuring tables and capture rules](/BifrostQL/guides/cdc-events/#configuring-tables-and-capture-rules) for the exact error).
- **Soft deletes emit `update` events.** A soft delete updates the table's deletion column instead of deleting the row, so it produces an `update` event instead of a `delete` event.

## Turning on event capture

Create the outbox table in your database first, then add your metadata rules under `BifrostQL:Metadata` in `appsettings.json` so `:root` names the shared outbox table and each table opts in. On SQL Server's shop database, a minimal setup looks like this:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { outbox-table: dbo.__outbox; webhook-secret: made-up-signing-secret }",
      "dbo.__outbox { policy-default: deny }",
      "dbo.orders { emit-events: update; event-payload: changed }"
    ]
  }
}
```

Keep the second rule (and grant no `policy-actions` on the table) on NuGet 0.4.1326 and earlier; it's harmless on later versions (see [Outbox table schema](#outbox-table-schema)). This setup fills the outbox table; adding a webhook address to send those rows out is the next step in [Emitting Change Events](/BifrostQL/guides/cdc-events/).

Running `mutation { orders(update: { id: 1, status: "shipped" }) }` on the shop database answers `{"data":{"orders":1}}` and writes one outbox row. In that row, `aggregate` names the qualified source table and `tenant` holds the signed-in caller's tenant id (`null` when none is set). The JSON below shows six of the table's nine required columns; the other three start as `dispatched_at` `NULL`, `attempts` `0`, and `dead` `0`:

```json
{
  "id": 3,
  "aggregate": "dbo.orders",
  "op": "update",
  "tenant": null,
  "created_at": "2027-01-01T07:37:44.803Z",
  "payload": {
    "status": "shipped",
    "id": 1
  }
}
```

Consumers never see that raw table row. For webhooks, NATS, and custom sinks, the dispatcher sends the CloudEvents envelope instead, setting `subject` to the row's primary key (joining composite keys with `:`) and omitting `tenant` when it's null. Postmark and the HTTP connector build an email or a request from the row. See [The CloudEvents envelope](/BifrostQL/guides/cdc-events/#the-cloudevents-envelope) for a complete envelope and field mapping.

These five metadata keys control event capture (see [Metadata Keys](/BifrostQL/reference/metadata-keys/) for the full reference):

| Key | Where it goes | Default | What it does |
|-----|---------------|---------|--------------|
| `outbox-table` | `:root` | None (required once any table emits) | Names the qualified outbox table. |
| `webhook-secret` | `:root` | None (required for webhooks) | Comma-separated signing secrets for [secret rotation](/BifrostQL/guides/cdc-events/#secret-rotation). |
| `emit-events` | Table | None | Comma-separated subset of `insert`, `update`, and `delete` (case-insensitive) that opts the table in. |
| `event-sink` | Table | `outbox` | Selects the durable event sink (`outbox` is the only supported value). |
| `event-payload` | Table | `full` | Picks what goes into `payload`: `keys`, `changed`, or `full`. |

Today, `full` and `changed` store the same data: the written columns plus the primary key. Choosing `keys` suits sensitive tables because it stores only the primary key. Re-reading untouched and database-defaulted columns from the row for `full` mode is planned.

If you configure an outbox with no sink registered, BifrostQL logs one warning (`CDC outbox is configured ('outbox-table') but no IEventSink is registered; the dispatcher is idle. Register a sink to drain events.`) and stops polling, so adding a sink later needs a host restart. See [Delivery](/BifrostQL/guides/cdc-events/#delivery) for sink setup and which sink wins when several are configured.

## Delivery guarantees

The dispatcher drains undelivered, non-dead rows in ascending `id` order and sets `dispatched_at` once the sink succeeds. In one **pass**, the dispatcher reads 100 undelivered rows in `id` order and delivers them. Only when a failed or waiting row is among them does it read on, up to 1,000 rows, to reach the rows of other keys. After a full batch, the next pass starts at once; otherwise, it starts after 5 seconds at the latest. The 100-row batch size and the 5-second wait are fixed. A webhook that answers with a redirect counts as a failed delivery, so give the receiver's final address. Before you write a consumer, it helps to know what BifrostQL promises and what's still up to you.

### What is promised

- **At-least-once delivery.** A receiver can get the same event more than once, for example when it saves the event and the connection drops before its reply arrives. A host crash after the sink accepts the event and before `dispatched_at` is written causes the same redelivery. Consumers should deduplicate on the CloudEvents `id`, which holds the outbox row's `id` and never changes across retries.
- **Per-key ordering.** Waiting events for the same table and primary key are sent in `id` order. A failing event for order 1 holds back later events of order 1, while other keys keep delivering concurrently on the next pass. If you manually replay an older row later, it can still arrive after newer events for the same row.
- **What can delay other keys.** A webhook that answers `429` or `503` with `Retry-After` holds all of its events for 5 minutes at most by default. Also, a pass reads at most 1,000 waiting rows, so a key with 1,000 or more waiting events delays the keys behind it until its head row delivers or is dead-lettered.
- **Bounded retries and dead-lettering.** By default, BifrostQL gives up on a failing event only when both conditions hold: it's older than 72 hours from `created_at`, and it has failed at least 10 times. You can also set an attempt cap (see [Delivery](/BifrostQL/guides/cdc-events/#delivery)). Once retries run out, the dispatcher **dead-letters** the row (marks `dead` and sets it aside for operator review).
- **No payloads or secrets in logs.** Host logs record `aggregate`, `op`, `id`, and the attempt count, and never log event payloads or secrets.

### What isn't promised

- **No ordering across different keys.** Because different keys deliver concurrently, order 5 can arrive before order 1.
- **No automatic pruning by default.** BifrostQL never deletes delivered or dead-lettered outbox rows unless you set a `ttl` rule on the table (see [Data Retention](/BifrostQL/guides/retention/)). Otherwise, pruning old rows where `dispatched_at IS NOT NULL` is an operator maintenance job.
- **No automatic replay after dead-lettering.** Once a row is marked `dead`, it stays in the outbox until you fix the downstream problem and replay it with `OutboxRequeue.RequeueAsync` or a SQL `UPDATE`, or archive and delete it in SQL.

See [Delivery](/BifrostQL/guides/cdc-events/#delivery) for retry timing and concurrency settings, [Sink health check](/BifrostQL/guides/cdc-events/#sink-health-check) to monitor sink health, and [Diagnosing and replaying failed deliveries](/BifrostQL/guides/cdc-events/#diagnosing-and-replaying-failed-deliveries) for replay and pruning queries.

### Several hosts

Every host that registers BifrostQL runs its own dispatcher. When several hosts share one database, add the two optional claim columns (`claimed_by` and `claimed_until`) to your outbox table. On SQL Server, PostgreSQL, and MySQL 8, each host locks and claims rows under its token for a two-minute lease before delivering, skipping rows another host is locking right now (`UPDLOCK, READPAST, ROWLOCK` on SQL Server, `FOR UPDATE SKIP LOCKED` on PostgreSQL and MySQL 8):

- **Two live hosts don't deliver the same row while a lease holds.** Each pass skips rows under another host's active claim, though a delivery longer than the two-minute lease can still be picked up by another host and repeated.
- **Per-key order holds across hosts.** A row held by another host also holds back every later event for that key on this host, so waiting events for a key are sent in `id` order whichever host sends them.
- **A stopped host's rows recover automatically.** Each host renews a row's claim right before delivering it. When a host stops, its claims expire after two minutes and another host delivers those rows.
- **Database clocks govern every lease.** Leases use the database server's clock (`SYSUTCDATETIME()` on SQL Server, `CURRENT_TIMESTAMP` on PostgreSQL, `UTC_TIMESTAMP(6)` on MySQL), so host clocks don't need to agree. A fast host clock never steals a live claim, and a slow one still picks up an expired claim.

To add the claim columns to an existing outbox table:

```sql
-- SQL Server
ALTER TABLE dbo.__outbox ADD claimed_by NVARCHAR(64) NULL, claimed_until DATETIME2 NULL;
-- Postgres
ALTER TABLE public.__outbox ADD COLUMN claimed_by TEXT NULL, ADD COLUMN claimed_until TIMESTAMPTZ NULL;
-- MySQL
ALTER TABLE __outbox ADD COLUMN claimed_by VARCHAR(64) NULL, ADD COLUMN claimed_until DATETIME(6) NULL;
```

Without the claim columns, only one host may drain the outbox, because a second host reads and delivers the same rows. SQL Server, PostgreSQL, and MySQL log a warning once when the outbox lacks claim columns. SQLite accepts `claimed_by` and `claimed_until` as nullable `TEXT` columns too, though it logs no warning without them because it has no row locks.

### Several databases on one host

:::caution[Single-endpoint dispatcher]
An **endpoint** is one database published at one address. On a host with several databases, the dispatcher drains only the first endpoint by path, in the order of the path names. Webhook delivery reads `webhook-secret` from that same endpoint. When more than one endpoint is registered, the host logs a warning once and leaves the other endpoints' outboxes undrained.
:::

## Outbox table schema

Because BifrostQL publishes an existing database, you create the outbox table yourself before **model load** (when BifrostQL reads the schema and your metadata rules).

:::caution[API access to the outbox table]
In versions after NuGet 0.4.1326, the table `outbox-table` names is closed to API callers over GraphQL and every other protocol by default, while the outbox writer and dispatcher keep working. You can open it for operators to read, while API writes are never allowed (see [Let operators read the outbox](/BifrostQL/guides/cdc-events/#let-operators-read-the-outbox) for the rule). Keep reads limited to operators because `payload` holds every captured column, including any column a policy hides on the source table. On NuGet 0.4.1326 and earlier, keep `dbo.__outbox { policy-default: deny }` in your metadata and grant no `policy-actions` on the table.
:::

At model load, BifrostQL checks that all nine required columns exist by name, while choosing compatible column types is up to you. The two optional claim columns are needed only when more than one host drains the same outbox (see [Several hosts](#several-hosts)).

| Column | Expected type | What it holds |
|--------|---------------|---------------|
| `id` | Auto-increment integer primary key | Unique row id that sets the drain order. |
| `aggregate` | Non-null string | Qualified source table name, such as `dbo.orders`. |
| `op` | Non-null string | Operation name: `insert`, `update`, or `delete`. |
| `payload` | Non-null JSON or text | JSON event body shaped by `event-payload`. |
| `tenant` | Nullable string | The signed-in caller's tenant id, or `NULL` when none is set. |
| `created_at` | Non-null UTC timestamp (or UTC text on SQLite) | UTC time of the mutation. |
| `dispatched_at` | Nullable UTC timestamp (or UTC text on SQLite) | UTC time the row was delivered or excluded by a subscription (a row is waiting when `dispatched_at` is `NULL` and `dead` is false). |
| `attempts` | Non-null integer (default `0`) | Failed delivery count, incremented on each failure. |
| `dead` | Non-null boolean or 0/1 integer (default `false`/`0`) | `true`/`1` once the row runs out of retries. |
| `claimed_by` | Optional. Nullable string (64 characters is enough) | Token of the host currently claiming the row. |
| `claimed_until` | Optional. Nullable UTC timestamp (or UTC text on SQLite) | UTC time the claim expires so another host can take the row. |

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

## Subscription routing

A model-level **subscription** filters outbox rows by table and tenant and removes sensitive columns from payloads before a sink receives them. With no `subscription-*` key set, every event is eligible for delivery. Once you set any `subscription-*` key, only rows from tables listed in `subscription-tables` leave the outbox, so omitting `subscription-tables` delivers nothing. When a tenant filter is set, the row's `tenant` must match it exactly (after trimming), and rows without a tenant never match. Column redaction ignores the case of column names and never removes primary-key columns. Excluded rows get `dispatched_at` stamped right away so they don't recirculate, which means they won't be sent if you widen the subscription later. See [Subscription filtering and redaction](/BifrostQL/guides/cdc-events/#subscription-filtering-and-redaction) for key syntax and how subscriptions interact with Postmark and HTTP connector rows.

## Configuration validation

Invalid `Cdc:*` settings in `appsettings.json` stop the host at startup and name the bad setting. Invalid CDC metadata rules behave differently: the web host still starts, every GraphQL request to that endpoint answers HTTP 200 with one constant error (`The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.`), and the server log names the broken rule. Before any write runs, model load catches these metadata mistakes:

- **Invalid option values**: Model load rejects unrecognized operations in `emit-events`, unknown values in `event-sink` or `event-payload`, unknown `subscription-*` keys, and `subscription-tables` entries that name a table missing from the database.
- **Missing outbox or columns**: It also rejects any table setting `emit-events` without a model-level `outbox-table`, an `outbox-table` that doesn't exist, or an outbox missing any of the nine required columns.
- **Partial claim columns**: An outbox table must define both `claimed_by` and `claimed_until`, or neither, because model load refuses a table with only one.
- **Missing webhook signing secret**: When `outbox-table` is set and `Cdc:WebhookUrl` is the active sink on the first endpoint by path, model load refuses a missing, blank, or comma-only `webhook-secret` and logs `:root [webhook-secret]: no secret is set, but 'Cdc:WebhookUrl' sends the outbox's events to a webhook, and a delivery is never sent unsigned. Set the secret the receiver checks signatures with.` Because `Cdc:WebhookUrl` is a host setting, `bifrost config-validate` doesn't catch this mistake.

## Related

- [Emitting Change Events](/BifrostQL/guides/cdc-events/): watch the outage demo video, configure webhooks, NATS, Postmark, or the PostgreSQL HTTP connector, inspect the full CloudEvents envelope, and replay or prune rows.
- [Mutations](/BifrostQL/guides/mutations/): single-row, batch, and nested writes that write to the outbox.
- [Module System](/BifrostQL/guides/modules/): tenant context keys and authorization policies.
