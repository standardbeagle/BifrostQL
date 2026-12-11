---
title: "Provider Connections: OAuth2 and Pasted Credentials"
description: "Let an account or a person connect a third-party provider (QuickBooks, Google Calendar, Slack, PayPal) by OAuth2 or pasted credentials, with the tokens sealed in encrypted, hidden columns that no API returns."
---

A provider connection is one row in a table you own: an account's (or one person's) link to a
third-party provider such as QuickBooks, Google Calendar, Slack or PayPal. BifrostQL runs the
connect flow by configuration. An administrator clicks **Connect**, approves at the provider, and
lands back on your app with the provider connected and its account name shown. A customer pastes
an API key once and never sees it again.

The secrets the flow obtains (access and refresh tokens, pasted keys) are written only by these
endpoints, into columns that are `encrypt`ed and `visibility: hidden`. No API returns them, the
browser never handles them, and the [HTTP connector sink](/BifrostQL/guides/cdc-events/) is the
only reader.

## The connections table

The table needs these columns. Add your own beside them (a `kind`, per-provider `settings`, a
tenant column); the endpoints leave them to your defaults and triggers.

```sql
CREATE TABLE integration_connections (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  account_id uuid NOT NULL,                      -- your tenant column (tenant-filter)
  provider text NOT NULL,
  person_id uuid REFERENCES people ON DELETE CASCADE,   -- set for a person's own connection
  status text NOT NULL DEFAULT 'connecting'
    CHECK (status IN ('connecting','connected','error','disconnected')),
  external_account_id text, external_account_name text,
  error text, connected_at timestamptz,
  -- secrets: written only by the connect endpoints, read only by the HTTP sink
  access_token text, refresh_token text, token_expires_at timestamptz,
  api_key text, api_secret text, webhook_secret text,
  CONSTRAINT one_connection_per_provider UNIQUE NULLS NOT DISTINCT (account_id, provider, person_id)
);
```

Seal every secret column, and keep it out of every API:

```text
"public.integration_connections { tenant-filter: account_id; policy-actions: read[integrations.manage], update[integrations.manage]; policy-write-deny: provider,person_id,status,error,connected_at,external_account_id,external_account_name }",
"public.integration_connections.access_token, public.integration_connections.refresh_token, public.integration_connections.api_key, public.integration_connections.api_secret, public.integration_connections.webhook_secret { visibility: hidden; encrypt: aes-256-gcm; key-ref: config:connectors }"
```

Write-deny the columns the endpoints own, as above: a caller who could rewrite `person_id` or
`provider` through GraphQL could move a colleague's sealed tokens onto their own person, or point
another provider's calls at them. The endpoints write through the engine and are not affected.

The endpoints refuse to store a secret in a column that is not both `encrypt`ed and
`visibility: hidden` (the request fails as a server fault and the log names the column). The
table needs no `create` action and its secret columns need no write grant: the endpoints decide
who may connect, then write through BifrostQL's own write path, so the tenant filter, auto-filter,
audit columns and history still apply.

### Encryption keys

Secrets are sealed with [field encryption](/BifrostQL/concepts/field-encryption/): AES-256-GCM
under a data key per `key-ref`, each data key wrapped by the operator's root key. A host
configured without code sets the root key and the data-key directory in an `Encryption` section:

```json
"Encryption": {
  "RootKey": "<base64 of 32 random bytes, from your secret store>",
  "KeyDirectory": "/var/lib/bifrost/keys"
}
```

Generate the root key with `openssl rand -base64 32` and keep it in the host's secret store
(`Encryption__RootKey` in the environment), never in a committed file. Both values are required
together: a root key with no durable directory would lose the data keys on restart, and with them
every sealed value. A host that registers its own `IRootKeyProvider` or `IDataEncryptionKeyStore`
in code keeps them. Without a key manager, the write is refused rather than stored in plaintext.

## Configuration

