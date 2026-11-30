---
title: "Saved Objects Store: Queries, Forms, Reports, Dashboards"
description: "Persist user-authored queries, forms, reports, and dashboards via BifrostQL's /_saved-objects REST endpoint with optimistic concurrency and per-owner isolation."
---

BifrostQL persists user-authored queries, forms, reports, and dashboards in one
saved-object store behind the `/_saved-objects` REST endpoint. Each caller's
objects are isolated by user and tenant, writes use optimistic concurrency, and
deployments choose between a local file store and a database table.

## Which pipeline saved objects ride

BifrostQL keeps three pipelines separate. Saved objects are the third:

| Pipeline | Endpoint | Direction | Purpose |
|---|---|---|---|
| **Schema metadata** | (build-time, in `DbModel`) | server-side | Controls API behavior — tenant filters, soft-delete, EAV, encryption. Server-authoritative. |
| **App-metadata overlay** | `GET /_app-metadata` | read-only | camelCase JSON describing client presentation (labels, forms, grids). |
| **Saved-object store** | `/_saved-objects` (CRUD) | read/write | camelCase JSON holding user-authored query/form/report/dashboard definitions. |

Schema metadata controls security, so user content never goes into it. A saved
object's `definition` is opaque, type-specific JSON that the server stores but
does not interpret.

## Enable the endpoint

Register an `ISavedObjectStore` with `AddBifrostSavedObjects`, then mount the
middleware with `UseBifrostSavedObjects` after `UseBifrostQL()` or
`UseBifrostEndpoints()`. Mounting it ahead of those calls runs it before
BifrostQL's authentication middleware, which makes every caller appear
anonymous.

```csharp
using BifrostQL.Core.SavedObjects;
using BifrostQL.Ngsql;
using BifrostQL.Server;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("bifrost")!;
builder.Services.AddBifrostQL(options =>
{
    options.BindStandardConfig(builder.Configuration);
});

// Hosted deployment: store saved objects in a database table
var connFactory = new PostgresDbConnFactory(connectionString);
builder.Services.AddBifrostSavedObjects(new DbSavedObjectStore(connFactory));

// Or local file storage:
// builder.Services.AddBifrostSavedObjects(new FileSavedObjectStore("/var/lib/bifrost"));

var app = builder.Build();

app.UseBifrostQL();
app.UseBifrostSavedObjects(o =>
{
    o.RequireAuth = true;
});

await app.RunAsync();
```

If `UseBifrostSavedObjects()` is mounted without a registered
`ISavedObjectStore`, every request that passes the identity check returns `503`.

### `BifrostSavedObjectsOptions`

| Option | Type | Default | Behavior and failure mode |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Enables or disables the endpoint. When `false`, the middleware is not registered and the path falls through to the rest of the pipeline. |
| `Path` | `string` | `"/_saved-objects"` | Base path prefix for all saved-object routes. |
| `RequireAuth` | `bool?` | `null` (inherit) | Overrides whether callers must present a projected Bifrost identity. `null` inherits the requirement from the selected GraphQL endpoint; missing or unmapped identities get `401`. |
| `MaxRequestBodyBytes` | `int` | `524288` (512 KiB) | Maximum `PUT` request body size in received bytes (twice the 256 KiB definition cap). Larger bodies return `413` before buffering completes. |
| `GraphQlEndpoint` | `string?` | `null` (sole endpoint) | Registered GraphQL endpoint path whose model names `tenant-context-key` and whose auth posture is inherited. Throws `InvalidOperationException` at startup if `null` with multiple endpoints registered or if the path matches no registered endpoint. |

## Choose the GraphQL endpoint

`BifrostSavedObjectsOptions.GraphQlEndpoint` names the registered GraphQL
endpoint the mount serves. Leaving it `null` selects the single registered
endpoint.

`UseBifrostSavedObjects()` throws `InvalidOperationException` at startup when
that choice does not name one registered endpoint: either several endpoints are
registered with none named, or the configured path matches no registered
endpoint.

## Authentication

The mount inherits its authentication requirement from the selected GraphQL
endpoint. It requires a signed-in caller unless that endpoint sets
`DisableAuth`, and it always requires a signed-in caller when no GraphQL
endpoint is registered.

Set `RequireAuth` to override the inherited setting. All anonymous callers share
one partition (`anon`), so running without authentication is only appropriate
for a trusted-loopback desktop host. Set `RequireAuth = true` to keep the store
closed in front of an anonymous GraphQL endpoint.

## Owner partitions and tenancy

Every store operation is scoped to an owner partition derived from the caller's
projected identity, never from the request body, headers, or URL path.

For a signed-in caller, BifrostQL computes a 64-character lowercase SHA-256
partition key from `user_id` and the tenant claim named by
`tenant-context-key` (default `tenant_id`). Two tenants whose identity providers
issue the same subject stay in separate partitions.

- A caller with no `user_id`, or whose tenant claim holds multiple values, has
  no stable owner and receives `401`.
