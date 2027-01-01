---
title: "App Metadata Overlay for Client UIs"
description: "Serve entity labels, form widgets, grid presets, and relationships as policy-filtered JSON from GET /_app-metadata alongside your GraphQL API."
---

Suppose you're building a UI over the `shop` database from the [Quickstart](/BifrostQL/getting-started/). The database schema tells you `dbo.customers` has an `email` column, yet your forms and grids still need labels, widgets, and default columns. BifrostQL's app-metadata overlay stores those UI hints in JSON and serves them from `GET /_app-metadata`, filtered by each caller's read policies.

If your client only needs raw database types and foreign keys, query [`_dbSchema`](/BifrostQL/reference/db-schema/) instead.

Your own client reads `/_app-metadata`; the built-in data editor doesn't load it, and the workbench form builder reads only its field hints.

## Serve an overlay on the shop database

Start from your `shop` project. Create `app-metadata.json` in the folder where you run `dotnet run` (relative paths resolve against the working directory).

Add this JSON to describe `dbo.customers` and `dbo.orders`:

```json
{
  "entities": {
    "dbo.customers": {
      "label": "Customers",
      "icon": "person",
      "displayFields": ["name"],
      "fields": {
        "email": {
          "widget": "text",
          "validation": "email"
        }
      },
      "grid": {
        "defaultColumns": ["name", "email"],
        "defaultSort": ["name asc"]
      }
    },
    "dbo.orders": {
      "label": "Orders",
      "relationships": {
        "customer": {
          "label": "Customer",
          "targetEntity": "dbo.customers",
          "kind": "foreignKeySelector",
          "foreignKeyField": "customer_id"
        }
      }
    }
  },
  "workflows": []
}
```

`dbo.customers` needs its own entry under `entities`, or BifrostQL leaves the `customer` relationship out of the answer. A relationship is also dropped when the caller can't read its `targetEntity`.

In `Program.cs`, add `using BifrostQL.Core.AppMetadata;` at the top. Then register the file source after `var builder = WebApplication.CreateBuilder(args);`:

```csharp
builder.Services.AddBifrostAppMetadata(new IAppMetadataSource[]
{
    new FileAppMetadataSource("app-metadata.json")
});
```

Mount the endpoint after `app.UseBifrostQL()`:

```csharp
app.UseBifrostAppMetadata(); // GET /_app-metadata by default
```

Pass `o => o.Path = "/meta"` to change the path, or set `o.Enabled = false` to disable the endpoint.

Start the host and fetch `/_app-metadata`. The Quickstart keeps `DisableAuth: true` in `appsettings.json`; with authentication on, pass `-H "Authorization: Bearer <token>"`:

```bash
curl -i http://localhost:5000/_app-metadata
```

