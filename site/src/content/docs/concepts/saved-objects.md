---
title: "Saved Objects Store: Queries, Forms, Reports, Dashboards"
description: "Host BifrostQL's /_saved-objects REST store for user-saved queries, forms, reports, and dashboards with per-owner isolation and optimistic concurrency."
---

When users build queries, forms, reports, or dashboards in the [BifrostQL workbench](/BifrostQL/guides/workbench/) (the `edit-db` editor and the desktop app), they need a place to save their work without seeing or overwriting anyone else's. The desktop app already has this store built in, so its users can skip the hosting steps (see [Local files and desktop](#local-files-and-desktop-filesavedobjectstore)). BifrostQL adds a `/_saved-objects` REST store that isolates records by user and tenant, blocks stale overwrites with optimistic concurrency (a version check on creates and updates), and persists to either a database table or local files. If you want read-only presentation settings such as labels, form layouts, and grid columns shared across all users, use the [App-metadata overlay](/BifrostQL/concepts/app-metadata-overlay/) instead.

## Host the endpoint

This walkthrough hosts the store in an ASP.NET Core app connected to PostgreSQL. Any empty PostgreSQL database works for the REST calls as long as your login can create tables (if it can't, [create the table beforehand](#hosted-dbsavedobjectstore)); here the connection string points to `shop` so the example query payload can reference its `orders` table.

Create a minimal web project and add the server and PostgreSQL dialect packages:

```bash
dotnet new web -n SavedObjectsDemo
cd SavedObjectsDemo
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.Ngsql
```

For SQL Server, MySQL, or SQLite, install `BifrostQL.SqlServer`, `BifrostQL.MySql`, or `BifrostQL.Sqlite` and use that engine's `Register` line from [Connect a Database](/BifrostQL/getting-started/connect-a-database/).

`BindStandardConfig` expects both `ConnectionStrings:bifrost` and a `BifrostQL` section in `appsettings.json`. Authentication is on by default and requires `JwtSettings`, so `"DisableAuth": true` turns signing in off for local testing:

```json
{
  "ConnectionStrings": {
    "bifrost": "Host=localhost;Database=shop;Username=postgres;Password=xxx"
  },
  "BifrostQL": {
    "Provider": "postgresql",
    "DisableAuth": true
  }
}
```

Dialect packages don't register themselves, so call `DbConnFactoryResolver.Register` before building the host. Register a store with `AddBifrostSavedObjects`, then mount `UseBifrostSavedObjects` after `UseBifrostQL()` or `UseBifrostEndpoints()`. Mounting it earlier runs before BifrostQL's authentication sets the signed-in user, so every request looks unauthenticated. Replace `Program.cs`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.SavedObjects;
using BifrostQL.Ngsql;
using BifrostQL.Server;

DbConnFactoryResolver.Register(
    BifrostDbProvider.PostgreSql,
    cs => new PostgresDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("bifrost")!;
builder.Services.AddBifrostQL(options =>
{
    options.BindStandardConfig(builder.Configuration);
});

// Store saved objects in a database table
var connFactory = new PostgresDbConnFactory(connectionString);
builder.Services.AddBifrostSavedObjects(new DbSavedObjectStore(connFactory));

// Or store them as local files:
// builder.Services.AddBifrostSavedObjects(new FileSavedObjectStore("/var/lib/bifrost"));

var app = builder.Build();

app.UseBifrostQL();
app.UseBifrostSavedObjects();

await app.RunAsync();
```

Because `UseBifrostSavedObjects()` inherits the endpoint's authentication setting, `"DisableAuth": true` puts every anonymous caller in one shared `anon` partition with no per-user isolation. Keep this setup to local development. Before deploying, make one change: remove `"DisableAuth": true` and configure `JwtSettings` ([Authentication](/BifrostQL/guides/authentication/)).

`dotnet new web` picks a random port in `Properties/launchSettings.json`, so pin port 5000 when you start the app:

```bash
dotnet run --urls http://localhost:5000
```

## Save, update, and list an object

With the host listening on `http://localhost:5000`, create a saved query with the id `q1` by sending `"version": 0`. Once authentication is enabled in production, add `-H "Authorization: Bearer $TOKEN"` to each request below.

```bash
curl -i -X PUT http://localhost:5000/_saved-objects/query/q1 \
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

On the first write, `DbSavedObjectStore` creates the `_bifrost_saved_objects` table automatically (`CREATE TABLE IF NOT EXISTS`, or an `OBJECT_ID` guard on SQL Server). The table doesn't appear in your GraphQL schema. The `PUT` responds `200 OK` with `"version": 1`:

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

Next, test what happens when a second browser tab also tries to create `q1` (both send `"version": 0`):

```bash
curl -i -X PUT http://localhost:5000/_saved-objects/query/q1 \
  -H "Content-Type: application/json" \
  -d '{
    "id": "q1",
    "type": "query",
    "name": "Quarterly sales (edited)",
    "folder": "reports/2026",
    "definition": { "table": "orders", "limit": 25 },
    "version": 0
  }'
```

Because the stored version is already `1`, the store rejects the second write with `409 Conflict`:

```json
{
  "error": "Saved object 'Query/q1' was modified concurrently: write carried version 0 but the stored version is 1. Reload and retry."
}
```

To recover without clobbering the first tab's object, reload the stored object first:

```bash
curl http://localhost:5000/_saved-objects/query/q1
```

Merge your change into the reloaded object and resend the `PUT` with its current version (`1`). A `PUT` replaces the whole object, so include every field you want to keep; omitting `folder` clears it.

```bash
curl -i -X PUT http://localhost:5000/_saved-objects/query/q1 \
  -H "Content-Type: application/json" \
  -d '{
    "id": "q1",
    "type": "query",
    "name": "Quarterly sales (edited)",
    "folder": "reports/2026",
    "definition": { "table": "orders", "limit": 25 },
    "version": 1
  }'
