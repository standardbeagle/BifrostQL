---
title: "Inbound Hooks: Webhooks, Link Actions and SQL Functions That Answer"
description: "Receive provider webhooks into an inbox table, and let links, chat commands and the signed-in app call a SQL function that answers, at once or after a NOTIFY, with signature, Basic and session authentication. Configuration only."
---

GraphQL admits a caller with an identity and a GraphQL document. Some callers have neither: a payment
provider posting a signed event, a client who holds a link to an estimate, a chat command, or the
signed-in app asking for something only SQL and a provider can answer. Inbound hooks are the way in for
them, by configuration only. No host code sits between the caller and the database.

A caller sends a request to `/hooks/<name>` or `/hooks/<name>/<key>`. BifrostQL checks who it is (a
signature, Basic credentials, a session, or nobody) and then does one of two things:

- **`inbox`** stores the request as a row in an inbox table and answers `200` at once. SQL handles the
  row afterwards (a trigger, a job), so a slow or failing handler never makes the provider retry.
- **`function`** calls a SQL function and answers with what it returns: a status, a body, headers (a
  `303` with `Location` makes a plain HTML form work with no script). The function can also ask to
  **wait** for a database notification before it answers. The wait is an event, never a poll.

Inbound hooks need **PostgreSQL** (`jsonb`, `LISTEN`/`NOTIFY`). On another database every hook answers
`503` and the log says why.

## Configuration

The `Hooks` section sits at the root of the configuration, beside `ConnectionStrings` and `JwtSettings`.
`UseBifrostQL` (and `UseBifrostEndpoints`) mount it when it declares routes.

```json
"Hooks": {
  "Inbox": { "Table": "public.webhook_inbox" },
  "Routes": [
    { "Name": "postmark", "Methods": "POST", "Auth": "basic", "Username": "<secret>", "Password": "<secret>",
      "Handler": "inbox", "Source": "postmark" },
    { "Name": "stripe", "Methods": "POST", "Auth": "anonymous",
      "Signature": { "Scheme": "timestamped-hmac-sha256", "Header": "Stripe-Signature", "Secrets": "<secret>" },
      "Handler": "inbox", "Source": "stripe", "DeliveryIdPath": "id" },
    { "Name": "estimate-decision", "Methods": "POST", "Auth": "anonymous", "RateLimitPerMinute": 30,
      "Handler": "function", "Function": "public.estimate_link_decision", "MaxBodyBytes": 16384 },
    { "Name": "slack", "Methods": "POST", "Auth": "anonymous",
      "Signature": { "Scheme": "slack-v0", "Secrets": "<secret>" },
      "Handler": "function", "Function": "public.hook_slack" },
    { "Name": "invoice-pay", "Methods": "POST", "Auth": "anonymous", "RateLimitPerMinute": 30,
      "Handler": "function", "Function": "public.hook_invoice_pay" },
    { "Name": "provider-lookup", "Methods": "POST", "Auth": "session",
      "Handler": "function", "Function": "public.hook_provider_lookup" }
  ]
}
```

Keep every secret (`Password`, `Secrets`) out of committed files: supply them from the environment
(`Hooks__Routes__1__Signature__Secrets=...`) or the host's secret store. An invalid section stops the host
at startup with every problem listed, naming the route and the key and never a secret.

### Section settings

| Setting | Default | Meaning |
|---|---|---|
| `Hooks:Path` | `/hooks` | Where the routes are mounted. |
| `Hooks:Endpoint` | the only one | The GraphQL endpoint path whose database the hooks use, when a host serves several. |
| `Hooks:Inbox:Table` | none | The inbox table; required when any route uses the `inbox` handler. |
| `Hooks:AwaitChannel` | `bifrost_await` | The channel awaited `function` calls listen on. |
| `Hooks:MaxWaiters` | `500` | Most calls waiting on a notification at once; past it an awaiting call answers `503` and its function's work is rolled back. |
| `Hooks:MaxWaitersPerCaller` | `10` | Most of those one caller holds at once: a signed-in user on `session` routes, else a client address. |
| `Hooks:Routes` | none | The route table below. No routes, nothing is mounted. |

### Route settings