- Reading or deleting an id held by another owner behaves the same as an id
  that does not exist (`404` on `GET`, `204` on `DELETE`), and `PUT` creates in
  the caller's own partition.
- If the endpoint's model cannot be loaded (for example, the database is
  unreachable), a signed-in request returns `503` with the constant message
  `"Saved objects are temporarily unavailable."`, and the detail goes to the
  server log.

## The object model

```jsonc
{
  "id": "…",                 // stable across renames
  "type": "query",           // query | form | report | dashboard
  "name": "Quarterly sales",
  "folder": "reports/2026",  // optional, client-side organization; null = root
  "definition": { /* opaque, type-specific JSON */ },
  "version": 3               // optimistic-concurrency token
}
```

The `type` enum
([`SavedObjectType`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/SavedObjects/SavedObject.cs))
is `query`, `form`, `report`, or `dashboard`. An unrecognized value is rejected
with `400`. The type is accepted only as its name: a numeric value such as
`"type": 7` returns `400`.

The `version` field is an optimistic-concurrency token. A create carries `0`
and the store persists `1`. An update must carry the version it last read; the
store writes `version + 1` only if that version still matches, and otherwise
returns `409`. A concurrent create for the same `(type, id)` resolves the same
way, returning `409` to the loser.

## The `/_saved-objects` endpoint

[`BifrostSavedObjectsMiddleware`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Server/BifrostSavedObjectsMiddleware.cs)
serves a REST surface at `BifrostSavedObjectsOptions.Path` (default
`/_saved-objects`):

| Method + path | Behavior |
|---|---|
| `GET /_saved-objects` | list all objects in the caller's partition (optional `?type=`) |
| `GET /_saved-objects/{type}` | list objects of one type |
| `GET /_saved-objects/{type}/{id}` | fetch one object (`404` if absent) |
| `PUT /_saved-objects/{type}/{id}` | create or update (`200` with updated version; `409` on stale version; `400` on invalid input) |
| `DELETE /_saved-objects/{type}/{id}` | idempotent delete (`204`, even if the object is absent) |

On `PUT`, the `type` and `id` fields in the JSON body must match the `{type}`
and `{id}` URL segments; a mismatch returns `400`. `DELETE` is idempotent and
returns `204 No Content` whether or not the object existed.

### Round-trip example

Create a saved query by sending `"version": 0`:

```bash
curl -i -X PUT http://localhost:5000/_saved-objects/query/q1 \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{
    "id": "q1",
    "type": "query",
    "name": "Quarterly sales",
    "folder": "reports/2026",
    "definition": { "table": "orders", "limit": 50 },
    "version": 0
  }'
```

Response (`200 OK`):

```json
{
  "id": "q1",
  "type": "query",
  "name": "Quarterly sales",
  "folder": "reports/2026",
  "definition": { "table": "orders", "limit": 50 },
  "version": 1
}
```

Sending a stale version on a subsequent `PUT` returns `409 Conflict`:

```bash
curl -i -X PUT http://localhost:5000/_saved-objects/query/q1 \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{
    "id": "q1",
    "type": "query",
    "name": "Quarterly sales (edited)",
    "definition": { "table": "orders", "limit": 25 },
    "version": 0
  }'
```

Response (`409 Conflict`):

```json
{
  "error": "Saved object 'Query/q1' was modified concurrently: write carried version 0 but the stored version is 1. Reload and retry."
}
```

List objects filtered by type:

```bash
curl -H "Authorization: Bearer $TOKEN" \
  "http://localhost:5000/_saved-objects?type=query"
```

Response (`200 OK`):

```json
[
  {
    "id": "q1",
    "type": "query",
    "name": "Quarterly sales",
    "folder": "reports/2026",
    "definition": { "table": "orders", "limit": 50 },
    "version": 1
  }
]
```

### Error responses

JSON error responses use `{"error": "<message>"}`:

| Status | Body | When it occurs |
|---|---|---|
| `400` | `{"error": "..."}` | Malformed JSON, unknown or numeric `type`, empty `id` or `name`, `id` longer than 128 characters, negative `version`, missing `definition`, `definition` larger than 256 KiB, or body `type`/`id` not matching the URL path. |
| `401` | *(empty)* | Missing or unprojected identity when auth is required, identity projection fault, missing `user_id`, or multi-valued tenant claim. |
| `404` | `{"error": "Saved object '<type>/<id>' not found."}` | `GET` for an object absent from the caller's partition. |
| `405` | `{"error": "Unsupported <METHOD> on '<path>'."}` | Unsupported HTTP method or segment count. |
| `409` | `{"error": "Saved object '<Type>/<id>' was modified concurrently: write carried version <expected> but the stored version is <actual>. Reload and retry."}` | Version mismatch on create or update. |
| `413` | `{"error": "The request body exceeds the 524288-byte limit."}` | `PUT` body exceeds `MaxRequestBodyBytes`. |
| `503` | `{"error": "Saved objects are temporarily unavailable."}` *(or empty)* | Served model failed to load for tenant-key resolution (JSON message), or no `ISavedObjectStore` is registered (empty body). |
| `507` | `{"error": "The saved-object limit of 1000 objects has been reached. Delete an object before creating another."}` | Create exceeds `maxObjectsPerOwner`. |

