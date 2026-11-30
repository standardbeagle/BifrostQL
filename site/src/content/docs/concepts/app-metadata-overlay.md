---
title: "App Metadata Overlay JSON Contract for Client UIs"
description: "Configure BifrostQL's standalone JSON app-metadata overlay to serve entity labels, form widgets, grids, and relationships to SPA and React Native clients."
---

Describe entity labels, form widgets, list grids, saved views, and relationships once in JSON, and every client can render them from a single contract. The **app-metadata overlay** is a standalone JSON presentation layer served to SPA and React Native clients alongside BifrostQL's schema-metadata system.

:::note[Status]
The overlay JSON contract and server pipeline (`AddBifrostAppMetadata`, `UseBifrostAppMetadata`) are implemented. The shipped `@standardbeagle/edit-db` editor does not consume the overlay yet — it introspects the `_dbSchema` GraphQL field instead. Custom SPA and React Native clients consume `GET /_app-metadata` directly, and the Membership Manager sample (`samples/HostedSpa/spa`) reads it through the `useAppMetadata()` hook in the experimental `@bifrostql/app-shell` package.
:::

## Why a separate layer

BifrostQL already has a **schema-metadata** system: the `dbo.table { key: value }` rule grammar that controls *how the GraphQL API itself behaves* — tenant filters, soft-delete, EAV flattening, and policy enforcement. The server consumes that metadata on the query and mutation paths.

Client rendering answers a different question: *how should a UI present this entity to a user?* Presentation is a client concern, so it lives in its own layer with its own JSON contract.

| | Schema metadata | App-metadata overlay |
|---|---|---|
| **Purpose** | Controls API behavior (filtering, mutations, security) | Controls client presentation (labels, forms, grids) |
| **Grammar** | `dbo.table { key: value }` rule strings | Standalone camelCase JSON |
| **Consumed by** | BifrostQL server (query/mutation pipeline) | SPA / React Native clients |
| **Model type** | `DbModel`, `MetadataKeys` | `AppMetadataModel`, `EntityMetadata` |
| **Loader** | `MetadataLoader`, `IMetadataSource` | `AppMetadataLoader`, `IAppMetadataSource` |
| **Keyed by** | Qualified table name | Qualified table name |

Both layers are keyed by qualified table name (for example `dbo.users`), so the overlay aligns with `DbModel` tables without modifying them.

## How the two coexist

`AddBifrostAppMetadata` registers its own `AppMetadataLoader` and `AppMetadataCache` singletons and touches nothing `AddBifrostQL` registers:

- Registration order relative to `AddBifrostQL` does not matter, and omitting the overlay leaves the schema-metadata pipeline unchanged.
- Overlay files use plain camelCase JSON instead of the `{ }` rule-delimiter grammar.
- Schema-metadata rules and overlay entries can describe the same table without overriding each other. At request time, the HTTP endpoint filters the served overlay against the GraphQL endpoint's read policies so a caller receives only entities, fields, and relationships it may read.

## The overlay shape

`AppMetadataModel` is a pure data aggregate with no database or GraphQL dependency. Its top-level properties are `Entities` (keyed by qualified table name) and `Workflows` (a list of `WorkflowDefinition` entries):

- **`EntityMetadata`** — label, icon, display fields, navigation placement, plus nested `Fields`, `Grid`, and `Relationships`.
- **`FieldMetadata`** — widget hint, validation rule, visibility, read-only flag, help text, and layout group.
- **`GridPresetMetadata`** — default columns, filters, sort directives, named `SavedViews` (`SavedViewMetadata`), and bulk actions.
- **`RelationshipMetadata`** — target entity (by qualified table name), relationship kind (`foreignKeySelector`, `childCollection`, `nestedPanel`), foreign-key field, display columns, and label.

### File format

The overlay JSON is a top-level object with two keys: `entities` (a map from **qualified table name**, such as `main.members`, to an `EntityMetadata` object) and `workflows` (an array of declarative workflow definitions). Every property name is camelCase and case-sensitive during deserialization; absent keys take the defaults listed in the tables below.