| Setting | Default | Meaning |
|---|---|---|
| `Name` | required | Letters, digits, `-` and `_`, up to 64. Mounted at `/hooks/<Name>` and `/hooks/<Name>/<key>`. |
| `Methods` | `POST` | `GET`, `POST`, `PUT`, `PATCH`, `DELETE`, as `"GET,POST"` or an array. Another method is `405`. |
| `Auth` | required | `anonymous`, `session` or `basic` (below). |
| `Username`, `Password` | none | `basic` only; both required. |
| `RateLimitPerMinute` | `60` (`anonymous`, `basic`); off (`session`) | Calls per client address per minute (an IPv6 address counts by its /64); `0` turns it off. Past it: `429` with `Retry-After`. What is counted: see below. |
| `Signature` | none | A signature check, with any `Auth` (below). |
| `Handler` | required | `inbox` or `function`. |
| `Source` | the route name | `inbox`: the value stored in `source`. |
| `DeliveryIdPath` | none | `inbox`: a dotted JSON path into the body (`id`, `data.object.id`) whose string or number is the delivery id. |
| `DeliveryIdHeader` | none | `inbox`: a request header that carries the delivery id instead (`X-GitHub-Delivery`). |
| `Function` | required for `function` | The SQL function to call, optionally schema-qualified. |
| `ResumeFunction` | `<Function>_resume` | `function`: called after an awaited wait. |
| `MaxBodyBytes` | 256 KiB (`inbox`), 1 MiB (`function`) | A larger body is `413`, whether its length is declared or not. At most 16 MiB. |
| `MaxAwaitSeconds` | `25` | The longest wait a function may ask for (at most 120). |

What the rate limit counts depends on how the route proves its caller:

- A route proved by a **signature** alone counts only calls whose signature fails, after the check. A
  correctly signed call is never refused for the rate, so nobody can lock a provider out by sending junk
  from its address.
- A **`basic`** route counts every call before the credentials are compared and gives the slot back when
  they match: wrong guesses fill the window, the provider's own deliveries do not. While the window is full,
  even a correct call from that address is `429`, so a password can be guessed only slowly; use a long random
  one.
- An open **`anonymous`** route and a limited **`session`** route count every call.

The client address is the connection's remote address. Behind a reverse proxy, add ASP.NET Core's
forwarded-headers middleware before `UseBifrostQL`, trusting only your proxy, or every caller shares the
proxy's address and one rate-limit window.

## Who may call

| `Auth` | Admits | Refused with |
|---|---|---|
| `anonymous` | anyone; the function gets `caller` = `null` | `429` past the rate limit |
| `session` | the signed-in identity (cookie or bearer), projected exactly as the GraphQL endpoint projects it, user-context function included; the function gets it as `caller` | `401` with no session; `403` for an identity BifrostQL refuses, or a cookie call from another site |
| `basic` | the configured `Username` and `Password`, compared in constant time | `401` with `WWW-Authenticate: Basic` |

A `session` call that carries cookies must come from this site: a request whose `Sec-Fetch-Site` is
anything but `same-origin` or `none`, or whose `Origin` is another origin, is `403`. A call with no cookie (a
bearer client) is not checked.

Hook routes sit ahead of the login gate and are never served the SPA's `index.html`: an unknown name under
`/hooks` is `404`.

### Signatures

A `Signature` is checked over the raw body bytes, with any `Auth`. `Secrets` is a comma-separated list
(or an array): a call signed with any of them passes, so a secret rotates without downtime. Every
comparison is constant-time and every secret is tried. A missing, malformed, stale or wrong signature
is `401`, and nothing is stored or called.

| `Scheme` | Header | Signed text | Used by |
|---|---|---|---|
| `hmac-sha256` | `Header` (required): the HMAC-SHA256 as hex, `sha256=<hex>` or base64 | the body | GitHub, Shopify, many others |
| `timestamped-hmac-sha256` | `Header` (required): `t=<unix seconds>,v1=<hex>[,v1=<hex>…]`, any `v1` matching | `<t>.<body>` | Stripe and processors in its style; BifrostQL's own outbound signing |
| `slack-v0` | `X-Slack-Signature: v0=<hex>` and `X-Slack-Request-Timestamp` | `v0:<timestamp>:<body>` | Slack |

The two timestamped schemes refuse a timestamp more than `ToleranceSeconds` (default `300`, at most
`3600`) before or after the server's clock, so a captured request cannot be replayed later. Within the
window a replay is possible: an `inbox` route is idempotent on a delivery id taken from the signed body
(`DeliveryIdPath`), and a `function` must be idempotent on what it is given (a token that is used once, a
state it checks).

`hmac-sha256` signs no timestamp, so a captured call verifies for ever: give such a route an `inbox` with a
`DeliveryIdPath`, or a function that is idempotent. A `DeliveryIdHeader` is not covered by any signature, so
a replay with a new header value is stored again; on a signed route prefer `DeliveryIdPath`. The host logs a
startup warning for both.

To sign a request the way `timestamped-hmac-sha256` checks it:

```bash
t=$(date +%s)
body='{"id":"evt_1","type":"checkout.session.completed"}'
sig=$(printf '%s.%s' "$t" "$body" | openssl dgst -sha256 -hmac "$SECRET" -hex | sed 's/^.* //')
curl -X POST https://example.test/hooks/stripe -H "Stripe-Signature: t=$t,v1=$sig" \
  -H 'Content-Type: application/json' --data "$body"
```

## The `inbox` handler

The inbox table is checked when the host starts and on the first call, and must have these columns (any
others are allowed and left to their defaults):

```sql
CREATE TABLE webhook_inbox (
  id bigserial PRIMARY KEY,
  source text NOT NULL,
  received_at timestamptz NOT NULL DEFAULT now(),
  delivery_id text,
  payload jsonb NOT NULL,
  processed_at timestamptz,
  error text,
  headers jsonb,                                   -- optional: stored when present (no Authorization or Cookie)
  CONSTRAINT webhook_already_received UNIQUE (source, delivery_id)
);
```

An admitted call inserts one row as a system write: no user context, no tenant, no policy.
In versions after NuGet 0.4.1326, API callers cannot read or change the inbox table. To let operators read
it, name the table in the endpoint's metadata and set `visibility: visible`, for example
`public.webhook_inbox { visibility: visible; policy-actions: read[operator] }`; writes through the API stay
refused. On NuGet 0.4.1326 and earlier, set `public.webhook_inbox { visibility: hidden }`; the rule may stay
after the upgrade. A JSON body is stored as it is; any other body, and JSON that `jsonb` cannot
hold (a `\u0000` or a lone surrogate escape), is stored as a JSON string.
The route answers `200` (`{"received":true}`). The same `delivery_id` again answers `200` too and stores
nothing, so a provider's retries are idempotent. A call with no delivery id is always a new row.

Handle rows in SQL afterwards. A common shape is an `AFTER INSERT` trigger that handles the row in a
subtransaction and records a failure in `error`, plus a job that retries unprocessed rows:

```sql
CREATE FUNCTION webhook_inbox_after_insert() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  BEGIN
    PERFORM process_provider_event(NEW.id);
    UPDATE webhook_inbox SET processed_at = now() WHERE id = NEW.id;
  EXCEPTION WHEN OTHERS THEN
    UPDATE webhook_inbox SET error = SQLERRM WHERE id = NEW.id;
  END;
  RETURN NULL;
END $$;
```

A trigger that raises fails the insert: the route answers `500`, and the provider retries.

## The `function` handler

The function has this signature and returns `jsonb`:

```sql
CREATE FUNCTION public.estimate_link_decision(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
```

| Argument | Value |
|---|---|
| `key` | the path segment after the route name (`/hooks/estimate-decision/<key>`), or `null` |
| `headers` | the request headers as an object of lowercase names to values, without `Authorization`, `Cookie` and `Proxy-Authorization` |
| `body` | the raw body as text (a form post arrives as `a=1&b=2`; parse it in SQL) |
| `caller` | `null` on `anonymous` and `basic` routes; on `session` routes the caller's user context (`id`, `tenant_id`, `roles`, … and whatever your user-context function adds) |

It runs in one transaction as the system, with no tenant filter or policy: it holds exactly the authority
its route gives. On a `session` route the caller's tenant is in `caller`; on an `anonymous` route the
function finds the tenant from the key. BifrostQL checks at startup that the function exists with these
four argument types and returns `jsonb`; a route whose function is missing answers `503`.

It answers with:

```json
{ "status": 303, "headers": { "Location": "/e/abc?decided=accepted" } }
{ "status": 200, "body": { "ok": true } }
{ "status": 409, "content_type": "text/html; charset=utf-8", "body": "<p>Already decided.</p>" }
```

`status` defaults to `200` (from `200` to `599`). A string `body` is sent as it is, by default as
`text/plain; charset=utf-8`; any other JSON body is sent as JSON. `headers` may set any response header
except the framing ones (`Content-Type`, `Content-Length`, `Transfer-Encoding`, `Connection` and
similar), which are dropped with a warning. Header values must be visible ASCII (percent-encode a
`Location`). A result that breaks these rules is a `500`, and it is found before the function's
transaction commits, so its work is rolled back. Every hook response carries `Cache-Control: no-store` and
`X-Content-Type-Options: nosniff`.

A function that raises answers `500` with the constant body `{"error":"hook_failed"}`, and its work is rolled
back; its message goes to the server log, escaped. To refuse with a reason the caller should see, return a
status instead of raising.

### Waiting for the database

A function that must wait (it queued a request to a provider and needs the answer) returns:

```json
{ "await": "<key>", "timeout_seconds": 20 }
```