```json
"Connectors": {
  "PublicBaseUrl": "https://app.example.com",
  "ConnectionsTable": "public.integration_connections",
  "ConnectRequires": "integrations.manage",
  "OnConnectedFunction": "public.connection_connected",
  "Providers": {
    "quickbooks": {
      "OAuth": {
        "AuthorizeUrl": "https://appcenter.intuit.com/connect/oauth2",
        "TokenUrl": "https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer",
        "RevokeUrl": "https://developer.api.intuit.com/v2/oauth2/tokens/revoke",
        "ClientId": "<operator>", "ClientSecret": "<operator>",
        "ClientAuth": "basic",
        "Scopes": "com.intuit.quickbooks.accounting",
        "AccountIdParam": "realmId"
      }
    },
    "google_calendar": {
      "Scope": "person",
      "OAuth": {
        "AuthorizeUrl": "https://accounts.google.com/o/oauth2/v2/auth",
        "TokenUrl": "https://oauth2.googleapis.com/token",
        "RevokeUrl": "https://oauth2.googleapis.com/revoke",
        "ClientId": "<operator>", "ClientSecret": "<operator>",
        "Scopes": "https://www.googleapis.com/auth/calendar.events.readonly",
        "Pkce": true,
        "Extra": { "access_type": "offline", "prompt": "consent" }
      }
    },
    "slack": {
      "OAuth": {
        "AuthorizeUrl": "https://slack.com/oauth/v2/authorize",
        "TokenUrl": "https://slack.com/api/oauth.v2.access",
        "ClientId": "<operator>", "ClientSecret": "<operator>",
        "Scopes": "commands,chat:write",
        "AccountIdField": "team.id", "AccountNameField": "team.name"
      }
    },
    "paypal": { "Credentials": [ "api_key", "api_secret" ] }
  }
}
```