```jsonc
{
  "entities": {
    "<schema>.<table>": {
      "label":         "Display name",
      "icon":          "person",                        // free-form icon hint
      "navPlacement":  "main",                          // free-form nav slot hint
      "displayFields": [ "first_name", "last_name" ],   // for relationship pickers
      "fields": {
        "<col>": {
          "widget":     "text",                         // free-form widget hint
          "group":      "Identity",                     // form-section label
          "validation": "email",                        // free-form validation hint
          "visible":    true,                           // default true
          "readOnly":   false,                          // default false
          "helpText":   "Free-form help text"
        }
      },
      "grid": {
        "defaultColumns": [ "first_name", "last_name", "email" ],
        "defaultSort":    [ "last_name asc" ],
        "defaultFilters": [ "status = active" ],
        "savedViews": {
          "<viewId>": {
            "name":    "Display label",
            "columns": [ "first_name", "last_name" ],
            "filters": [ "status = inactive" ],
            "sort":    [ "last_name asc" ]
          }
        },
        "bulkActions": [ "export", "email" ]
      },
      "relationships": {
        "<relName>": {
          "label":           "Household",
          "targetEntity":    "main.households",
          "kind":            "foreignKeySelector",      // foreignKeySelector | childCollection | nestedPanel
          "foreignKeyField": "household_id",
          "displayColumns":  [ "name" ]
        }
      }
    }
  },
  "workflows": []
}
```

Only `relationships.<relName>.kind` is a validated enum (`foreignKeySelector`, `childCollection`, or `nestedPanel`). All other string hints — `icon`, `navPlacement`, `widget`, `validation`, `defaultFilters`, `defaultSort`, `bulkActions`, and saved-view `filters`/`sort` — are free-form opaque strings that the server stores verbatim without validating against a fixed list.

#### Top-level (`AppMetadataModel`)

| Key | Type | Default | Notes |
|---|---|---|---|
| `entities` | `Record<string, EntityMetadata>` | `{}` | Keyed by qualified table name (`<schema>.<table>`). |
| `workflows` | `WorkflowDefinition[]` | `[]` | Declarative workflow definitions (`name`, `trigger`, optional `inputs`, optional `outputs`, `steps`). See [Workflows](/BifrostQL/guides/workflows/). |

#### Entity (`EntityMetadata`)

| Key | Type | Default | Notes |
|---|---|---|---|
| `label` | `string \| null` | `null` | Omitted when `null`; clients fall back to the qualified table name. |
| `icon` | `string \| null` | `null` | Free-form icon hint (for example a Material or Lucide name). |
| `navPlacement` | `string \| null` | `null` | Free-form navigation placement hint (for example `"main"` or `"related"`). |
| `displayFields` | `string[]` | `[]` | Column names used for compact row labels such as pick lists. |
| `fields` | `Record<string, FieldMetadata>` | `{}` | Keyed by column name. |
| `grid` | `GridPresetMetadata \| null` | `null` | List/table preset; omitted when `null`. |
| `relationships` | `Record<string, RelationshipMetadata>` | `{}` | Keyed by relationship name. |

#### Field (`FieldMetadata`)

| Key | Type | Default | Notes |
|---|---|---|---|
| `widget` | `string \| null` | `null` | Free-form widget hint (for example `"text"`, `"select"`, `"datepicker"`, `"fk-lookup"`). |
| `validation` | `string \| null` | `null` | Free-form client-interpreted validation rule or expression. |
| `visible` | `boolean` | `true` | Controls whether the field is shown in the UI. |
| `readOnly` | `boolean` | `false` | Controls whether the field is editable in the UI. |
| `helpText` | `string \| null` | `null` | Help text displayed alongside the field. |
| `group` | `string \| null` | `null` | Form section or layout group name. |

#### Grid preset (`GridPresetMetadata`) and saved view (`SavedViewMetadata`)