```

The update succeeds with `200 OK` and advances the object to `"version": 2`:

```json
{
  "id": "q1",
  "type": "query",
  "name": "Quarterly sales (edited)",
  "folder": "reports/2026",
  "definition": { "table": "orders", "limit": 25 },
  "version": 2
}
```

List saved objects by type with either a query parameter or a path segment (`GET /_saved-objects/query` returns the same list):

```bash
curl "http://localhost:5000/_saved-objects?type=query"
```

The store responds `200 OK` with a JSON array holding that same object at version `2`.

To remove the object, send `DELETE http://localhost:5000/_saved-objects/query/q1`. `DELETE` takes no version, removes whatever version is stored, and returns `204 No Content` whether the object existed or not.

### No cascade deletes

Deleting a saved object doesn't cascade to dashboards that reference it. A dashboard tile whose referenced object was deleted shows `"Missing saved object: <id>"`, while every other tile still loads. See [Dashboards](/BifrostQL/guides/workbench/dashboards/).

## If something fails

Check the terminal output if startup or a request fails:

- **Missing `DbConnFactoryResolver.Register`**: The host starts and the `curl` calls on this page still work because the store gets its own factory, while GraphQL requests log `No factory registered for provider 'PostgreSql'` and answer `"Database connection failed."` Add the `Register` call above `WebApplication.CreateBuilder`.
- **Missing `BifrostQL` section**: Startup stops with `"Config is missing BifrostQL entry"` when `appsettings.json` has no `BifrostQL` section.
- **No registered `ISavedObjectStore`**: Calling `UseBifrostSavedObjects()` without `AddBifrostSavedObjects(...)` returns `503` with an empty body on every request that passes the auth check.

## The object model

BifrostQL keeps saved objects separate from server schema metadata and stores each object's `definition` as opaque JSON without reading its inner fields. Every saved object uses this shape:

```jsonc
{
  "id": "q1",                // stable across renames
  "type": "query",
  "name": "Quarterly sales",
  "folder": "reports/2026",  // optional, client-side organization; null = root
  "definition": { /* opaque, type-specific JSON */ },
  "version": 3               // optimistic-concurrency token
}
```