| Setting | Default | Meaning |
|---|---|---|
| `PublicBaseUrl` | required with an OAuth provider | Your site's public origin. The redirect URI is `{PublicBaseUrl}{PathPrefix}/<provider>/callback`; it is never built from the request's `Host` header. Absolute `https` (plain `http` only for a loopback host). |
| `ConnectionsTable` | `Cdc:Http:ConnectionsTable` | The table above. Without one, the section turns no endpoint on. |
| `PathPrefix` | `/connect` | Where the endpoints are mounted. |
| `ConnectRequires` | none | The grant (role or permission) an **account** connection needs. With none set, and none on the provider, nobody can make an account connection. |
| `PersonContextKey` | `person_id` | The user-context key holding the caller's person id, which a **person** connection is written with. |
| `OnConnectedFunction` | none | `schema.function(connection_id)`, called after a connect (below). |
| `Endpoint` | the single endpoint | The GraphQL endpoint whose database holds the table, on a multi-database host. |
| `Providers:<name>:OAuth` | none | `AuthorizeUrl`, `TokenUrl`, `ClientId`, `ClientSecret` (all four needed, or the provider is "Not set up on this installation."), `Scopes`, `RevokeUrl`, `Pkce` (send an S256 challenge), `ClientAuth` (`body`, the default, sends the client id and secret as form fields; `basic` sends them as HTTP Basic, as Intuit and Xero require), `Extra` (more authorize parameters). `TokenUrl`, `ClientId` and `ClientSecret` may instead sit on the provider itself, where the HTTP connector sink reads them to refresh tokens, so one set of operator values serves both. |
| `Providers:<name>:OAuth:AccountIdField`, `AccountNameField` | `id`, `name` | Dotted paths into the token response (or into the `AccountIdFrom` response) for `external_account_id` and `external_account_name`. |
| `Providers:<name>:OAuth:AccountIdParam` | none | A callback query parameter that carries the account id (QuickBooks' `realmId`). The browser carries it, so a person can edit it: do not route another tenant's webhooks or data by `external_account_id` alone; prefer `AccountIdFrom`, or confirm the id with the provider in `OnConnectedFunction`. |
| `Providers:<name>:OAuth:AccountIdFrom` | none | A URL read with the new access token; when it answers an array, its first element is the account (Xero's `https://api.xero.com/connections` with `AccountIdField: tenantId`, `AccountNameField: tenantName`). |
| `Providers:<name>:Credentials` | none | The columns `POST …/credentials` writes. Each must be an `encrypt`ed, hidden column. |
| `Providers:<name>:Scope` | `any` | `account`, `person` or `any`: which kind of connection the provider allows. |
| `Providers:<name>:ConnectRequires`, `OnConnectedFunction` | the section's | Per-provider overrides. |

Other keys in a provider's entry (`BaseUrl`, `Auth`, `PlatformKey`…) belong to the HTTP connector
sink and are ignored here. Supply every `<operator>` value from the environment
(`Connectors__Providers__quickbooks__OAuth__ClientSecret`) or a secret store, never a committed
file.

## The endpoints

Every endpoint is for a signed-in browser session only. A request that carries an `Authorization`
header (an API token, an app's bearer token, Basic credentials) is refused with 401: an API caller
can never connect an account or mint itself a new credential. A `POST` must send
`Content-Type: application/json`, which a cross-site form cannot do. A caller marked read-only
(see [read-only callers](/BifrostQL/guides/authentication/#read-only-callers)) is refused with 403
`TOKEN_READ_ONLY`. Every answer is `Cache-Control: no-store`.

### `GET /connect/providers`

The providers and whether each can be connected, for your directory page:

```json
[{"name": "paypal", "connect": "credentials", "credentials": ["api_key", "api_secret"], "scope": "any", "set_up": true, "message": null},
 {"name": "quickbooks", "connect": "oauth", "credentials": [], "scope": "any", "set_up": false, "message": "Not set up on this installation."}]
```

### `GET /connect/<provider>/start?return=<path>[&scope=person]`

Link the **Connect** button here. BifrostQL checks the caller (an account connection needs the
`ConnectRequires` grant; `scope=person` connects the caller's own), makes the connection row as
the caller with `status = 'connecting'` (or reuses the caller's row for that provider when it is
`connecting`, `error` or `disconnected`), and redirects to the provider's `AuthorizeUrl` with a
`state` and, with `Pkce`, a code challenge.

`return` is the path in your app to come back to. It must be a path on this origin (`/settings/integrations`),
never a URL or `//host`, so the flow cannot be used as an open redirect. A request a browser marks
`Sec-Fetch-Site: cross-site` is refused: another site cannot start a flow for your visitor.

### `GET /connect/<provider>/callback`

The provider redirects here. BifrostQL checks the `state`, then exchanges the code at `TokenUrl`
with the operator's client credentials, writes `access_token`, `refresh_token` and
`token_expires_at` (sealed by the columns' `encrypt`/`key-ref`), `external_account_id`,
`external_account_name`, `status = 'connected'` and `connected_at`, calls `OnConnectedFunction`,
and redirects to `return` with `?connected=<provider>`, or with `?error=<sentence>` when anything
failed (the row then says `status = 'error'` and the same sentence in `error`).

The `state` is sealed with ASP.NET Core Data Protection (authenticated encryption, ten-minute life)
and bound three ways: to the browser that started the flow (an `HttpOnly` cookie, spent on the
first callback), to the signed-in person, and to the connection row, which must still be
`connecting`. A forged, expired, replayed or another person's `state` is answered `400` and
nothing is written. On a host with several instances, share the Data Protection key ring (as the
login cookie already requires).

### `POST /connect/<provider>/credentials`

For a provider connected by pasted keys. Body `{"fields": {"api_key": "…", "api_secret": "…"}, "scope": "person"?}`.
Every column the provider's `Credentials` names is required, and any other field (a token column,
`status`, a column of your own) is refused with 400. The keys are written sealed; then
`OnConnectedFunction` checks them. Without a function, the row is `connected` at once. The answer
is `{"id": "…", "status": "connected" | "error", "error": "<sentence>" | null}` and never echoes a key.

### `POST /connect/<connection id>/disconnect`

Revokes at the provider when it has a `RevokeUrl` (RFC 7009, the refresh token when there is one),
clears every secret column and `token_expires_at`, and sets `status = 'disconnected'`. The row and
its history stay; connecting the same provider again reuses it. A connection that is not there, is
another tenant's, or is someone else's person connection is answered `404` alike. The secrets are
cleared even when the provider does not confirm the revocation (the log says so).

## `OnConnectedFunction`

A SQL function called with the connection id, in its own transaction, after the secrets are
stored. Use it to check the connection (queue a test request through the HTTP sink, read the
account) and to set the row's `status` and `error`; the credentials endpoint answers with what the
row then says. A function that throws leaves the row `error` with "The connection could not be
checked. Try again."

```sql
CREATE FUNCTION public.connection_connected(p_connection uuid) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
  UPDATE integration_connections SET status = 'connected', connected_at = now()
   WHERE id = p_connection AND status = 'connecting';
END $$;
```

## What is never exposed

- No endpoint's answer carries a secret: not the tokens, not a pasted key, not the client secret.
- Log lines name the provider, an HTTP status and a reason; never a code, token, key, client
  secret, `state` or provider response body.
- The secret columns are `visibility: hidden`: absent from `_dbSchema`, refused by name in a query
  and in a write, for every caller, administrators included.