| Object | Key | Type | Default | Notes |
|---|---|---|---|---|
| `grid` | `defaultColumns` | `string[]` | `[]` | Ordered default grid columns. |
| `grid` | `defaultFilters` | `string[]` | `[]` | Free-form default filter strings. |
| `grid` | `defaultSort` | `string[]` | `[]` | Sort directives such as `"last_name asc"`. |
| `grid` | `savedViews` | `Record<string, SavedViewMetadata>` | `{}` | Named views keyed by view identifier. |
| `grid` | `bulkActions` | `string[]` | `[]` | Free-form bulk-action identifiers. |
| `savedViews.<id>` | `name` | `string \| null` | `null` | Display name; clients fall back to the view key when `null`. |
| `savedViews.<id>` | `columns` | `string[]` | `[]` | Inherits `grid.defaultColumns` when empty. |
| `savedViews.<id>` | `filters` | `string[]` | `[]` | Free-form filter strings for the view. |
| `savedViews.<id>` | `sort` | `string[]` | `[]` | Inherits `grid.defaultSort` when empty. |

#### Relationship (`RelationshipMetadata`)

| Key | Type | Default | Notes |
|---|---|---|---|
| `label` | `string \| null` | `null` | Human-readable label for the relationship. |
| `targetEntity` | `string \| null` | `null` | Qualified table name of the related entity. |
| `kind` | enum string | `"foreignKeySelector"` | One of `foreignKeySelector`, `childCollection`, `nestedPanel`. |
| `foreignKeyField` | `string \| null` | `null` | Column name carrying the foreign key. |
| `displayColumns` | `string[]` | `[]` | Target-entity columns shown in a `childCollection` or `nestedPanel`. |

## Loading the overlay

Overlay entries come from one or more `IAppMetadataSource` instances, merged in priority order by `AppMetadataLoader`:

- **`FileAppMetadataSource`** (`BifrostQL.Core`) — reads the overlay from a JSON file on disk (`priority` defaults to `0`). A missing file yields an empty overlay.
- **`DatabaseAppMetadataSource`** (`BifrostQL.SqlServer` package) — reads the overlay from a SQL Server table, one entity per row. Its constructor is `DatabaseAppMetadataSource(string connectionString, string tableName = "_bifrost_app_metadata", int priority = 100)`. A missing table yields an empty overlay, and rows with a `NULL` `metadata` value are skipped.
- **`CompositeAppMetadataSource`** (`BifrostQL.Core`) — merges several sources in ascending priority order. When more than one source supplies the same qualified table name, the higher-priority source replaces the lower-priority entry (entries are not deep-merged).

```csharp
services.AddBifrostAppMetadata(new IAppMetadataSource[]
{
    new FileAppMetadataSource("app-metadata.json"),          // priority 0
    new DatabaseAppMetadataSource(connectionString),         // priority 100
});
```

### Database table schema for `DatabaseAppMetadataSource`

`DatabaseAppMetadataSource` requires `tableName` to be `_bifrost_app_metadata` or start with `_bifrost_app_metadata_` so `DbModel` keeps the table hidden from every served GraphQL schema and protocol adapter. Passing any other name throws `ArgumentException`.

Create the SQL Server table with two `NVARCHAR` columns — `table_name` holding the qualified table name and `metadata` holding a single `EntityMetadata` JSON object:

```sql
CREATE TABLE dbo._bifrost_app_metadata (
    table_name NVARCHAR(256) NOT NULL PRIMARY KEY,
    metadata   NVARCHAR(MAX) NULL
);
```

### Caching, reload, and workflows

`AppMetadataCache` loads the overlay lazily on the first request and memoizes a successful load for the lifetime of the process. Edits to the JSON file or database rows do not take effect until the process restarts. If a load faults or is cancelled, `AppMetadataCache` does not cache the failure — it resets the memo so the next request retries.

`AppMetadataLoader` loads both `entities` and `workflows` from its `IAppMetadataSource` instances into the cached `AppMetadataModel`. A composite source keeps every source's workflows; a higher-priority source's workflow replaces a lower-priority one of the same name (case-insensitive). A custom `IAppMetadataSource` supplies workflows by implementing `LoadWorkflowsAsync`, which defaults to none. Register them with `WorkflowConfigCollector.FromOverlay(model)`.

## Serving the overlay to clients

Mount the HTTP endpoint so SPA and React Native clients can fetch the overlay alongside GraphQL:

```csharp
app.UseBifrostAppMetadata();                    // GET /_app-metadata
// or with options
app.UseBifrostAppMetadata(o => o.Path = "/meta");
```

### Authentication

`UseBifrostAppMetadata` derives its authentication requirement at startup from the GraphQL endpoint it filters against (`BifrostAppMetadataOptions.GraphQlEndpoint`, or the sole registered endpoint):

| Configuration | Behavior |
|---|---|
| One GraphQL endpoint registered, `RequireAuth` is `null` (default) | Inherits that endpoint's auth requirement: requires a signed-in caller unless the endpoint sets `DisableAuth`. |
| Multiple GraphQL endpoints registered, `GraphQlEndpoint` names one, `RequireAuth` is `null` | Inherits the named endpoint's auth requirement. |
| Multiple GraphQL endpoints registered with `GraphQlEndpoint` unset, or `GraphQlEndpoint` names no registered endpoint (with `Enabled = true`) | `UseBifrostAppMetadata` throws `InvalidOperationException` at startup rather than mounting with an ambiguous target. |
| No GraphQL endpoint registered, `RequireAuth` is `null` | Requires authentication (fail-closed). |
| `RequireAuth = true` | Requires authentication even in front of an anonymous (`DisableAuth`) GraphQL endpoint. |
| `RequireAuth = false` | Allows anonymous callers. |

When a request is refused — because the caller is anonymous while auth is required, an authenticated principal projects to an empty user context, or identity projection faults (such as an unmapped OIDC issuer, even when `RequireAuth = false`) — the middleware responds with HTTP `401 Unauthorized` and an empty response body.

:::caution[Middleware ordering]
Call `UseBifrostAppMetadata()` **after** `UseBifrostQL()`, `UseBifrostEndpoints()`, or explicit `UseAuthentication()`. Mounted earlier in the pipeline, the middleware sees every caller as anonymous and returns `401` wherever authentication is required.
:::

### Endpoint contract

`BifrostAppMetadataMiddleware` handles `GET` requests matching `BifrostAppMetadataOptions.Path` (default `/_app-metadata`, case-insensitive; non-matching methods or paths pass through, and setting `Enabled = false` disables the mount).

- **Content type:** `application/json` (UTF-8 encoded, with no `charset` parameter).
- **Empty overlay:** When no overlay sources are registered, the endpoint returns HTTP `200` with `{"entities":{},"workflows":[]}` rather than `404`.
- **Per-caller visibility filtering:** When a Bifrost data path (`IQueryIntentExecutor`) is registered, `AppMetadataVisibility.Project` filters the overlay for each caller against the GraphQL endpoint's read policies before serialization. Two callers can receive different overlays:
  - Entities whose table is absent from the model or unreadable by the caller are excluded.
  - Columns the caller cannot read (or that do not exist on the table) are dropped from `fields`, `displayFields`, `grid.defaultColumns`, `grid.defaultFilters`, and `grid.defaultSort`. A `defaultSort` directive is checked by the column name before its first space. A `defaultFilters` entry is kept when its first identifier is a column the caller can read and no word in it names a column the caller cannot read, so `status = active` survives for a caller who can read `status`.
  - Relationships whose `targetEntity` is not visible to the caller are omitted; on surviving relationships, an unreadable `foreignKeyField` is cleared and omitted.
  - `workflows` is always `[]`: definitions name tables and step logic the caller may not read, so the endpoint never serves them.
  - When no `IQueryIntentExecutor` is registered in the host, no table model exists to filter against and the overlay is returned unfiltered (guarded by the fail-closed auth requirement).

### Consuming the overlay from a client

Any SPA or React Native client fetches `GET /_app-metadata` with the same cookie or bearer token it sends to `/graphql`, then reads `entities["<schema>.<table>"]` to drive navigation, form controls, and grid presets. In React apps using the experimental `@bifrostql/app-shell` package, `useAppMetadata()` derives `/_app-metadata` from the configured `BifrostProvider` GraphQL endpoint, attaches bearer tokens via `getToken`, and caches the parsed response.

## Example: a Membership Manager