> **In the `edit-db` client:** Because the editor's GraphQL fetcher seam is
> GraphQL-only, `examples/edit-db/src/common/saved-objects.ts` provides a
> dedicated REST helper (`createSavedObjectsClient`) that calls `fetch()`
> directly against `/_saved-objects`.

## Limits

Three caps bound what one caller can send and store:

- **Request body** — `BifrostSavedObjectsOptions.MaxRequestBodyBytes` (default
  512 KiB, twice the 256 KiB definition cap). The middleware counts the bytes it
  actually receives, so a chunked body with no `Content-Length` is cut off at
  the cap with `413`.
- **Definition size and id length** — `SavedObjectJson.DefaultMaxDefinitionBytes`
  (256 KiB, UTF-8 encoded) bounds `definition`, and `SavedObjectJson.MaxIdLength`
  (128 characters) bounds `id` on both backends. Over-cap payloads return `400`.
- **Objects per owner** — both stores refuse a *create* past
  `SavedObjectJson.DefaultMaxObjectsPerOwner` (1000, a constructor argument on
  `FileSavedObjectStore` and `DbSavedObjectStore`) with `507`. Updates and
  deletes of existing objects still work at the cap.

## Storage backends

Two storage backends implement `ISavedObjectStore`:

### Desktop (`FileSavedObjectStore`)

The desktop host wires `FileSavedObjectStore` under `~/.config/bifrost` by
default, or beside the `--vault` file when `--vault` is passed. Each object is
stored as one JSON file at:

```text
<baseDir>/saved-objects/<owner>/<type>/<id>.json
```

On the unauthenticated desktop host, `<owner>` is `anon`. Writes go to a `.tmp`
file and rename atomically, and `id` path segments are sanitized so an id cannot
traverse out of the type directory.

### Hosted (`DbSavedObjectStore`)

[`DbSavedObjectStore`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/SavedObjects/DbSavedObjectStore.cs)
persists objects in one database table with parameterized SQL across all
supported dialects. No host wires it by default: pass a `DbSavedObjectStore` to
`AddBifrostSavedObjects`.

- **Table name and hiding rule** — defaults to `_bifrost_saved_objects`. A
  custom `tableName` must equal `_bifrost_saved_objects` or start with
  `_bifrost_saved_objects_` (`BifrostSystemTables.SavedObjectsPrefix`); any
  other name throws `ArgumentException` at construction. `DbModel` keeps every
  table matching this prefix out of served GraphQL and protocol schemas (only
  opt-in, role-gated `_rawQuery` can `SELECT` it).
- **List cap** — `ListAsync` returns at most `maxListRows` objects (default
  100,000). A longer list fails with an exception instead of being cut short.
- **Automatic table provisioning** — `DbSavedObjectStore` creates the table on
  first use via `CREATE TABLE IF NOT EXISTS` (or an `OBJECT_ID` guard on SQL
  Server). If your database login does not have `CREATE TABLE` permission,
  pre-create the table with the schema below.

PostgreSQL and SQLite (MySQL uses the same column types with backtick-quoted
identifiers):

```sql
CREATE TABLE IF NOT EXISTS "_bifrost_saved_objects" (
  "owner" VARCHAR(128) NOT NULL,
  "type" VARCHAR(128) NOT NULL,
  "id" VARCHAR(128) NOT NULL,
  "name" TEXT NOT NULL,
  "folder" TEXT NULL,
  "definition" TEXT NOT NULL,
  "version" INTEGER NOT NULL,
  PRIMARY KEY ("owner", "type", "id")
);
```

SQL Server:

```sql
IF OBJECT_ID(N'[_bifrost_saved_objects]', N'U') IS NULL
CREATE TABLE [_bifrost_saved_objects] (
  [owner] NVARCHAR(128) NOT NULL,
  [type] NVARCHAR(128) NOT NULL,
  [id] NVARCHAR(128) NOT NULL,
  [name] NVARCHAR(MAX) NOT NULL,
  [folder] NVARCHAR(MAX) NULL,
  [definition] NVARCHAR(MAX) NOT NULL,
  [version] INT NOT NULL,
  PRIMARY KEY ([owner], [type], [id])
);
```

## No cascade deletes

Deleting a saved object does not cascade to dashboards that reference it. A
dashboard tile whose referenced object was deleted renders a tile-level error
naming the missing id, while every other tile still loads — see
[dashboards](/BifrostQL/guides/workbench/dashboards/).

## Related

- [Data workbench overview](/BifrostQL/guides/workbench/) — the surfaces that
  create and consume saved objects.
- [App-metadata overlay](/BifrostQL/concepts/app-metadata-overlay/) — the
  separate read-only presentation pipeline.
- [Host Options Reference](/BifrostQL/reference/host-options/) — every server
  registration method and options class, including `BifrostSavedObjectsOptions`.
