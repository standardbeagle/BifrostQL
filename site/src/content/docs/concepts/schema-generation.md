---
title: "Automatic GraphQL Schema Generation from SQL Databases"
description: "How BifrostQL introspects SQL Server, Postgres, MySQL, and SQLite schemas to generate GraphQL types, paged queries, aggregates, pivots, and mutations."
---

BifrostQL introspects your database tables, views, columns, keys, and foreign keys to generate a GraphQL schema with no mapping files or code-generation step.

## How it works

The first time an endpoint path's schema is needed, BifrostQL:

1. Connects to your database using the configured provider
2. Reads tables, views, columns, primary keys, indexes, and foreign key relationships
3. Applies metadata rules to hide tables and columns, configure modules, and adjust behavior
4. Maps SQL types to GraphQL types using the dialect's type mapper
5. Generates paged query, aggregate, pivot, and optional history root fields, relationship fields, mutation and batch fields, and filter, sort, and input types
6. Caches the built schema per endpoint path in memory

When you add a table or column to the database, [reload the schema](#reloading-the-schema) so the next request sees the new field and nullability. A restart does the same.

## Type mapping

Each SQL dialect defines its own type mapper:

| SQL Type | SQL Server | PostgreSQL | MySQL | SQLite |
|----------|------------|------------|-------|--------|
| `int`, `integer`, `int4`, `serial`, `mediumint` | `Int` (`int`) | `Int` (`integer`, `int`, `int4`, `serial`) | `Int` (`int`, `integer`, `mediumint`, `smallint unsigned`, `mediumint unsigned`) | `Int` (`integer`, `int`, `mediumint`) |
| `smallint`, `int2`, `smallserial` | `Short` (`smallint`) | `Short` (`smallint`, `int2`, `smallserial`) | `Short` (`smallint`) | `Short` (`smallint`) |
| `tinyint` | `Byte` | — | `Short` (`tinyint`), `Byte` (`tinyint unsigned`); `Boolean` for `tinyint(1)` | `Byte` |
| `bigint`, `int8`, `bigserial` | `BigInt` (`bigint`) | `BigInt` (`bigint`, `int8`, `bigserial`) | `BigInt` (`bigint`, `int unsigned`, `bigint unsigned`) | `BigInt` (`bigint`) |
| `decimal`, `numeric` | `Decimal` | `Decimal` | `Decimal` | `Decimal` |
| `money`, `smallmoney` | `Decimal` | `String` (`money`) | — | — |
| `float`, `real`, `double` (`float4`, `float8`, `double precision`) | `Float` | `Float` | `Float` | `Float` |
| `bit`, `boolean`, `bool` | `Boolean` (`bit`) | `Boolean` (`boolean`, `bool`; `bit` → `String`) | `Boolean` (`bit(1)`, `boolean`, `bool`, `tinyint(1)`; `bit(n>1)` → `BigInt`) | `Boolean` (`boolean`, `bit`) |
| `date` | `String` | `String` | `String` | `String` |
| `datetime`, `datetime2`, `smalldatetime` | `DateTime` | — | `DateTime` (`datetime`) | `DateTime` (`datetime`) |
| `timestamp`, `timestamptz`, `rowversion` | `String` (`timestamp` / `rowversion`) | `String` (all temporal types) | `DateTime` (`timestamp`) | `DateTime` (`timestamp`) |
| `datetimeoffset` | `DateTimeOffset` | — | — | — |
| `json`, `jsonb` | `JSON` (`json`) | `JSON` (`json`, `jsonb`) | `JSON` (`json`) | `JSON` (`json`) |
| `uniqueidentifier`, `uuid` | `String` | `String` | `String` | `String` |
| `varchar`, `nvarchar`, `text`, `char` | `String` | `String` | `String` | `String` |
| `binary`, `varbinary`, `bytea`, `blob` | `String` | `String` | `String` | `String` |

Binary columns (`binary`, `varbinary`, `bytea`, `blob`) read as base64 strings on every engine and every JSON door, and a write takes the same base64. PostgreSQL also accepts its `\x` hex literal on a write. A filter or key on a binary column takes the same base64: `_eq`, `_neq`, `_in`, ranges and key lookups compare the bytes it names. A value that is not base64 is compared as text.

A NaN or infinity in a `Float` column (PostgreSQL and SQLite store them) is written as the string `"NaN"`, `"Infinity"` or `"-Infinity"` on every JSON door, because JSON has no number for it. A write takes the same strings: the `Float` input accepts them as a variable or a literal.

`BigInt` and `Decimal` are returned as decimal strings (preserving scale for `Decimal`) and accept either a JSON number or a decimal string on input. In mutation inputs, `datetime`, `datetime2`, and `datetimeoffset` on SQL Server, and `datetime` and `timestamp` on MySQL and SQLite, map to `String`; PostgreSQL maps all temporal types to `String` on both reads and writes. All other unmapped database types default to `String`.

Columns that are `NOT NULL` in the database produce non-nullable (`!`) GraphQL output fields, unless column-level read masking (`read-requires`, or `policy-read-deny` with `deny-mode: null`) can replace the value with `null`. Database-computed and generated columns appear on output types and filters, and are excluded from mutation inputs (except a table's `concurrency-token` column, such as a SQL Server `rowversion`, which stays on `Update_<table>`).

## Generated query fields

For a table named `orders`, BifrostQL generates:

```graphql
type database {
  orders(
    limit: Int
    offset: Int
    sort: [ordersSortEnum!]
    filter: TableFilterordersInput
    _primaryKey: [String]
  ): orders_paged
}

type orders_paged {
  data: [orders]
  total: Int!
  offset: Int
  limit: Int
}
```

The sort enum contains one entry per column in both ascending and descending variants:

```graphql
enum ordersSortEnum {
  orderId_asc
  orderId_desc
  customerId_asc
  customerId_desc
  total_asc
  total_desc
}
```

Each published table also gets analytical root fields on `database`:

- `<table>Aggregate(limit, offset, filter, groupBy): [<table>_aggregate!]!` for server-side `GROUP BY` queries with `_count` and `_sum`/`_avg`/`_min`/`_max` over visible numeric columns (see [Aggregate Queries](/BifrostQL/guides/aggregate-queries/)).
- `<table>Pivot(rowKeys, pivotColumn, valueColumn, aggregate, filter): JSON!` for server-side cross-tabulation (see [Pivot](/BifrostQL/concepts/pivot/)).
- `<table>History(limit, offset, sort, filter): <target>_paged` on tables configured with `history` metadata using the default table writer (see [Change History](/BifrostQL/guides/change-history/)). History target tables are withheld from root query, aggregate, pivot, mutation, and relationship fields.

Foreign keys (plus name-based matches and `many-to-many` and polymorphic metadata) generate single-object parent fields and paged child or many-to-many collection fields on each table's GraphQL type, as well as single-link fields on `TableFilter<table>Input`. See [Automatic Table Joins](/BifrostQL/guides/joins/).

Every schema also exposes utility root fields on `database`: `_dbSchema(graphQlName: String): [dbTableSchema!]!` (see [_dbSchema Reference](/BifrostQL/reference/db-schema/)), `_grants: [String!]!`, `_policyGrants: [String!]!`, `_maxQueryRows: Int!`, and `_canCreate(table: String!, values: JSON): Boolean!` (see [Ask before a create](/BifrostQL/guides/authorization/#ask-before-a-create)). Optional root fields appear when enabled by metadata or host registration: `_rawQuery` (`raw-sql`), `_table` (`generic-table`), file-storage fields, `deferredReviewQueue`, and registered server operations listed in `:root { operations: ... }`.

All four dialect schema readers introspect both base tables and views. Views expose the same query, aggregate, and pivot fields as base tables; restrict writes on views with `policy-actions: read` or hide them with `visibility: hidden`.

## Generated mutation fields

For every published table that is not a history target, BifrostQL generates one mutation field on `databaseInput` and one batch field:

```graphql
type databaseInput {
  orders(
    insert: Insert_orders
    update: Update_orders
    upsert: Upsert_orders
    delete: Delete_orders
    sync: orders_sync_insert
    save: orders_save
    delta: orders_delta
    _primaryKey: [String]
  ): Int

  orders_batch(actions: [batch_orders!]!): Int
}
```

Tables with `filtered-update: enabled` also receive an `updateWhere: <table>_update_where` argument. To limit which write forms appear in the schema, set `:root { mutation-forms: ... }` to a comma-separated subset of `insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, `_primaryKey`, and `batch`; any unlisted form and its input types are omitted from the schema.

`Insert_<table>` excludes identity and computed columns and requires only `NOT NULL` columns that have no database default (and are not server-populated or tenant-pinned). `Update_<table>` and `Delete_<table>` require the table's primary-key columns and leave all other columns optional. `Upsert_<table>` makes identity columns optional, keeps non-identity primary keys required when non-nullable, and follows the insert rule for other columns.

The mutation field's return scalar tracks the table's primary-key type: `Int` (for `Int`, `Short`, or `Byte` single-column keys, composite keys, or tables without a primary key), `BigInt`, `Decimal`, `Float`, or `String` (for `String`, `uuid`/`uniqueidentifier`, and other scalar keys). `<table>_batch` always returns `Int` (the affected row count).

Tables without a primary key still receive a mutation field: `insert` works normally, `delete` filters by the columns supplied in the input, `update` returns `0` without modifying rows, and passing `_primaryKey` returns an error. See [Mutations](/BifrostQL/guides/mutations/) for usage details.

## Metadata overrides

You can control schema generation with metadata rules in your configuration:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.sys* { visibility: hidden; }",
      "dbo.*.__* { visibility: hidden; }",
      "dbo.*.password_hash { visibility: hidden; }"
    ]
  }
}
```

Hidden tables and columns are excluded from the generated schema entirely. See [Configuration](/BifrostQL/reference/configuration/) for the full metadata rule syntax.

## Schema caching

The schema is built once per endpoint path and cached in memory. The first registered endpoint's schema is built at host startup, because the CDC outbox dispatcher, deferred-outbox release and retention purge background loops read it; every other endpoint path builds its schema on its first request. A failed or canceled load is not cached, so the next request retries. BifrostQL does not watch the database for changes. After a migration, reload the schema as described below, or restart the host.

## Reloading the schema

A reload reads the schema again and builds the new model, its metadata, the profiles in use, the GraphQL schema and the `_dbSchema` answer off to the side. BifrostQL swaps them in only when every step succeeds:

- Requests already running finish on the model they started with. No request sees half of a reload. A protocol-adapter read (pgwire, RESP, LDAP, OData, MCP, gRPC and the rest) that resolved the model just before the swap but reached the database just after is refused with a retryable error, "The schema was reloaded while this request ran; send the request again.", rather than run its old table under the new model. The refusal carries the code `SCHEMA_RELOADED`, and each adapter reports it in its own error form: OData answers 503 with code `SchemaReloaded`, that text and `Retry-After: 1`, RESP answers `-TRYAGAIN`, pgwire answers SQLSTATE `40001`, LDAP answers `busy`, gRPC answers `UNAVAILABLE`, MCP answers the tool error `schema_reloaded`; the other adapters answer with their generic error, which does not say the request can be retried. Sending the request again runs it on the new model. Writes name their table and resolve it and the model together, so they always run on one model.
- Every front door uses the new model from its next request, including open sessions: the next GraphQL request or binary WebSocket message, the next pgwire statement, RESP command, LDAP search or MCP tool call.
- A reload that fails keeps the old model. The host keeps serving it, logs the cause as a server error, and reports the failure to whoever asked for the reload.
- Every profile that has served a request is rebuilt against the new schema before the swap. If the migration breaks one (its metadata names a dropped column, say), the reload fails and nothing changes.
- Declarative MCP tools (`AddBifrostMcpTools`) are checked against the new model before the swap, with the same checks host start runs. If the migration breaks a tool, the reload fails and nothing changes. See [Validation stages](/BifrostQL/reference/mcp-declarative-tools/#validation-stages).
- A schema read that collides with DDL still running can fail; on SQL Server it can be chosen as a deadlock victim. That is a failed reload: it is not retried, and the old model stays. Reload again once the migration has finished.

### Triggers

There are three ways to ask for a reload.

**HTTP.** Mount the trigger after `UseBifrostQL()` (the BifrostQL host mounts it unless `BifrostQL:SchemaReload:Enabled` is `false`):

```csharp
app.UseBifrostQL();
app.UseBifrostSchemaReload();   // POST /_schema-reload
```

Only a signed-in caller holding the model's `policy-admin-role` can use it. A model that names no admin role admits nobody. The request must be a `POST` with `Content-Type: application/json` (the body is ignored), so a browser cannot send it from another site without a CORS preflight. A migration step can call it with a service account token:

```bash
curl -X POST https://api.example.com/_schema-reload \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{}'
```

| Answer | Meaning |
|---|---|
| `200 {"status":"reloaded","endpoint":"/graphql","schemaHash":"…","changed":true}` | The new model is being served. |
| `503 {"status":"failed","endpoint":"/graphql","schemaHash":"…","error":"…"}` | The reload failed; `schemaHash` is the model still being served. |
| `409 {"status":"superseded","endpoint":"/graphql","schemaHash":"…","error":"…"}` | A schema reset (`ResetSchema`) landed after the reload was requested (while it ran, or while it waited behind another reload), so nothing it read was swapped in. The next request loads the schema under the reset's settings. Not a server fault: it is logged at Information. `IBifrostSchemaReloader` reports it as `SchemaReloadResult.Superseded`. |
| `401` | No signed-in caller. |
| `403` | The caller does not hold the admin role, or presented a credential the deployment cannot accept (an unmapped OIDC issuer, say; the same refusal every HTTP mount gives). |
| `405` / `415` | Not a `POST`, or not `application/json`. |

`schemaHash` is a fingerprint of the tables, columns and metadata (model, table and column). Hosts that read the same schema and metadata report the same hash, so after a deploy you can check that every instance has the migration, including a change made only to metadata in an `IMetadataSource`. With several endpoints, mount the trigger once per endpoint, each at its own `Path` with `GraphQlEndpoint` naming the endpoint.

**PostgreSQL `NOTIFY`.** Name a channel on `:root`:

```json
":root { schema-reload-channel: bifrost_schema }"
```

Each host then listens on `bifrost_schema` over a connection of its own (application name `bifrostql-schema-listener`), and a migration ends with:

```sql
NOTIFY bifrost_schema;
```

Every instance reloads, however many are running. The channel name is lowercase letters, digits and underscores, so the unquoted name in `NOTIFY` matches it. A host starts listening once its model has loaded, so a `NOTIFY` sent between the load and the `LISTEN` reaches nobody; each time the `LISTEN` is in place, the first time included, the host reloads once to catch up. If the listening connection drops, the host reconnects with backoff (1 second, doubling up to a minute) and catches up the same way when it is back, because a `NOTIFY` sent while it was away is lost. These catch-up reloads coalesce with every other reload request, as described below. Model load refuses the key on SQL Server, MySQL and SQLite.

**Host code.** A host that runs its own migrations can call the reloader directly:

```csharp
var reloader = app.Services.GetRequiredService<IBifrostSchemaReloader>();
var result = await reloader.ReloadAsync();          // or ReloadAsync("/sales") with several endpoints
if (!result.Succeeded)
    logger.LogWarning("Schema reload failed: {Error}", result.Error);
```

### Bursts

Reload requests for one endpoint coalesce. At most one reload runs, with at most one more queued behind it. A request that arrives while a reload runs gets the queued reload's outcome, which reads the schema after the request was made. Reload starts are at least `BifrostSchemaReloadOptions.MinInterval` apart (2 seconds by default), so a storm of notifications costs one reload every interval. Register your own `BifrostSchemaReloadOptions` singleton before `AddBifrostQL` to change it or the listener's reconnect timing.

### Sessions with prepared statements

A pgwire prepared statement keeps its SQL text, not a plan. Each execution is translated against the model current at that moment, so it picks up the new model. A statement that names a dropped column fails when it executes, with `42703 column "…" does not exist`, as PostgreSQL itself answers. Re-prepare it after the migration.

### What a reload does not change

- Host configuration (`appsettings.json`, profile definitions, options) is read once at startup. A reload re-reads metadata from `IMetadataSource` sources, such as a metadata table, but not from configuration.
- The gRPC contract (its methods and message fields) is fixed when the host maps the gRPC routes, because clients compile against it. After a reload, gRPC reads run on the reloaded model's table: its policy, tenant and soft-delete metadata apply from the next call, a table the reload removed answers like a method that does not exist, and a dropped column is left out of each row. Writes run on the reloaded table too: a reload that removes `grpc-write: enabled` (or the table) closes its Insert, Update and Delete methods from the next call, with the same `UNIMPLEMENTED` answer. A reload cannot open write methods that were not mapped at startup. New tables and columns appear on gRPC after a restart.
- The app-metadata overlay (`/_app-metadata`) is loaded from its own source and is not reloaded.
- `BifrostSetupOptions.ResetSchema(IServiceProvider)` still exists for a host that switches connection strings. It drops the cached model so the next request loads one from scratch; a reload that was running or waiting when it was called discards its result (or never starts) and reports `Superseded` (`409 superseded` on the HTTP trigger).

## Naming conventions

Table and column names are sanitized to valid GraphQL identifiers while preserving their word structure:

- The first character is lowercased (`Orders` → `orders`, `UserId` → `userId`).
- Spaces and hyphens become underscores (`unit-price` → `unit_price`). ASCII letters, digits, and underscores are kept as-is; any other character is encoded as `_{hex}`.
- A name starting with a digit gets a leading `_`, and any name starting with `_` is prefixed with `tbl` for tables or `col` for columns (for example, column `_internal` becomes `col_internal` and table `2024_sales` becomes `tbl_2024_sales`).
- If two columns in the same table sanitize to the same GraphQL name, later columns get numeric suffixes (`_1`, `_2`, ...).

By default, tables keep bare names. If two schemas define tables with the same GraphQL name, the first keeps the bare name and subsequent collisions are prefixed as `{schema}_{name}` (with `_2`, `_3`, ... if that also collides).

To prefix all tables outside a default schema consistently, set `schema-prefix`, `schema-prefix-default`, and `schema-prefix-format` on `:root`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { schema-prefix: enabled; schema-prefix-default: public; schema-prefix-format: underscore; }"
    ]
  }
}
```

`schema-prefix` turns on only for `enabled` (off when absent). `schema-prefix-default` defaults to `dbo`. `schema-prefix-format` accepts `underscore` (default, e.g. `sales_orders`) or `camelcase` (e.g. `salesOrders`).

## Related

- [GraphQL API Contract](/BifrostQL/reference/graphql-api/)
- [Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/)
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)
- [SQL Dialects](/BifrostQL/reference/dialects/)
- [Mutations](/BifrostQL/guides/mutations/)
- [Automatic Table Joins](/BifrostQL/guides/joins/)