A Membership Manager application tracks `main.members`, `main.households`, `main.dues_invoices`, `main.events`, and related tables. Every presentation concern is stored as data in the overlay:

- **Labels and navigation** — `main.members` maps to `"Members"`, icon `person`, nav placement `main`.
- **Forms** — each field carries a widget (`text`, `select`, `datepicker`, `fk-lookup`), a layout group, and optional validation or help text.
- **Grids** — each entity's `grid` preset defines default columns, sort order, filters, saved views, and bulk actions.
- **Relationships** — `main.members` links to `main.households` (`foreignKeySelector`) and `main.household_members` (`childCollection`); `main.events` links to `main.event_rsvps` and `main.event_attendance` (`childCollection`).

Excerpt for `main.members` from [`samples/HostedSpa/membership-manager.appmetadata.json`](https://github.com/standardbeagle/BifrostQL/blob/main/samples/HostedSpa/membership-manager.appmetadata.json):

```json
{
  "entities": {
    "main.members": {
      "label": "Members",
      "icon": "person",
      "navPlacement": "main",
      "displayFields": [ "first_name", "last_name" ],
      "fields": {
        "first_name": { "widget": "text", "group": "Identity" },
        "email": { "widget": "text", "validation": "email", "group": "Contact", "helpText": "Primary contact email." },
        "status": { "widget": "select", "group": "Membership" },
        "joined_on": { "widget": "datepicker", "group": "Membership" },
        "tenant_id": { "widget": "fk-lookup", "group": "Admin", "visible": false, "readOnly": true }
      },
      "grid": {
        "defaultColumns": [ "first_name", "last_name", "email", "phone", "status" ],
        "defaultSort": [ "last_name asc" ],
        "defaultFilters": [ "status = active" ],
        "savedViews": {
          "active": { "name": "Active Members", "filters": [ "status = active" ] }
        },
        "bulkActions": [ "export", "email" ]
      },
      "relationships": {
        "household": {
          "label": "Household",
          "targetEntity": "main.households",
          "kind": "foreignKeySelector",
          "foreignKeyField": "household_id"
        }
      }
    }
  }
}
```

### Verify the endpoint

Request `/_app-metadata` with a valid credential (session cookie or bearer token) and inspect the `Content-Type` header and JSON payload:

```bash
curl -i -H "Authorization: Bearer <token>" http://localhost:5000/_app-metadata
```

```http
HTTP/1.1 200 OK
Content-Type: application/json

{"entities":{"main.members":{"label":"Members","icon":"person","displayFields":["first_name","last_name"],"navPlacement":"main","fields":{"first_name":{"widget":"text","visible":true,"readOnly":false,"group":"Identity"}},"grid":{"defaultColumns":["first_name","last_name","email","phone","status"],"defaultFilters":["status = active"],"defaultSort":["last_name asc"],"savedViews":{"active":{"name":"Active Members","columns":[],"filters":["status = active"],"sort":[]}},"bulkActions":["export","email"]},"relationships":{"household":{"targetEntity":"main.households","kind":"foreignKeySelector","foreignKeyField":"household_id","displayColumns":[],"label":"Household"}}}},"workflows":[]}
```

The body above is abbreviated to one field and one saved view. Omitting credentials when auth is required returns `HTTP/1.1 401 Unauthorized` with an empty body.

## Related

- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — read policies that `AppMetadataVisibility` enforces on `/_app-metadata`.
- [_dbSchema Introspection](/BifrostQL/reference/db-schema/) — per-caller GraphQL schema introspection used by `@standardbeagle/edit-db`.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — server-side schema-metadata keys.
- [Metadata-Driven Database Workflows](/BifrostQL/guides/workflows/) — defining and running the `workflows` array stored in the overlay JSON.
- [Saved Queries, Forms, Reports, Dashboards](/BifrostQL/concepts/saved-objects/) — the read/write `/_saved-objects` pipeline.
- [Hosting an SPA and GraphQL API Together](/BifrostQL/guides/hosted-spa/) — mounting `UseBifrostAppMetadata` alongside `UseBifrostQL` and `UseBifrostSpa`.