BifrostQL commits the function's transaction, waits for `pg_notify('bifrost_await', '<key>')` (the
channel is `Hooks:AwaitChannel`) or the timeout, whichever comes first, and then calls the resume function
in a new transaction and answers with what it returns:

```sql
CREATE FUNCTION public.hook_invoice_pay_resume(key text, context jsonb) RETURNS jsonb
-- context is {"timed_out": false} when the notification arrived, {"timed_out": true} at the timeout
```

`timeout_seconds` is capped by the route's `MaxAwaitSeconds` (default `25`). All waiters share one
dedicated `LISTEN` connection (`application_name` `bifrostql-hook-listener`), and the waiter is in place
before the function's transaction commits, so a notification sent by that transaction, or by anything
after it, wakes it. A notification sent while that connection is being re-established is lost, and the call
then resumes at its timeout: make the resume function read the real state rather than trust `timed_out`.
A route whose resume function exists waits for that connection before it opens its transaction (up to 5 s,
else `503`), so a reconnect never holds a transaction open. If the caller goes away while it waits, the
resume function is not called: whatever the function started stays started, so sweep stale requests in SQL.

### Telling a hook's writes apart

Every hook transaction sets the transaction-local setting `bifrost.hook` to the route's name, so a
trigger can record where a write came from:

```sql
NEW.decided_via := CASE WHEN current_setting('bifrost.hook', true) = 'estimate-decision' THEN 'link' ELSE 'staff' END;
```

## Worked examples

### A payment provider's webhook into the inbox

The `stripe` route above: an `anonymous` route with a `timestamped-hmac-sha256` signature, an `inbox`
handler and `DeliveryIdPath: "id"`. Stripe's retries of one event share its `id`, so they store one row;
the trigger handles it.

### A link's accept or decline form

The estimate page a client opens from a link shows a plain form, no script:

```html
<form method="post" action="/hooks/estimate-decision/{token}">
  <textarea name="note" maxlength="2000"></textarea>
  <button name="decision" value="accepted">Accept estimate</button>
  <button name="decision" value="declined">Decline</button>
</form>
```

```sql
CREATE FUNCTION public.estimate_link_decision(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
LANGUAGE plpgsql AS $$
DECLARE
  form jsonb := (SELECT jsonb_object_agg(split_part(kv, '=', 1),
                   replace(split_part(kv, '=', 2), '+', ' '))
                   FROM unnest(string_to_array(body, '&')) kv);
  decided text;
BEGIN
  IF length(key) < 32 THEN
    RETURN jsonb_build_object('status', 404);
  END IF;
  UPDATE estimates SET status = form->>'decision', decision_note = form->>'note'
   WHERE link_token = key AND status = 'sent' AND form->>'decision' IN ('accepted', 'declined')
  RETURNING status INTO decided;
  RETURN jsonb_build_object('status', 303, 'headers', jsonb_build_object(
    'Location', '/e/' || key || '?decided=' || coalesce(decided, 'unavailable')));
END $$;
```

(Percent-decode the form values in a real function.)

An `anonymous` function holds the authority the link gives, nothing more: it must check the token it is
given (at least 32 random characters, as link reads require) and do only what that link may do. A token in
the path is in the URL, so ASP.NET Core's request logging records it at Information: raise
`Microsoft.AspNetCore.Hosting` to Warning, or treat the log as holding the tokens.

### A chat command

Slack posts `/five` commands as a signed form to the `slack` route. The function parses `body`
(`command=/five&text=…&user_id=…`), finds the workspace from `team_id`, and answers within Slack's three
seconds with `{"status": 200, "body": {"text": "…"}}`.

### Asking a provider and waiting for the answer

`invoice-pay` queues an outbound request (an outbox row the HTTP sink dispatches) and returns
`{"await": "<session id>", "timeout_seconds": 20}`. The sink's result function stores the provider's answer
and calls `pg_notify('bifrost_await', '<session id>')`; the resume function reads it and redirects the
client to the provider's checkout, or, with `timed_out: true` and no answer stored, answers
`409` with "Online payment isn't available right now."

## What is logged

Every refused call is logged with the route, the status, the client address and the reason (`signature
stale`, `basic credentials missing or wrong`, `rate limited`, …), at Information. A function's exception is
logged at Error with its type, SQLSTATE and message, escaped (a function that quotes its input in an error
puts that input in the log). An unusable table or function is logged at Error. BifrostQL itself writes no
body, header value, password or signing secret to the log.

## Related

- [Configuration reference](/BifrostQL/reference/configuration/#settings-reference): the `Hooks` keys.
- [CDC events](/BifrostQL/guides/cdc-events/): the outbound side, the outbox and its sinks.
- [Authentication](/BifrostQL/guides/authentication/): how a `session` route's caller is projected.