The endpoint answers with `Content-Type: application/json` (without a `charset` parameter) and fills in defaults for omitted keys:

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "entities": {
    "dbo.customers": {
      "label": "Customers",
      "icon": "person",
      "displayFields": ["name"],
      "fields": {
        "email": {
          "widget": "text",
          "validation": "email",
          "visible": true,
          "readOnly": false
        }
      },
      "grid": {
        "defaultColumns": ["name", "email"],
        "defaultFilters": [],
        "defaultSort": ["name asc"],
        "savedViews": {},
        "bulkActions": []
      },
      "relationships": {}
    },
    "dbo.orders": {
      "label": "Orders",
      "displayFields": [],
      "fields": {},
      "relationships": {
        "customer": {
          "targetEntity": "dbo.customers",
          "kind": "foreignKeySelector",
          "foreignKeyField": "customer_id",
          "displayColumns": [],
          "label": "Customer"
        }
      }
    }
  },
  "workflows": []
}
```

In a browser client, check the status before reading JSON because `401` has no body. Use `?.` for entities a caller may not see:

```js
const res = await fetch("/_app-metadata");
if (!res.ok) throw new Error(`Overlay request failed: ${res.status}`);
const overlay = await res.json();
const customers = overlay.entities["dbo.customers"];
const heading = customers?.label ?? "Customers";
const columns = customers?.grid?.defaultColumns ?? [];
```

### Troubleshooting

If the response isn't what you expect, check these causes:

- **HTTP `401`**: Sign-in is required and no valid caller reached the endpoint; see [Authentication and middleware order](#authentication-and-middleware-order).
- **HTTP `200` with `{"entities":{},"workflows":[]}`**: No sources are registered, read policies hid every table, or the file wasn't found. See [Caching and recovery](#caching-and-recovery) for missing files.
- **HTTP `500` mentioning `RelationshipKind`**: A file source has an invalid `kind` value. For example, `"lookup"` fails with `The JSON value could not be converted to BifrostQL.Core.AppMetadata.RelationshipKind`. Fix the file and retry, no restart needed.
- **A key disappears**: JSON property names are camelCase and case-sensitive, so `"Label"` or an unknown key is ignored. Table names under `entities` match without regard to case.
- **HTTP `404` on `POST`**: The endpoint handles `GET` only (matching the path without regard to case), so other methods pass through.

For a larger example with widgets on every field and saved views, see [`samples/HostedSpa/membership-manager.appmetadata.json`](https://github.com/standardbeagle/BifrostQL/blob/main/samples/HostedSpa/membership-manager.appmetadata.json).

## How it fits alongside schema metadata

Leaving the overlay out changes nothing in the GraphQL API or [schema metadata](/BifrostQL/reference/metadata-keys/), and both can describe the same table.

| Aspect | Schema metadata | App-metadata overlay |
|---|---|---|
| **Purpose** | Rules control API behavior such as filtering, mutations, and access policies. | JSON hints describe client labels, forms, grids, and relationships. |
| **Format** | Files use `dbo.table { key: value }` rule strings. | Sources store standalone camelCase JSON. |
| **Consumed by** | BifrostQL reads it to control what the API allows. | Client apps fetch it from `GET /_app-metadata`. |

## Workflows in the overlay

Overlay JSON can hold workflow definitions under `workflows`, though `GET /_app-metadata` always returns `"workflows": []` on a GraphQL host. Across multiple sources, BifrostQL keeps every workflow and lets a higher-priority source replace one with the same name.

On the server, validate them with `WorkflowConfigCollector.FromOverlay(model)` or `WorkflowConfigCollector.FromJson(json)`. Neither registers anything in DI; register the returned `IReadOnlyDictionary<string, WorkflowDefinition>` with `AddSingleton<IReadOnlyDictionary<string, WorkflowDefinition>>(...)`. See [Workflows](/BifrostQL/guides/workflows/).

## Sources, priority, and caching

`AddBifrostAppMetadata` merges its `IAppMetadataSource` instances in ascending priority order:

- **`FileAppMetadataSource`** reads a JSON file from disk (default `priority` `0`).
- **`DatabaseAppMetadataSource`** reads one entity JSON object per row from SQL Server, using `DatabaseAppMetadataSource(string connectionString, string tableName = "_bifrost_app_metadata", int priority = 100)`. A missing table yields an empty overlay, and rows with `NULL` in `metadata` are skipped.

```csharp
builder.Services.AddBifrostAppMetadata(new IAppMetadataSource[]
{
    new FileAppMetadataSource("app-metadata.json"),  // priority 0
    new DatabaseAppMetadataSource(connectionString), // priority 100
});
```

When two sources define the same table, the higher-priority source replaces the entire entity without deep-merging. A database row with `{"label":"From DB"}` replaces the file's fields and grid.

### SQL Server table schema

`DatabaseAppMetadataSource` requires `tableName` to be `_bifrost_app_metadata` or start with `_bifrost_app_metadata_` so it stays hidden from GraphQL and every protocol adapter. Querying it over GraphQL returns `Cannot query field '_bifrost_app_metadata' on type 'database'.` Any other table name throws `ArgumentException`:

```text
The table name must be '_bifrost_app_metadata' or start with '_bifrost_app_metadata_' so it stays hidden from every served model. (Parameter 'tableName')
```

Create the table with `table_name` for the qualified table name and `metadata` for one entity JSON object:

```sql
CREATE TABLE dbo._bifrost_app_metadata (
    table_name NVARCHAR(256) NOT NULL PRIMARY KEY,
    metadata   NVARCHAR(MAX) NULL
);
```

Each row's `metadata` holds the entity object alone, without the `"entities"` wrapper:

```sql
INSERT INTO dbo._bifrost_app_metadata (table_name, metadata) VALUES ('dbo.customers', '{"label":"Customers","displayFields":["name"]}');
```

### Caching and recovery

BifrostQL loads the overlay on the first request and caches a successful load until restart. Later file or database edits take effect after a restart.

- **Missing file**: A missing file adds no entries and is cached that way; other sources still apply, and with no other source the answer is `{"entities":{},"workflows":[]}`. Fix the path and restart the host.
- **Broken file**: If reading or parsing an existing file fails, the request fails and BifrostQL doesn't cache the error. Fix the file and retry without restarting.
- **Unreadable database row**: BifrostQL logs a warning, skips the row, and serves the rest. Any file entry for that table applies instead, and a repaired row loads after a restart.

## Authentication and middleware order

:::caution[Middleware ordering]
Call `UseBifrostAppMetadata()` **after** `UseBifrostQL()` or explicit `UseAuthentication()`. Mounted earlier, the middleware sees every caller as anonymous.
:::

At startup, `UseBifrostAppMetadata` sets its auth rule from `BifrostAppMetadataOptions.GraphQlEndpoint` (or the sole GraphQL endpoint) and `BifrostAppMetadataOptions.RequireAuth`:

| Configuration | Behavior |
|---|---|
| One GraphQL endpoint, `RequireAuth` is `null` (default) | `/_app-metadata` uses the GraphQL endpoint's sign-in rule, requiring sign-in unless `DisableAuth` is set. |
| Multiple GraphQL endpoints, `GraphQlEndpoint` names one, `RequireAuth` is `null` | The endpoint inherits the named endpoint's auth rule. |
| Multiple GraphQL endpoints, `GraphQlEndpoint` unset (`Enabled = true`) | Startup throws `InvalidOperationException`: `UseBifrostAppMetadata: N GraphQL endpoints are registered; set BifrostAppMetadataOptions.GraphQlEndpoint to the one this mount serves.` |
| `GraphQlEndpoint` names no registered endpoint (`Enabled = true`) | Startup throws `InvalidOperationException`: `UseBifrostAppMetadata: '<path>' names no registered GraphQL endpoint.` |
| No GraphQL endpoint, `RequireAuth` is `null` | The endpoint requires sign-in. |
| `RequireAuth = true` | The endpoint requires sign-in even beside a `DisableAuth` GraphQL endpoint. |
| `RequireAuth = false` | The endpoint allows anonymous callers. **Warning:** without a GraphQL endpoint to filter against, anyone gets the full unfiltered overlay. |

The endpoint returns HTTP `401 Unauthorized` with an empty body when sign-in is required and the caller is anonymous. It also returns `401` when the user context is empty or the caller's token can't be turned into a signed-in user.

## Per-caller read filtering

On a host with a GraphQL endpoint, `GET /_app-metadata` filters the overlay against that endpoint's [read policies](/BifrostQL/guides/authorization/). Each caller sees only tables and columns they may read, and denied or unknown entries drop out:

- **Tables**: Entries for unreadable or unknown tables disappear. Adding a column-read rule without `policy-actions` denies the whole table for non-admins.
- **Fields**: `fields` and `displayFields` keep only readable columns.
- **Grids and saved views**: `grid.defaultColumns`, `grid.defaultSort`, `grid.defaultFilters`, and each saved view's `columns`, `filters`, and `sort` drop denied columns. If `salary` is denied, `salary desc`, `salary > 1`, and `status = salary` drop out while `status = active` stays.
- **Relationships**: `relationships.<name>.displayColumns` and dotted paths like `teams.name` (a column on a linked table) keep only readable columns. A `childCollection` relationship's `foreignKeyField` stays in the response.

In versions after NuGet 0.4.1326, this filtering covers saved views, relationship columns, and dotted paths too.

Without a GraphQL endpoint, BifrostQL has no database model to filter against and returns the overlay unfiltered.

:::caution[Free-form text isn't filtered]
`label`, `helpText`, and `validation` are served as written. Keep restricted column names out of them.
:::

## JSON contract reference

Only `relationships.<name>.kind` is validated against a fixed enum on load. BifrostQL passes string hints like `widget`, `validation`, `icon`, `navPlacement`, `group`, and `bulkActions` through unchanged, so your client decides what they mean.

Omitted keys receive the defaults below, and `null` properties are left out of the response. A JSON `null` where a list or object is expected counts as absent.

### Top-level

| Key | Type | Default | Description |
|---|---|---|---|
| `entities` | `Record<string, EntityMetadata>` | `{}` | Each entry holds one table's UI hints, keyed by `<schema>.<table>`. |
| `workflows` | `WorkflowDefinition[]` | `[]` | Authored workflow definitions live here; see [Workflows in the overlay](#workflows-in-the-overlay). |

### Entity (`entities.<schema>.<table>`)

| Key | Type | Default | Description |
|---|---|---|---|
| `label` | `string \| null` | `null` | The table's display name appears in headings or navigation. |
| `icon` | `string \| null` | `null` | Icon identifier for the table, such as `"person"`. |
| `navPlacement` | `string \| null` | `null` | Navigation slot for the table, such as `"main"`. |
| `displayFields` | `string[]` | `[]` | These columns combine to form compact row labels. |
| `fields` | `Record<string, FieldMetadata>` | `{}` | Per-column form and display hints are keyed by column name. |
| `grid` | `GridPresetMetadata \| null` | `null` | Default grid columns, filters, sorts, and saved views live here. |
| `relationships` | `Record<string, RelationshipMetadata>` | `{}` | Named definitions describe links to related tables. |

### Field (`fields.<column>`)

| Key | Type | Default | Description |
|---|---|---|---|
| `widget` | `string \| null` | `null` | Input-control hint, such as `"text"`, `"select"`, `"datepicker"`, or `"fk-lookup"`. |
| `validation` | `string \| null` | `null` | Client-side validation rule string. |
| `visible` | `boolean` | `true` | Hint for your client to show (`true`) or hide (`false`) the field. The server doesn't enforce it; see the [authorization guide](/BifrostQL/guides/authorization/) for rules that restrict access. |
| `readOnly` | `boolean` | `false` | Hint for your client to make the field editable (`false`) or read-only (`true`). The server doesn't enforce it, and `readOnly` does not stop a write; see the [authorization guide](/BifrostQL/guides/authorization/) for rules that do. |
| `helpText` | `string \| null` | `null` | Guidance text displays beside the field. |
| `group` | `string \| null` | `null` | Fields sharing a section name belong to the same form group. |

### Grid (`grid`) and saved view (`grid.savedViews.<id>`)

| Object | Key | Type | Default | Description |
|---|---|---|---|---|
| `grid` | `defaultColumns` | `string[]` | `[]` | The grid opens with these columns in order. |
| `grid` | `defaultFilters` | `string[]` | `[]` | Initial filter expressions such as `"status = active"` apply on load. |
| `grid` | `defaultSort` | `string[]` | `[]` | Initial sort directives such as `"name asc"` apply on load. |
| `grid` | `savedViews` | `Record<string, SavedViewMetadata>` | `{}` | Named presets populate a view switcher. |
| `grid` | `bulkActions` | `string[]` | `[]` | Multi-row toolbar action names, such as `"export"` or `"email"`. |
| `savedViews.<id>` | `name` | `string \| null` | `null` | The view switcher shows this label. |
| `savedViews.<id>` | `columns` | `string[]` | `[]` | Selecting the view displays these columns. |
| `savedViews.<id>` | `filters` | `string[]` | `[]` | Selecting the view applies these filter expressions. |
| `savedViews.<id>` | `sort` | `string[]` | `[]` | Selecting the view applies these sort directives. |

### Relationship (`relationships.<name>`)

| Key | Type | Default | Description |
|---|---|---|---|
| `label` | `string \| null` | `null` | Forms and detail views show this heading for the related records. |
| `targetEntity` | `string \| null` | `null` | The related table is named as `<schema>.<table>`. |
| `kind` | enum string | `"foreignKeySelector"` | Relationship style: `foreignKeySelector`, `childCollection`, or `nestedPanel`. In a file source, any other value makes the request fail with HTTP `500`; a database row with one is skipped. |
| `foreignKeyField` | `string \| null` | `null` | This column links parent and child rows. For a `childCollection`, write the foreign-key column on the child table. |
| `displayColumns` | `string[]` | `[]` | These columns from the target table appear in a picker or child list. |

## Related

- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/): for the read rules that filter `/_app-metadata` per caller.
- [`_dbSchema` Introspection](/BifrostQL/reference/db-schema/): when you need live tables, columns, and foreign keys without custom UI hints.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): for server-side query, mutation, tenant, and soft-delete rules.
- [Metadata-Driven Database Workflows](/BifrostQL/guides/workflows/): when you want to run server-side workflows from the overlay's `workflows` array.
- [Saved Queries, Forms, Reports, Dashboards](/BifrostQL/concepts/saved-objects/): when end users create and save their own views and forms on `/_saved-objects`.
- [Hosting an SPA and GraphQL API Together](/BifrostQL/guides/hosted-spa/): when you want to mount `UseBifrostAppMetadata` beside `UseBifrostQL` and `UseBifrostSpa`.
