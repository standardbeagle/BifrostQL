---
title: "CDC Outbox Events: CloudEvents, Webhooks, and NATS"
description: "Emit transactional outbox CDC events from BifrostQL tables as CloudEvents 1.0 envelopes, and deliver them to HMAC-signed webhooks or NATS JetStream."
---

BifrostQL can emit a domain event for opted-in row mutations that run through
the BifrostQL mutation pipeline so downstream systems stay in sync without
polling. Direct SQL writes outside BifrostQL are not captured. Events are
written to a transactional outbox in the same database transaction as the data
change, so they cannot be lost or fabricated relative to the write they
describe. See
[Change Data Capture & Outbound Events](/BifrostQL/concepts/cdc-outbound-events/)
for the concept and the event envelope; this guide is the configuration
walkthrough.

## 1. Create the outbox table

BifrostQL publishes an existing database, so you create the outbox table. It must
carry the documented column contract (validated at model load). SQLite example:

```sql
CREATE TABLE __outbox (
    id            INTEGER PRIMARY KEY,
    aggregate     TEXT NOT NULL,
    op            TEXT NOT NULL,
    payload       TEXT NOT NULL,
    tenant        TEXT NULL,
    created_at    TEXT NOT NULL DEFAULT (datetime('now')),
    dispatched_at TEXT NULL,
    attempts      INTEGER NOT NULL DEFAULT 0,
    dead          INTEGER NOT NULL DEFAULT 0
);
```