The `type` field ([`SavedObjectType`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/SavedObjects/SavedObject.cs)) accepts `query` (used for charts, pivots, and recordings as well), `form`, `report`, or `dashboard`. Any other string or a numeric value such as `"type": 7` returns `400`. On `PUT`, the body's `type` and `id` must match the `{type}` and `{id}` URL segments, or the store returns `400`.

Version checks cover concurrent creates within one owner's partition the same way they cover updates: if two sessions for the same owner send `"version": 0` for the same `(type, id)`, one gets `"version": 1` and the other gets `409`.

## Authentication

The saved-objects mount inherits its authentication requirement from the selected GraphQL endpoint (the only one, or the one named by `GraphQlEndpoint`). It requires a signed-in caller unless that endpoint sets `DisableAuth`, and it always requires a signed-in caller when no GraphQL endpoint is registered.

Set `RequireAuth` to override that default. For example, set `RequireAuth = true` to keep the store closed alongside an anonymous GraphQL endpoint. Setting `RequireAuth = true` while `BifrostQL:DisableAuth` is `true` rejects anonymous requests with `401`, so leave `RequireAuth` unset locally to inherit `DisableAuth`.

A signed-in caller whose token is read-only can still read objects with `GET`, while `PUT` and `DELETE` fail with `403`.

## Owner partitions and tenancy

Every operation runs inside an owner partition determined by how the store is reached:

- **Signed-in caller:** BifrostQL computes a 64-character lowercase SHA-256 partition key from `user_id` and the tenant claim (the value in the token that says which customer's rows a user may see). The claim name comes from the `tenant-context-key` model metadata key, which defaults to `tenant_id`, the same claim the tenant filter uses; see [Metadata Keys](/BifrostQL/reference/metadata-keys/). Two tenants whose identity providers issue the same subject stay in separate partitions.
- **Anonymous hosted caller:** Every caller shares one `anon` partition.
- **Desktop app:** Each connected database gets its own partition.

A caller can't name another owner in the address, the body, or a header of its own; the owner follows from who they are signed in as.

If a signed-in caller has no `user_id`, or if their tenant claim carries multiple values, they have no stable owner and receive `401`.

Each owner has their own copy under an id, so a caller only ever reads or deletes their own; without one, `GET` returns `404` and `DELETE` returns `204` (leaving any other owner's record untouched). Sending `PUT` for the same id creates a separate object in the caller's own partition.

If the GraphQL endpoint's model can't be loaded (for example, when the database is unreachable), a signed-in request returns `503` with `"Saved objects are temporarily unavailable."` The server logs the underlying error.

## Storage backends

Two storage backends implement `ISavedObjectStore`: `DbSavedObjectStore` for hosted deployments and `FileSavedObjectStore` for local or desktop deployments.

### Hosted (`DbSavedObjectStore`)

[`DbSavedObjectStore`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/SavedObjects/DbSavedObjectStore.cs) persists objects in one database table using parameterized SQL. ASP.NET Core hosts don't wire a store automatically, so pass a `DbSavedObjectStore` instance to `AddBifrostSavedObjects`. Its constructor accepts `(IDbConnFactory, tableName?, maxDefinitionBytes, timeoutSeconds, maxListRows, maxObjectsPerOwner)`, where `timeoutSeconds` is each statement's time limit.

The table defaults to `_bifrost_saved_objects`. A custom `tableName` must equal `_bifrost_saved_objects` or start with `_bifrost_saved_objects_` (`BifrostSystemTables.SavedObjectsPrefix`), and any other name throws `ArgumentException` at construction.

If your database login lacks `CREATE TABLE` permission, pre-create the table yourself. This statement was verified on PostgreSQL and SQLite:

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

For MySQL (backtick-quoted identifiers) and SQL Server, the dialect code uses the same table name, primary key (`owner`, `type`, `id`), and these column types:

| Column | PostgreSQL / SQLite | MySQL | SQL Server |
|---|---|---|---|
| `owner`, `type`, `id` | `VARCHAR(128) NOT NULL` | `VARCHAR(128) NOT NULL` | `NVARCHAR(128) NOT NULL` |
| `name`, `definition` | `TEXT NOT NULL` | `TEXT NOT NULL` | `NVARCHAR(MAX) NOT NULL` |
| `folder` | `TEXT NULL` | `TEXT NULL` | `NVARCHAR(MAX) NULL` |
| `version` | `INTEGER NOT NULL` | `INTEGER NOT NULL` | `INT NOT NULL` |

### Local files and desktop (`FileSavedObjectStore`)

`FileSavedObjectStore(baseDir, maxDefinitionBytes, maxObjectsPerOwner)` stores each object as one JSON file at:

```text
<baseDir>/saved-objects/<owner>/<type>/<id>.json
```

Writes go to a `.tmp` file and rename atomically, and `id` path segments are sanitized so an id can't traverse out of the type directory. On an unauthenticated hosted mount, `<owner>` is `anon`.

The desktop host wires `FileSavedObjectStore` under `~/.config/bifrost` by default, or beside the `--vault` file when `--vault` is passed. It partitions objects per connected database by hashing `anon` and the connection into a 64-character hex `<owner>`, so switching to a second database starts with an empty list and lets you reuse the same ids. Older files left in `saved-objects/anon/` are still read and move to the database-scoped partition on their next write.

## Limits

The store caps what each caller can send, store, or list:

| Limit | Setting | Default | When exceeded |
|---|---|---|---|
| Request body size | `BifrostSavedObjectsOptions.MaxRequestBodyBytes` | `524288` bytes (512 KiB) | The middleware counts received bytes as they arrive (including chunked bodies without `Content-Length`) and returns `413`. |
| Definition size | `SavedObjectJson.DefaultMaxDefinitionBytes` (`maxDefinitionBytes` on both stores) | `262144` bytes (256 KiB, UTF-8) | Both stores reject the write with `400`. |
| Id length | `SavedObjectJson.MaxIdLength` | `128` characters | Both stores reject the write with `400`. |
| Objects per owner | `SavedObjectJson.DefaultMaxObjectsPerOwner` (`maxObjectsPerOwner` on both stores) | `1000` objects | Creating another object returns `507`; updates and deletes of existing objects still succeed. |
| Rows per list (`DbSavedObjectStore`) | `maxListRows` constructor parameter | `100000` rows | `DbSavedObjectStore` throws `InvalidOperationException` and the caller gets the app's `500` response, never a truncated list. |

## Reference

### Routes

[`BifrostSavedObjectsMiddleware`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Server/BifrostSavedObjectsMiddleware.cs) serves the REST endpoints under `BifrostSavedObjectsOptions.Path` (default `/_saved-objects`):

| Method and path | Behavior |
|---|---|
| `GET /_saved-objects` | Lists every object in your partition; add `?type=` to filter by type. |
| `GET /_saved-objects/{type}` | Lists objects of one type, or returns `400` when `{type}` is unrecognized. |
| `GET /_saved-objects/{type}/{id}` | Returns one stored object, or `404` when the id isn't in your partition. |
| `PUT /_saved-objects/{type}/{id}` | Creates or replaces the object and answers `200` with the updated version. |
| `DELETE /_saved-objects/{type}/{id}` | Removes the object from your partition and answers `204`. |

> **In the `edit-db` client:** `examples/edit-db/src/common/saved-objects.ts` exports a helper (`createSavedObjectsClient`) that calls `/_saved-objects` directly, apart from the GraphQL client.

### `BifrostSavedObjectsOptions`

| Option | Type | Default | Behavior |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Setting `false` skips registering the middleware, so requests fall through to the rest of the app. |
| `Path` | `string` | `"/_saved-objects"` | All saved-object routes mount under this URL prefix. |
| `RequireAuth` | `bool?` | `null` (inherit) | A `null` value inherits the auth requirement from `GraphQlEndpoint`; set `true` or `false` to override it. |
| `MaxRequestBodyBytes` | `int` | `524288` (512 KiB) | This option caps the received bytes of a `PUT` request body (see [Limits](#limits)). |
| `GraphQlEndpoint` | `string?` | `null` (sole endpoint) | The middleware uses this registered GraphQL endpoint's model for `tenant-context-key` and its default auth setting. When a host maps more than one GraphQL endpoint with `UseBifrostEndpoints`, set this option explicitly; leaving it `null` with multiple endpoints, or naming a path that matches none, throws `InvalidOperationException` at startup. |

### Error responses

JSON error responses use `{"error": "<message>"}` (single quotes are JSON-escaped as `\u0027` on the wire):

| Status | Body | When it occurs |
|---|---|---|
| `400` | `{"error": "Request body is empty."}` | A `PUT` request arrives with no body. |
| `400` | `{"error": "The request body is not valid JSON."}` | A `PUT` body contains invalid JSON syntax. |
| `400` | `{"error": "Unknown saved-object type '<type>'. Valid types: query, form, report, dashboard."}` | The URL segment, `?type=` query parameter, or body names an unrecognized type. |
| `400` | `{"error": "Saved object 'type'/'id' in the body must match the URL path."}` | The body's `type` or `id` disagrees with the `{type}` or `{id}` URL segment. |
| `400` | `{"error": "Saved object 'definition' is required."}` *(example)* | A required property is missing or has the wrong JSON type (such as a numeric `type`), `id` or `name` is empty, `version` is negative, or `id` length or `definition` size exceeds the limit in [Limits](#limits). |
| `401` | *(empty)* | Auth is required and the caller isn't signed in, `user_id` is missing, or the tenant claim has multiple values. |
| `403` | `{"error": "This token can only read. Make a token that can write."}` | A caller with a read-only token sends `PUT` or `DELETE`. |
| `404` | `{"error": "Saved object '<type>/<id>' not found."}` | A `GET` targets an id absent from the caller's partition. The message echoes the URL `<type>` segment as typed. |
| `405` | `{"error": "Unsupported <METHOD> on '<path>'."}` | A request uses an unsupported HTTP method (such as `POST`) or an invalid segment count. |
| `409` | `{"error": "Saved object '<Type>/<id>' was modified concurrently: write carried version <expected> but the stored version is <actual>. Reload and retry."}` | A create or update sends a stale version. The message uses the PascalCase enum name `<Type>`, such as `Query`. |
| `413` | `{"error": "The request body exceeds the <N>-byte limit."}` | A `PUT` body exceeds `MaxRequestBodyBytes`, where `<N>` is that setting's value. |
| `500` | *(the app's own)* | A list is longer than `maxListRows` (see [Limits](#limits)). |
| `503` | `{"error": "Saved objects are temporarily unavailable."}` *(or empty)* | The served model failed to load for tenant-key lookup (JSON message), or no `ISavedObjectStore` is registered (empty body). |
| `507` | `{"error": "The saved-object limit of 1000 objects has been reached. Delete an object before creating another."}` | A create would push the caller past `maxObjectsPerOwner`. |

For validation `400` errors (marked *example* above), the message names the field that is wrong.

## Related

- [Data workbench overview](/BifrostQL/guides/workbench/): See the surfaces that create and consume saved objects.
- [Dashboards](/BifrostQL/guides/workbench/dashboards/): See how dashboard tiles reference saved objects and handle missing ids.
- [App-metadata overlay](/BifrostQL/concepts/app-metadata-overlay/): Configure read-only presentation settings shared across users.
- [Authentication](/BifrostQL/guides/authentication/): Configure `JwtSettings` and bearer tokens before deploying a hosted store.
- [Metadata Keys](/BifrostQL/reference/metadata-keys/): Check `tenant-context-key` and other model metadata keys.
- [Host Options Reference](/BifrostQL/reference/host-options/): Browse every server registration method and options class, including `BifrostSavedObjectsOptions`.