See [Outbox table schema](/BifrostQL/concepts/cdc-outbound-events/#outbox-table-schema)
for SQL Server and Postgres DDL.

In versions after NuGet 0.4.1326 the outbox table is closed to API callers: no endpoint or profile of
the host serves it, for reading or writing, whatever a wildcard rule says. To let callers read it, name
it in the endpoint's base metadata, without a wildcard:

```text
main.__outbox { visibility: visible; tenant-filter: tenant; policy-actions: read[operator] }
```

`tenant-filter: tenant` shows a caller the events of their own tenant only. The `payload` column holds
every captured column of the source row, also one a policy hides on the source table, so open the outbox
to operators and not to every user. A profile may hide an opened outbox and cannot open a closed one.
Inserts, updates and deletes through the API are refused even when `policy-actions` lists them. Queue a
row with SQL, a trigger or a database function instead.

On NuGet 0.4.1326 and earlier, keep `main.__outbox { policy-default: deny }` in the metadata, and grant no
`policy-actions` on the table.

## 2. Point the model at the outbox

Add a model-level (`:root`) rule naming the outbox table. SQLite places tables
in the `main` schema (use `dbo.__outbox` on SQL Server and `public.__outbox` on
Postgres); a schema-qualified reference must match both schema and table name:

```text
:root { outbox-table: main.__outbox }
```

This is required as soon as any table opts into events; model load fails fast if
the named table is missing or does not carry the full column contract.

## 3. Opt a table into events

Declare which operations emit, and (optionally) the sink and payload mode:

```text
main.orders { emit-events: insert,update,delete; event-payload: changed }
```

- `emit-events` — any subset of `insert`, `update`, `delete`.
- `event-sink` — `outbox` (the only recognized value; omitted defaults to
  `outbox`).
- `event-payload` — `keys` (primary-key columns only), `changed` (the mutation's
  written columns plus the primary key), or `full` (the default when omitted).
  Currently, `full` and `changed` serialize the same dictionary of written
  columns plus the primary key; neither re-reads untouched or database-defaulted
  columns on an `UPDATE`.

For an update that modifies only `status` on `main.orders` (`mutation { orders(update: { id: 1007, status: "shipped" }) }`), the captured `payload` JSON is:

| Mode | Captured `payload` |
|------|--------------------|
| `keys` | `{"id":1007}` |
| `changed` | `{"id":1007,"status":"shipped"}` |
| `full` | `{"id":1007,"status":"shipped"}` |

In `appsettings.json`, place these rules in `BifrostQL:Metadata`:

```json
{
  "BifrostQL": {
    "Provider": "sqlite",
    "Metadata": [
      ":root { outbox-table: main.__outbox }",
      "main.__outbox { policy-default: deny }",
      "main.orders { emit-events: insert,update,delete; event-payload: changed }"
    ]
  }
}
```

### Verify capture

Run a GraphQL mutation against `orders`:

```graphql
mutation {
  orders(insert: { status: "pending" })
}
```

Before a sink drains the queue, query `main.__outbox` directly in SQLite:

```sql
SELECT id, aggregate, op, payload, tenant, dispatched_at, attempts, dead
FROM __outbox
ORDER BY id DESC
LIMIT 1;
```

You should see a pending row with `aggregate = 'main.orders'`, `op = 'insert'`,
a JSON `payload` containing the generated primary key and `"status":"pending"`,
`dispatched_at` as `NULL`, `attempts = 0`, and `dead = 0`.

## 4. What gets captured, on every write path

The writer runs after the row is written but inside the same transaction, so:

- Inserts capture the database-generated key. An event for a new row always
  identifies it, even when the client did not supply the id.
- Zero-row updates and deletes emit nothing. An out-of-scope tenant or policy
  no-op does not fabricate an event.
- The same capture runs for single-row writes (`orders(insert: …)`,
  `orders(update: …)`, `orders(delete: …)`), each action of
  `orders_batch(actions: […])`, and each inserted, updated, or deleted row in a
  nested `orders(sync: { … })` (TreeSync) write with child foreign keys resolved
  to the parent's generated key.

If an event cannot be written (e.g. its key could not be captured), the whole
mutation rolls back rather than committing a change with no event.

## 5. Tenancy

The event's `tenant` column is filled from the user context using the model's
`tenant-context-key` (default `tenant_id`), so multi-tenant consumers can filter
the stream per tenant.

## Delivery

Draining the outbox — retries, dead-lettering, per-key ordering, and backoff — is
handled by `OutboxDispatcher`, a background hosted service registered
automatically by `AddBifrostQL` for a single-database host and by
`AddBifrostEndpoints` for a multi-database host. If no `IEventSink` is active, the dispatcher exits without polling. If the
model has no `outbox-table`, the dispatcher checks again every poll interval, so an
outbox added by a schema reload starts draining without a restart. Until a sink runs, events accumulate
in the outbox table; writes do not wait on delivery. See
[delivery guarantees](/BifrostQL/concepts/cdc-outbound-events/#delivery-guarantees)
for the at-least-once, per-key-ordering, and dead-letter contract.

Built-in dispatcher behavior and defaults:

- **Batch size and poll cadence:** reads up to `100` undelivered, non-dead rows
  per pass in `id` order. When a full batch of `100` rows is delivered, or
  stamped as excluded by the subscription, with no failure, the next pass runs immediately; otherwise the dispatcher waits `5`
  seconds before polling again. When a key fails and the batch was full, the
  same pass reads the next `100` rows, skipping the failed keys' rows, up to
  `1,000` rows in all, so one stuck key's backlog does not hold back other keys.
- **Retry backoff:** after a transient sink failure, the dispatcher applies
  bounded exponential backoff with equal jitter: the delay doubles from a `1`-second base
  (`Cdc:Delivery:BaseBackoff`) up to a `5`-minute ceiling (`Cdc:Delivery:MaxBackoff`), and each
  wait is drawn from the upper half of that delay, so the first retry waits 0.5 to 1 second. A
  downstream's `Retry-After` is honoured, up to the ceiling.
- **Retry budget:** a transiently failing row is retried for `72` hours (`Cdc:Delivery:RetryFor`,
  measured from its `created_at`). Once it is older than that and has itself failed at least `10`
  times, its next transient failure increments `attempts` and sets `dead` to `1` (`true` on
  Postgres). The attempt floor gives a row that waited out a long pause, or that you re-queued,
  a real run of retries before its age counts. `Cdc:Delivery:MaxAttempts` adds an attempt cap
  (default none). Dead rows are never re-dispatched and never deleted. A sink that refuses a row
  permanently (`EventDeliveryResult.PermanentFailure`, for example Postmark rejecting an inactive
  recipient) dead-letters it on the first attempt, with `attempts` at `1`, and the dispatcher does
  not back off.
- **Concurrency:** a pass delivers up to `4` keys at once (`Cdc:Delivery:MaxConcurrency`), so
  one slow answer does not hold up the rest of the queue. A key's own events still go one at a
  time in `id` order; only different keys overlap, and a sink may receive up to that many calls
  at once. Set it to `1` for strictly one delivery at a time.
- **Several hosts:** when more than one host runs the dispatcher against one
  outbox, add the optional `claimed_by` and `claimed_until` columns. Each pass
  then claims the rows it delivers, so no row goes out twice and each key stays
  in `id` order across hosts. See
  [Several hosts](/BifrostQL/concepts/cdc-outbound-events/#several-hosts).
- **Single-endpoint limit:** in a multi-database host, `OutboxDispatcher` drains
  only the first registered endpoint's outbox (and logs a warning when multiple
  endpoints are registered), and `WebhookEventSink` reads `webhook-secret` from
  that same first endpoint. Outbox rows in secondary endpoints accumulate
  undelivered even when the sink is healthy.

The dispatcher resolves one `IEventSink`. Three ship: the HTTP webhook sink
(`Cdc:WebhookUrl`), the NATS sink (`Cdc:NatsUrl`) and the Postmark email sink
(`Cdc:Postmark`). When a NATS URL is configured NATS wins over the webhook. A
`Cdc:Postmark` section sits in front of that choice: rows whose `aggregate` starts
with its prefix go to Postmark, and every other row goes to NATS or the webhook. A
host that configures none of them opens no connection and idles. A Kafka sink is
not available yet.

To plug in a custom `IEventSink` (implementing `DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)` and returning `EventDeliveryResult.Delivered`, `EventDeliveryResult.TransientFailure`, or `EventDeliveryResult.PermanentFailure` to dead-letter the row at once), register your singleton before calling `AddBifrostQL`. A custom sink replaces all three built-in sinks:

```csharp
builder.Services.AddSingleton<IEventSink, CustomEventSink>();
builder.Services.AddBifrostQL(options => options.BindStandardConfig(builder.Configuration));
```

Because `BifrostQL` uses `TryAddSingleton` for both `IEventSink` and
`OutboxDispatcher`, an earlier registration takes precedence. The retry budget and back-off
come from the `Cdc:Delivery` section, so a custom dispatcher is rarely needed:

```json
{
  "Cdc": {
    "Delivery": {
      "RetryFor": "72h",
      "MaxAttempts": 0,
      "BaseBackoff": "1s",
      "MaxBackoff": "5m",
      "MaxConcurrency": 4
    }
  }
}
```

| Key | Default | Meaning |
|---|---|---|
| `Cdc:Delivery:RetryFor` | `72h` | How long a transiently failing row is retried, from its `created_at`. `0` turns the age limit off. |
| `Cdc:Delivery:MaxAttempts` | `0` (none) | An attempt cap: a row whose failed attempts reach it is dead-lettered. |
| `Cdc:Delivery:BaseBackoff` | `1s` | The first back-off step; it doubles per attempt. |
| `Cdc:Delivery:MaxBackoff` | `5m` | The back-off ceiling, which also caps a `Retry-After`. |
| `Cdc:Delivery:MaxConcurrency` | `4` | How many keys one pass delivers at once; each key's events stay in `id` order. `1` delivers one at a time. |

Durations take a number with a unit (`15s`, `30m`, `72h`, `3d`) or a .NET time span
(`3.00:00:00`). A value that does not parse fails startup, naming the key.

### Subscription filtering and redaction

Optional `:root` subscription keys filter and redact events in the dispatcher
before they reach any `IEventSink`:

```text
:root {
  outbox-table: main.__outbox;
  subscription-tables: main.orders, main.customers;
  subscription-tenant: acme;
  subscription-redact: credit_card_last4, internal_notes
}
```

- With no `subscription-*` key declared, all outbox rows are delivered.
- Declaring any `subscription-*` key activates fail-closed routing: a row is
  delivered only if its `aggregate` appears in `subscription-tables`. An active
  subscription with no `subscription-tables` delivers nothing. Rows excluded by
  the subscription are stamped `dispatched_at` so they do not recirculate on
  later polls.
- `subscription-tenant` restricts delivery to rows whose `tenant` ordinally
  matches the configured value. Rows with a null or blank `tenant` are never
  delivered to a tenant-bound subscription.
- `subscription-redact` strips the listed column names from `payload` before the
  CloudEvents envelope is built. Primary-key columns are never stripped even if
  listed, so the CloudEvents `subject` remains intact.

Every entry in `subscription-tables` must name an existing table in the model,
and present-but-empty list values (such as `","`) are rejected at model load.

### The CloudEvents envelope

Each drained outbox row is emitted as a [CloudEvents 1.0](https://cloudevents.io/)
JSON envelope. The captured `payload` (after any subscription redaction) is
parsed into the `data` JSON object; the other fields are derived from the outbox
columns:

| Field | Source | Notes |
|-------|--------|-------|
| `specversion` | — | Always `"1.0"`. |
| `id` | outbox `id` | Also the idempotency key consumers dedupe on. |
| `source` | `aggregate` | Qualified source table. |
| `type` | `aggregate` + `op` | `bifrostql.<schema>.<table>.<op>`, e.g. `bifrostql.dbo.orders.insert`. |
| `subject` | row primary key | Composite keys joined with `:`. Each key value is in its column's canonical form (the same form the history trail's `entity_id` uses), so an insert and an update addressed by `_primaryKey: ["05"]` share subject `5`. |
| `time` | `created_at` | RFC3339 UTC (trailing `Z`). |
| `datacontenttype` | — | Always `"application/json"`. |
| `tenant` | `tenant` | Optional CloudEvents extension; present only when the row has a tenant. |
| `data` | `payload` | Parsed JSON value from the captured `payload` column (after any subscription redaction). Whitespace and escaping may differ from the stored text; the webhook signs the final serialized envelope bytes. |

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

### Webhook sink

Set `Cdc:WebhookUrl` to an absolute receiver URL in `appsettings.json` (or
another ASP.NET Core configuration source):

```json
{
  "Cdc": {
    "WebhookUrl": "https://hooks.example.com/bifrost-events"
  }
}
```

The sink serializes the envelope once as UTF-8 JSON and sends an HTTP `POST`
request with `Content-Type: application/json` and two headers:

- `X-Bifrost-Signature: sha256=<hex>` — lowercase hex HMAC-SHA256 over the
  serialized request body bytes, so a receiver's HMAC of the raw received body
  matches byte-for-byte. One header value is emitted per active secret in
  `webhook-secret`.
- `Idempotency-Key: <id>` — the CloudEvents `id`, so receivers can deduplicate
  at-least-once redeliveries.

Example outbound HTTP request:

```http
POST /bifrost-events HTTP/1.1
Host: hooks.example.com
Content-Type: application/json
X-Bifrost-Signature: sha256=8f4c...
Idempotency-Key: 4821

{"specversion":"1.0","id":"4821","source":"dbo.orders","type":"bifrostql.dbo.orders.update","subject":"1007","time":"2026-07-11T22:04:11.0000000Z","datacontenttype":"application/json","tenant":"acme","data":{"id":1007,"status":"shipped"}}
```

With no active secret, the sink refuses to send an unsigned payload. The
dispatcher treats that as a transient failure and retries until the attempt
limit dead-letters the row. Any non-2xx response or transport error is also
treated as a transient failure.

Verify `X-Bifrost-Signature` against the raw request body bytes using
constant-time comparison, check all signature values when rotating secrets, and
deduplicate on `Idempotency-Key` without logging secrets or signatures. `IEventDedupeStore` in this example is your own store, not a BifrostQL type; its `TryRecordAsync` returns `false` for a key it has already recorded:

```csharp
using System.Security.Cryptography;
using System.Text;

app.MapPost("/bifrost-events", async (HttpRequest request, IEventDedupeStore dedupe) =>
{
    using var ms = new MemoryStream();
    await request.Body.CopyToAsync(ms);
    var rawBody = ms.ToArray();

    var secret = Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("WEBHOOK_SECRET")!);
    var expected = HMACSHA256.HashData(secret, rawBody);

    var headerValues = request.Headers["X-Bifrost-Signature"]
        .SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    var verified = false;
    foreach (var value in headerValues)
    {
        if (!value.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            continue;
        try
        {
            var received = Convert.FromHexString(value["sha256=".Length..]);
            if (received.Length == expected.Length && CryptographicOperations.FixedTimeEquals(received, expected))
            {
                verified = true;
                break;
            }
        }
        catch (FormatException) { }
    }

    if (!verified)
        return Results.Unauthorized();

    var idempotencyKey = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey) || !await dedupe.TryRecordAsync(idempotencyKey))
        return Results.Ok();

    // Process rawBody here. Record the key and apply the event in one transaction,
    // so a crash between the two cannot drop the event.
    return Results.Ok();
});
```

#### Secret rotation

Avoid committing plaintext signing secrets in `appsettings.json`; supply
`webhook-secret` through an ASP.NET Core secret configuration provider
(environment variables or a secret store) or a dynamic `IMetadataSource`.

`webhook-secret` accepts a comma-separated list of active secrets.
`WebhookEventSink` reads the key from the cached `IDbModel` on each delivery:

- With a dynamic `IMetadataSource`, updating the source and
  [reloading the schema](/BifrostQL/concepts/schema-generation/#reloading-the-schema)
  loads the new secrets without a process restart.
- With static `BifrostQL:Metadata` rules from `appsettings.json`, rule strings
  are captured once at host startup, so changing `webhook-secret` requires a
  host restart or deployment.

To rotate without dropping deliveries:

1. Set both secrets — `webhook-secret: old-secret,new-secret` — and reload the
   model cache or restart the host so every delivery carries one
   `X-Bifrost-Signature` value for each secret.
2. Update receivers to accept `new-secret` and confirm deliveries signed with
   the new secret verify.
3. Drop the old secret and reload or restart again:

```text
:root { webhook-secret: new-secret }
```

### NATS sink

Set `Cdc:NatsUrl` to the NATS server URL in `appsettings.json`:

```json
{
  "Cdc": {
    "NatsUrl": "nats://127.0.0.1:4222"
  }
}
```

The sink publishes each envelope through JetStream to a subject equal to its
CloudEvents `type` (`bifrostql.<schema>.<table>.<op>`) and carries the
CloudEvents `id` as the JetStream message id (`Nats-Msg-Id`), so at-least-once
redelivery de-dupes in the stream.

A row is marked dispatched only after the stream acknowledges the publish. Bind a
JetStream stream to the `bifrostql.>` subjects before enabling the sink: a publish no
stream captures, a timeout, or an error acknowledgement counts as a failed delivery, so
the dispatcher backs off, retries, and eventually dead-letters the row instead of losing
the event.

### Postmark email sink

Add a `Cdc:Postmark` section to send outbox rows as Postmark template emails:

```json
{
  "Cdc": {
    "Postmark": {
      "ServerToken": "<Postmark server API token>",
      "From": "Hourbook <noreply@example.com>",
      "AggregatePrefix": "email.",
      "MessageStream": "outbound"
    }
  }
}
```

| Key | Required | Default | Meaning |
|---|---|---|---|
| `Cdc:Postmark:ServerToken` | yes | none | Postmark server API token, sent as `X-Postmark-Server-Token`. Never logged. |
| `Cdc:Postmark:From` | yes | none | Sender address; must be a confirmed Postmark sender signature. |
| `Cdc:Postmark:AggregatePrefix` | no | `email.` | Rows whose `aggregate` starts with this prefix (case-sensitive) go to Postmark. A blank value fails startup. |
| `Cdc:Postmark:MessageStream` | no | Postmark's default stream | Message stream used when the payload names none. |
| `Cdc:Postmark:BaseAddress` | no | `https://api.postmarkapp.com/` | API base address the sink posts to. Set it to a local Postmark stand-in in tests. Must be absolute `https`, or `http` to a loopback host (`localhost`, `127.0.0.0/8`, `::1`); anything else fails startup, because the token travels in a header. |

If the section is present but `ServerToken` or `From` is missing, or `BaseAddress` is not
accepted, the host fails to start with an error naming the key. Keep the token out of `appsettings.json` in production:
use an environment variable (`Cdc__Postmark__ServerToken`) or a secret store.

Write an email by inserting an outbox row. SQL, a trigger or a `pg_cron` job can write it; the
row does not have to come from a GraphQL mutation. The `aggregate` is the prefix followed by the
Postmark template alias, and the payload carries the recipient and the template model:

```sql
INSERT INTO __outbox (aggregate, op, payload)
VALUES ('email.invitation', 'insert',
        '{"To": "ada@example.com", "Tag": "invitation",
          "TemplateModel": {"name": "Ada", "link": "https://app.example.com/i/8f2c"}}');
```

The sink sends `POST https://api.postmarkapp.com/email/withTemplate` (or `email/withTemplate`
under `Cdc:Postmark:BaseAddress`) with this body:

| Body field | Source |
|---|---|
| `From` | `Cdc:Postmark:From` |
| `To` | payload `To` (required) |
| `TemplateAlias` | the `aggregate` after the prefix (`email.invitation` → `invitation`) |
| `TemplateModel` | payload `TemplateModel`; when absent, the whole payload minus the fields in this table |
| `Cc`, `Bcc`, `ReplyTo`, `Tag` | the payload fields of the same name, when present |
| `MessageStream` | payload `MessageStream`, else `Cdc:Postmark:MessageStream`, else omitted |
| `Attachments` | payload `Attachments`, when present: an array of `{Name, Content, ContentType, ContentID?}`, `Content` base64, forwarded unchanged |
| `Metadata` | `{"bifrost-event-id": "<outbox id>"}`, so a redelivered email can be matched to its row |

An attachment rides in the payload, so SQL can attach a document it built. Postgres encodes bytes
with `encode(..., 'base64')`; strip the line breaks it inserts every 76 characters:

```sql
INSERT INTO __outbox (aggregate, op, payload)
VALUES ('email.einvoice', 'insert', jsonb_build_object(
  'To', 'billing@client.example',
  'TemplateModel', jsonb_build_object('number', 'INV-0042'),
  'Attachments', jsonb_build_array(jsonb_build_object(
    'Name', 'INV-0042.xml',
    'Content', translate(encode(convert_to(invoice_xml, 'UTF8'), 'base64'), E'\n', ''),
    'ContentType', 'application/xml'))));
```

Payload field names match case-insensitively (`to` works as well as `To`). An aggregate such as
`email.invitation` names no table, so the row is an application event: its CloudEvents `subject`
is the outbox row id, and each email is delivered on its own, with no ordering against other rows.
Do not name a real table with the prefix: a table row needs its primary key in the payload.

How each response is handled:

| Response | Result |
|---|---|
| 2xx | Delivered; the row is stamped `dispatched_at`. |
| 422 with `ErrorCode` 300 (invalid request, such as a bad `To`), 402, 403, 406 (inactive recipient), 1101 (template not found), 1109, 1122 or 1123 | Dead-lettered at once: no retry can send this message. |
| A payload with no `To`, a non-text `To`, `Cc`, `Bcc` or `ReplyTo`, or an aggregate with nothing after the prefix | Dead-lettered at once, without calling Postmark. |
| `Attachments` that is not an array of objects with a text `Name`, `Content` and `ContentType`, a `Content` that is not padded base64, or attachments over 10 MB (decoded) in total | Dead-lettered at once, without calling Postmark. |
| 429, 5xx, a timeout (30 seconds) or a network fault | The endpoint is failing, not the email: the Postmark sink backs off as a whole. No other email is sent until the back-off ends (a `Retry-After` is honoured, up to `Cdc:Delivery:MaxBackoff`); then one email is tried, and its success resumes delivery. Held emails spend no attempts, and rows for other sinks keep draining. |
| 401 or 403, or a 422 with `ErrorCode` 10 (bad token), 400 (sender signature not found), 401 (sender not confirmed), 405 (account may not send), 412 (account pending approval) or 413 (account not approved) | A configuration problem: the Postmark sink **pauses**. Every email is held without spending its attempts, the problem is logged once as an error and reported by the health check below, and one email probes the sink every 30 seconds, doubling to `Cdc:Delivery:MaxBackoff`. The first success, or a configuration reload (a rotated token), resumes delivery. |
| Any other 422 code (unknown stream) or other 4xx | Transient: the dispatcher backs off and retries for the retry budget (`Cdc:Delivery:RetryFor`, 72 hours by default). |

Postmark has no idempotency key, so the sink guards against sending an email twice itself.
Every send carries the outbox id as message metadata (`bifrost-event-id`). When a send's
outcome is unknown (a timeout, a connection dropped after the request was written, a 5xx), the
sink waits at least 30 seconds, so Postmark's search can index the message, and before sending
again asks `GET /messages/outbound?count=1&offset=0&metadata_bifrost-event-id=<id>`; a match
counts as delivered. It asks the same before any retry after a restart. If the search itself
fails, the email is sent, so mail is never held back by it. The `MessageID` Postmark returns is
logged with the event id at Information level. The search needs the server token's default
access and Postmark's message retention (45 days by default).

To see whether the sink is delivering, register its health check. It is Unhealthy while a
sink is paused on its configuration, Degraded while one backs off from a failing endpoint, and
Healthy otherwise; its description and data name the sink, the reason (a status and an error
code, never the token, an address or Postmark's message) and the next try:

```csharp
builder.Services.AddHealthChecks().AddBifrostCdcSinks();
app.MapHealthChecks("/health");
```

Host code can read the same thing from the `CdcSinkHealth` service (`Statuses`).

To exercise this path in tests without sending real email, run a Postmark stand-in that
answers `POST /email/withTemplate` on a loopback port and point the sink at it, for example
with the environment variable `Cdc__Postmark__BaseAddress=http://127.0.0.1:8025/`. The token
can be any non-blank value the stand-in accepts.

After you fix the cause (create the template, confirm the sender), replay a dead-lettered row as
described in [Diagnosing and replaying failed deliveries](#diagnosing-and-replaying-failed-deliveries).

Rows outside the prefix go to the NATS or webhook sink when one is configured. On a host with
only the Postmark section, such a row matches no sink and is dead-lettered on its first attempt, so
it stays in the outbox without holding back email. Log lines name the event id, the template alias,
the HTTP status and the Postmark error code; they never include the token, a recipient address,
the payload or Postmark's error message.

Declaring any `subscription-*` key delivers only the tables on `subscription-tables`, and that
allow-list accepts only real tables, so an active subscription drops `email.*` rows. Do not combine
the Postmark sink with a subscription.

### HTTP connector sink

Add a `Cdc:Http` section to turn outbox rows into authenticated HTTP requests to third-party APIs, with the response handed back to a SQL function. A trigger or a job asks a provider for something by inserting one row; BifrostQL sends it, retries what is transient, and calls your function with the final outcome. No application code sits between the database and the provider.

```json
{
  "Cdc": {
    "Http": { "AggregatePrefix": "http.", "ResultFunction": "public.http_result", "TimeoutSeconds": 30 }
  },
  "Connectors": {
    "ConnectionsTable": "public.integration_connections",
    "Providers": {
      "keycloak": {
        "BaseUrl": "https://auth.example.com/admin/realms/app", "Auth": "client-credentials",
        "TokenUrl": "https://auth.example.com/realms/app/protocol/openid-connect/token",
        "ClientId": "app-admin", "ClientSecret": "<secret>"
      },
      "quickbooks": {
        "BaseUrl": "https://quickbooks.api.intuit.com/v3", "Auth": "oauth2",
        "TokenUrl": "https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer",
        "ClientId": "<client id>", "ClientSecret": "<secret>"
      },
      "stripe": {
        "BaseUrl": "https://api.stripe.com", "Auth": "platform-bearer",
        "ApiKey": "<platform key>", "AccountHeader": "Stripe-Account"
      },
      "dns": { "BaseUrl": "https://cloudflare-dns.com", "Auth": "none" }
    }
  }
}
```

| Key | Required | Default | Meaning |
|---|---|---|---|
| `Cdc:Http:ResultFunction` | yes | none | `schema.function` called with `(payload jsonb, status int, headers jsonb, body text)` for every final outcome. |
| `Cdc:Http:AggregatePrefix` | no | `http.` | Rows whose `aggregate` starts with it are HTTP requests. A blank value fails startup. |
| `Cdc:Http:TimeoutSeconds` | no | `30` | Per request, token requests included (1 to 300). A timeout is transient, status `0`. |
| `Cdc:Http:AllowedHosts` | no | any public host | For requests with an absolute `url`: the hosts they may reach (`hooks.example.com`, `*.example.com`), as a comma list or an array. |
| `Cdc:Http:AllowPrivateNetworks` | no | `false` | For requests with an absolute `url`: allow loopback, private and link-local addresses. |
| `Connectors:ConnectionsTable` | for `connection_id` | none | The table holding each connection's credentials (below); `Cdc:Http:ConnectionsTable` is read when it is absent. |
| `Connectors:Providers:<name>:BaseUrl` | to send | none | The provider's https address (plain http only for loopback). A request's `path` is resolved under it and may not leave it. A provider that is only connected, never called, may leave it out. |
| `Connectors:Providers:<name>:Auth` | no | `none` | `oauth2`, `platform-bearer`, `client-credentials`, `credentials` or `none` (below). |
| `…:TokenUrl` / `…:TokenPath` | by mode | none | The OAuth token endpoint, absolute or as a path under `BaseUrl`. |
| `…:ClientId`, `…:ClientSecret` | by mode | none | The operator's OAuth client at the provider. Never logged. `TokenUrl`, `ClientId` and `ClientSecret` may instead sit under the provider's `OAuth` subsection, where the provider connect flow keeps them; one `Connectors` section serves both features. |
| `…:ClientAuth` | no | `body` | How the client authenticates at the token endpoint: `body` (form fields) or `basic` (HTTP Basic). Also read under `OAuth`. |
| `…:ApiKey` (or `…:PlatformKey`) | `platform-bearer` | none | The operator's own key. Never logged. |
| `…:AccountHeader` | no | none | `platform-bearer`: the header that carries the connection's `external_account_id` (`Stripe-Account`). |
| `…:TenantHeader` | no | none | Any mode: a header that carries the connection's `external_account_id` (`Xero-tenant-id`). |

A section missing what its mode needs fails startup with an error naming the key, never a secret's value. Keep secrets in environment variables (`Connectors__Providers__stripe__ApiKey`) or a secret store.

#### The request row

The `aggregate` is the prefix followed by any name you choose (`http.quickbooks.upsert_invoice`); the part after the prefix is logged as the operation. The payload is the request:

```sql
INSERT INTO __outbox (aggregate, op, payload, tenant)
VALUES ('http.quickbooks.upsert_invoice', 'insert', jsonb_build_object(
  'request_id', '0d6f…',                          -- yours: the result function finds its row by it
  'connection_id', 'c1a2…',                       -- or 'provider', or neither (an absolute url)
  'request', jsonb_build_object(
     'method', 'POST', 'path', 'company/123/invoice',
     'query', jsonb_build_object('minorversion', '70'),
     'headers', jsonb_build_object('Accept', 'application/json'),
     'body', jsonb_build_object('Line', '[]'::jsonb), 'body_format', 'json'))::text,
  'acct-7');
```

| Field | Meaning |
|---|---|
| `connection_id` | A row of `Connectors:ConnectionsTable`. Its `provider` column names the provider; the URL is that provider's `BaseUrl` + `path`, and the credentials are the row's and the provider's. An absolute `url` is refused. |
| `provider` | Without a connection: an installation-level provider, `BaseUrl` + `path`, credentials from configuration only (a `client-credentials` provider uses its own `ClientId`/`ClientSecret`). An absolute `url` is refused. |
| neither | `request.url` must be an absolute `https` address (loopback `http` is allowed in the Development environment), on `AllowedHosts` when set. The connection is refused when the host resolves to a loopback, private, link-local or carrier-grade NAT address, checked after DNS resolution at connect time, unless `AllowPrivateNetworks` is on. |
| `request.method` | Default `GET`. |
| `request.path` | Relative to the provider's `BaseUrl`; a leading `/` does not leave it, and `..`, `//`, a scheme or a backslash is refused. |
| `request.query` | An object; each value (or each item of an array value) is URL-encoded and appended. |
| `request.headers` | An object. `Host`, `Content-Length`, `Transfer-Encoding`, `Connection` and similar are refused, and so is `Authorization` (and the provider's account or tenant header) when the sink authenticates the request. `Content-Type` sets the body's type. |
| `request.body`, `request.body_format` | `json` (default when there is a body: the value serialized), `form` (an object, URL-encoded), `xml` (a string), or `none`. |
| `sign` | `{scheme: "hmac-sha256", header, secret, timestamp}`: signs the exact body bytes. With `timestamp` (the default) the header is `t=<unix seconds>,v1=<hex>`, the HMAC-SHA256 of `"<t>.<body>"` keyed on the secret, the form inbound hooks verify as `timestamped-hmac-sha256`; without, it is the hex HMAC of the body alone. |

A row the sink cannot send (no `request`, an unknown provider, a refused path, URL or header) is not sent at all: the result function receives status `0` and a body `{"error":"request_refused","reason":"…"}`.

#### Authentication modes

| `Auth` | What the request carries |
|---|---|
| `oauth2` | `Authorization: Bearer <access_token>` from the connection row. When `token_expires_at` has passed (30 seconds early), or the provider answers `401`, BifrostQL refreshes it once at `TokenUrl` with the row's `refresh_token` and the provider's client, writes the new tokens back to the row (encrypted, below), and sends again. The write is made only while the row still holds the refresh token the refresh started from: when a disconnect, a reconnect or another delivery's refresh changed the row meanwhile, the new token is discarded and the request goes with the access token the row holds now, or, after a disconnect, is not sent (`401`). A `401` after the refresh is final; so is a refresh the token endpoint refuses, which the result function sees as a `401`. |
| `platform-bearer` | `Authorization: Bearer <ApiKey>` (the operator's key) and `AccountHeader: <external_account_id>` of the connection. |
| `client-credentials` | A token from `TokenUrl`/`TokenPath` by the client-credentials grant: with a connection, its `api_key` and `api_secret`; without, the provider's `ClientId` and `ClientSecret`. Cached, for those credentials, until it expires (30 seconds early); a `401` drops it and fetches a new one once. A connection whose credentials were cleared or replaced never gets a token cached for the old ones. |
| `credentials` | `Authorization: Bearer <api_key>` of the connection. |
| `none` | Nothing. |

#### The connections table

`Connectors:ConnectionsTable` names a table with an `id` key and any of these columns: `provider` (a `Connectors:Providers` key), `access_token`, `refresh_token`, `token_expires_at`, `external_account_id`, `api_key`, `api_secret`. BifrostQL reads and writes them as the system, outside the GraphQL write path. A column marked for [field encryption](/BifrostQL/guides/field-encryption/) (`encrypt: aes-256-gcm; key-ref: …`) is decrypted on read and encrypted on write with its own key, so a refreshed token is never stored as plain text. Hide the secret columns from every API caller (`visibility: hidden`).

#### The outcome and the result function

| Outcome | What happens |
|---|---|
| 2xx | Final. The result function is called and the row is stamped `dispatched_at` in one transaction. |
| 408, 429, 5xx, a timeout or a network failure (status `0`) | Transient: the dispatcher retries with back-off. A `Retry-After` header is honoured, up to the five-minute back-off ceiling. On the last attempt the outcome is final: the result function is called with that status and the row is dead-lettered, in one transaction. |
| Any other status (redirects are not followed) | Final at once. The result function is called and the row is stamped `dispatched_at`: the function has handled the failure, so the row is not dead-lettered. |

The result function runs in its own transaction on the dispatcher's connection, as the system (no user context, no row policies), with the transaction setting `bifrost.tenant` set to the row's `tenant` (read it with `current_setting('bifrost.tenant', true)`). It receives the row's payload, the status, the response headers as a JSON object of lowercase names, and the body as text, cut at 1 MiB. Its call and the row's stamp commit together: when the function raises, both roll back, and the row is retried like a transient failure, so the request is sent again. Make the provider call idempotent where the provider allows it (an idempotency key from your `request_id`). The result function needs PostgreSQL, where it receives `jsonb`.

```sql
CREATE FUNCTION public.http_result(payload jsonb, status int, headers jsonb, body text)
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  UPDATE provider_requests
     SET http_status = status, response = body, completed_at = now(),
         status = CASE WHEN status BETWEEN 200 AND 299 THEN 'done' ELSE 'failed' END
   WHERE id = (payload->>'request_id')::uuid;
  PERFORM pg_notify('bifrost_await', 'provider_requests:' || (payload->>'request_id'));
END $$;
```

Log lines name the event id, the provider, the operation and the status. They never include a credential, a header value, a query string or a body. As with Postmark, an active subscription (`subscription-*`) delivers only real tables, so it drops `http.*` rows: do not combine the two.

### Waking the dispatcher on commit

The dispatcher drains the outbox every 5 seconds when it is idle. When a caller is waiting on the outcome (an inbound hook that awaits a `NOTIFY`), name a channel and have the database notify it after each insert, and the dispatcher drains as soon as the row commits:

```text
":root { outbox-table: public.__outbox; outbox-wake-channel: bifrost_outbox }"
```

```sql
CREATE FUNCTION outbox_notify() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN PERFORM pg_notify('bifrost_outbox', ''); RETURN NULL; END $$;
CREATE TRIGGER outbox_wake AFTER INSERT ON __outbox FOR EACH STATEMENT EXECUTE FUNCTION outbox_notify();
```

The dispatcher listens on its own connection and reconnects with back-off when it is lost; until then it drains at the poll interval. A notification only ends an idle wait: a dispatcher backing off after a failure keeps its back-off. The channel is a lowercase identifier, and the key needs PostgreSQL.

### Diagnosing and replaying failed deliveries

Inspect `__outbox` alongside the host logs to separate capture issues from
delivery issues:

- **No row written to `__outbox`:** the write affected zero rows, the operation
  is not listed in `emit-events`, the metadata selector schema does not match
  the database schema (for example `dbo.` on SQLite), or the SQL write bypassed
  BifrostQL.
- **Rows stay pending (`dispatched_at IS NULL`, `attempts = 0`, `dead = 0`):**
  check host logs for `no IEventSink is registered` (none of `Cdc:WebhookUrl`,
  `Cdc:NatsUrl` or `Cdc:Postmark` configured) or `supports a single endpoint` (multi-database
  host where the table lives on a secondary endpoint). On tables using deferred
  event holds, check whether the row's `state` column is `pending_hold`.
- **`attempts` increasing with `dispatched_at IS NULL`:** the sink is returning
  transient failures. Host logs report missing `webhook-secret`, non-2xx HTTP
  status codes, Postmark status and error codes, or exception type names without
  logging payloads or secrets.
- **`dead = 1` (`dead = true` on Postgres):** the row used up its retry budget
  (`Cdc:Delivery:RetryFor`, or `Cdc:Delivery:MaxAttempts` when set), or (`attempts = 1`) the sink
  refused it permanently, such as a Postmark
  inactive recipient or missing template. Host logs record `aggregate`, `op`,
  `attempts` or the refusal, and `id`.

Inspect dead-lettered rows and check pending backlog:

```sql
-- Dead-lettered rows (use dead = true on Postgres)
SELECT id, aggregate, op, attempts, created_at
FROM __outbox
WHERE dead = 1
ORDER BY id;

-- Pending backlog
SELECT COUNT(*) AS pending_count
FROM __outbox
WHERE dispatched_at IS NULL AND dead = 0;
```

After fixing the receiver or sink configuration, replay dead-lettered rows with
`OutboxRequeue`, which `AddBifrostQL` registers. It clears `dead`, resets `attempts` to `0` and
gives back any claim, for dead rows that were never delivered, then wakes the dispatcher.
Filter by ids, an `aggregate` prefix or a creation time, or pass no filter for every dead row.
For example, an admin-only endpoint:

```csharp
app.MapPost("/admin/outbox/requeue", async (OutboxRequeue requeue, string? prefix, CancellationToken ct) =>
        Results.Ok(new { requeued = await requeue.RequeueAsync(
            new OutboxRequeueFilter { AggregatePrefix = prefix }, ct) }))
    .RequireAuthorization("admin");
```

`OutboxRequeueFilter` takes `Ids`, `AggregatePrefix` and `CreatedSince`; every criterion given
must match. A dead-lettered row does not hold back later events for the same row, so a
replayed event can arrive after newer ones for that key. A replayed row keeps its `created_at`,
so it may already be past `Cdc:Delivery:RetryFor`; it still gets `10` failed tries before its
age dead-letters it again.

The dispatcher never deletes rows from `__outbox`. Prune old dispatched rows on
a schedule that matches your retention needs (SQLite date syntax shown):

```sql
DELETE FROM __outbox
WHERE dispatched_at IS NOT NULL
  AND dispatched_at < datetime('now', '-7 days');
```

## Related

- [Change Data Capture & Outbound Events](/BifrostQL/concepts/cdc-outbound-events/) — architecture, SQL Server and Postgres outbox DDL, and delivery guarantees
- [Recording Row Change History](/BifrostQL/guides/change-history/) — before/after audit trails written in the same transaction
- [Deferred and Reversible Change Sets](/BifrostQL/guides/deferred-effects/) — holding CDC events until an undo window closes or a reviewer approves
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — who may read an outbox table you open
