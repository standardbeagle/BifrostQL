---
title: "GraphQL Schema Generation and Reloading"
description: "How BifrostQL generates GraphQL types, queries, and mutations from SQL Server, PostgreSQL, MySQL, or SQLite, and reloads migrations on demand."
---

Suppose your shop's delivery page needs customer phone numbers, so you add a `phone` column to `customers` in SQL Server. BifrostQL builds your GraphQL queries, filters, and mutations directly from your SQL Server, PostgreSQL, MySQL, or SQLite schema and caches them in memory, so that new column won't show up on its own. Nothing watches the database for migrations: when a migration lands, you ask BifrostQL to reload and pick up the change without restarting the server.

To inspect a database without setting up an ASP.NET Core project, use the `bifrost` CLI in [Quickstart](/BifrostQL/getting-started/#cli-tool); `bifrost serve` has no reload endpoint, so you restart it after a migration.

## Add a column without restarting

This walkthrough uses the `shop` database on SQL Server from [Quickstart](/BifrostQL/getting-started/), where `customers` holds Ada Park (`id: 1`), Ben Ortiz (`id: 2`), and Chloe Webb (`id: 3`).

Reloading over HTTP requires three things on your host:

- **Sign-in configured**: Your host needs authentication enabled ([Authentication](/BifrostQL/guides/authentication/)). If `BifrostQL:DisableAuth` is `true`, `/_schema-reload` always answers `401`, even when an administrator role is set.
- **An administrator role**: Your `BifrostQL:Metadata` configuration needs a `:root` (schema-wide) admin role, such as `:root { policy-admin-role: admin }`. Without an admin role, `/_schema-reload` admits nobody.
- **The `/_schema-reload` endpoint mounted**: `src/BifrostQL.Host` mounts it by default unless `BifrostQL:SchemaReload:Enabled` is `false`. In a host of your own (including a project created with `dotnet new bifrost`), mount it as shown in [HTTP (`POST /_schema-reload`)](#http-post-_schema-reload). The desktop UI has no reload endpoint either, so restart it to pick up migrations.

:::caution
Any new column becomes visible to every caller who can read the table unless a metadata rule hides it (see [Hiding tables and columns](#hiding-tables-and-columns)). If the column is sensitive, add the rule that hides it first and restart the host, because rules are read at startup.
:::

1. Add the nullable `phone` column in SQL Server:

```sql
ALTER TABLE customers ADD phone NVARCHAR(30) NULL;
```

2. The API has already answered a query, so it holds the old schema. Ask it for `phone` before reloading:

```graphql
{ customers(limit: 1) { data { id name phone } } }
```

The API answers HTTP `200` with the GraphQL validation error `"Cannot query field 'phone' on type 'customers'."` (code `FIELDS_ON_CORRECT_TYPE`). There's no timer, so it stays that way until you reload.

3. Trigger a reload with an administrator's bearer token:

```bash
curl -X POST https://api.example.com/_schema-reload \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{}'
```

The host rebuilds the schema off to the side, swaps it in, and answers `200`:

```json
{
  "status": "reloaded",
  "endpoint": "/graphql",
  "schemaHash": "5d66619b7acec0a0",
  "changed": true
}
```

A second call with no further schema changes returns the same `schemaHash` with `"changed": false`. If the request returns an error status instead, check [Reload endpoint responses](#reload-endpoint-responses).

4. Query `phone` again:

```graphql
{ customers(limit: 3, sort: [id_asc]) { data { id name phone } } }
```

`phone` now appears on `customers` and returns `null` for Ada Park, Ben Ortiz, and Chloe Webb.

5. Write Ada Park's phone number with an update mutation:

```graphql
mutation { customers(update: { id: 1, phone: "555-0101" }) }
```

When a table has a single integer primary key, mutations return the affected row's key, so this returns `{"data":{"customers":1}}`.

6. Filter for customers who have a phone number:

```graphql
{ customers(filter: { phone: { _null: false } }) { data { id name phone } } }
```

Only Ada Park comes back:

```json
{
  "data": {
    "customers": {
      "data": [
        {
          "id": 1,
          "name": "Ada Park",
          "phone": "555-0101"
        }
      ]
    }
  }
}
```

That same reload updates the rest of the GraphQL operations on `customers`:

- `insert` and `upsert` accept `phone`, so `mutation { customers(insert: { name: "Dee Fox", email: "dee@example.com", phone: "555-0199" }) }` returns `{"data":{"customers":4}}`.
- Filters like `{ phone: { _contains: "555" } }`, sorting (`sort: [phone_desc]`), grouping (`customersAggregate(groupBy: [phone])`), nested reads (`orders { data { customers { phone } } }`), and `_dbSchema` all include `phone`.

### Other schema changes

- Adding a `NOT NULL` column with a database default (`ALTER TABLE products ADD sku NVARCHAR(20) NOT NULL DEFAULT 'none';`) keeps `sku` optional on `Insert_products`, so an insert that omits `sku` stores `'none'`.
- Creating a new table with a foreign key (such as `returns` referencing `orders`) adds both the new root field and the nested `orders { data { returns { data { reason } } } }` field after a reload.
- Dropping a column before a reload lets queries on other columns keep answering, while selecting the dropped column returns `DATABASE_ERROR` (`"A database error occurred while processing the request."`) until you reload.

## How schema generation and caching work

BifrostQL builds the GraphQL schema (the API's typed contract of fields, filters, and inputs) directly from your database catalog. One host can serve several databases or views of them, each at its own endpoint path (such as `/graphql`). When an endpoint path loads its schema, BifrostQL runs six steps:

1. BifrostQL connects to your database through the configured dialect (the engine-specific SQL and type mapper for SQL Server, PostgreSQL, MySQL, or SQLite).
2. The dialect reader inspects tables, views, columns, primary keys, indexes, and foreign keys.
3. The loader applies metadata rules (CSS-like rules in `BifrostQL:Metadata`) to hide tables or columns, enable modules, and adjust behavior.
4. The type mapper converts SQL column types into GraphQL scalar types.
5. The schema builder generates paged query, aggregate, and pivot root fields, relationship fields, mutation and batch fields, and filter, sort, and input types.
6. The host caches the finished schema in memory per endpoint path.

BifrostQL builds the schema once per endpoint path and keeps it cached until you [reload the schema](#reloading-the-schema) or restart the host.

## Reloading the schema

When a reload runs, BifrostQL reads the database catalog again and builds the new schema off to the side, including any active profiles (named schema views with their own metadata rules) and the `_dbSchema` payload. It swaps the new schema in atomically only if every check passes. If a check fails, BifrostQL logs the cause and keeps serving the old schema.

For example, suppose `dbo.orders` has the rule `search: region` and you rename the `region` column. `/_schema-reload` answers `503`, queries touching `region` return `DATABASE_ERROR`, and the server log records `dbo.orders [search]: 'region' - 'search' on 'dbo.orders' names column 'region' which does not exist on the table`. Because the rule lives in `appsettings.json`, which is read at startup, the way out is to correct the rule and restart the host (or rename the column back and reload). If you also configure Model Context Protocol tools for AI clients, see [Validation stages](/BifrostQL/reference/mcp-declarative-tools/#validation-stages).

Reload requests arriving at the same time for one endpoint are combined so bursts don't overload your database. At most one reload runs at a time with at most one queued behind it, and callers arriving during a run receive the queued reload's outcome. Reload starts are spaced at least `BifrostSchemaReloadOptions.MinInterval` apart (2 seconds by default).

Calling `ResetSchema` (for hosts that switch connection strings at runtime) drops the cached schema so the next request loads fresh, and supersedes any reload that's running or queued (`409` on HTTP).

### Requests running during a reload

A GraphQL request already running finishes on the schema it started with, so it never sees half of a reload. That isn't a promise of success: a migration may have already dropped a column that the old schema still queries.

By contrast, a read through another protocol that starts on the old schema and reaches the database after a swap is refused with `"The schema was reloaded while this request ran; send the request again."` Each protocol reports a retryable error for its client:

| Protocol and client | Retryable response |
|---|---|
| OData (HTTP feeds for BI tools and spreadsheets) | HTTP `503`, code `SchemaReloaded` |
| RESP (Redis clients such as `redis-cli`) | `TRYAGAIN` |
| pgwire (PostgreSQL wire-protocol clients such as `psql`) | SQLSTATE `40001` |
| LDAP (directory clients such as `ldapsearch`) | `busy` |
| gRPC (gRPC clients) | `UNAVAILABLE` |
| MCP (Model Context Protocol tools for AI clients) | Tool error `schema_reloaded` |

### Reload triggers

You can trigger a reload over HTTP, through PostgreSQL `NOTIFY`, or from your own C# host code.

#### HTTP (`POST /_schema-reload`)

In your own ASP.NET Core host, mount the reload endpoint right after `UseBifrostQL()`:

```csharp
app.UseBifrostQL();
app.UseBifrostSchemaReload();   // POST /_schema-reload
```

Send `POST` with `Content-Type: application/json`; the host ignores the request body. Each `200` and `503` response includes `schemaHash`, a fingerprint of the loaded schema.

#### Reload endpoint responses

`POST /_schema-reload` returns one of these HTTP statuses:

| Status and body | What happened |
|---|---|
| `200` `{"status":"reloaded","endpoint":"/graphql","schemaHash":"…","changed":true}` | The host loaded the new schema and is serving it. `changed` is `false` when the schema matches the previous `schemaHash`. |
| `503` `{"status":"failed","endpoint":"/graphql","schemaHash":"…","error":"The schema reload failed; the previous schema is still being served."}` | The reload failed and the host is still serving the schema identified by `schemaHash`. A common cause is a metadata rule naming a missing column; check the server log for the cause. |
| `409` `{"status":"superseded",…}` | `ResetSchema` ran while this reload was running or queued, so the reload discarded its result and the next request loads under the reset settings. |
| `401` (empty body, or `{"error":"Authentication is required."}`) | The request has no signed-in caller (empty body), or `DisableAuth: true` disabled authentication (JSON body). |
| `403` `{"error":"Reloading the schema needs the administrator role."}` | The signed-in caller doesn't hold the `policy-admin-role` named in metadata, or the metadata names no admin role. |
| `404` | The reload endpoint isn't mounted because `BifrostQL:SchemaReload:Enabled` is `false` or `UseBifrostSchemaReload()` wasn't called. |
| `405` `{"error":"Use POST."}` | The request used an HTTP method other than `POST`. |
| `415` `{"error":"Send the request with Content-Type: application/json."}` | The request didn't send `Content-Type: application/json`. |

#### PostgreSQL `NOTIFY`

On PostgreSQL, you can trigger a reload from the migration itself. Set `schema-reload-channel` on `:root` in `appsettings.json`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { schema-reload-channel: bifrost_schema }"
    ]
  }
}
```

Then end your migration with:

```sql
NOTIFY bifrost_schema;
```

Every BifrostQL host listening on that channel reloads its schema without an HTTP call; without that key, `NOTIFY` does nothing. Every database engine other than PostgreSQL refuses `schema-reload-channel` when loading the schema with `:root [schema-reload-channel]: this database has no notification channels; schema-reload-channel needs PostgreSQL`.

#### Host code (`IBifrostSchemaReloader`)

Your ASP.NET Core host registers `IBifrostSchemaReloader` with BifrostQL. If the host runs its own migrations, your method can take `IBifrostSchemaReloader` from dependency injection and trigger the reload in process:

```csharp
public async Task ReloadAfterMigrationAsync(
    IBifrostSchemaReloader reloader,
    ILogger<MigrationService> logger)
{
    var result = await reloader.ReloadAsync(); // or ReloadAsync("/graphql") for a named endpoint
    if (!result.Succeeded)
        logger.LogWarning("Schema reload failed: {Error}", result.Error);
}
```

`ReloadAsync` returns a result with `Succeeded`, `Error`, `Changed`, and `SchemaHash`.

### What a reload doesn't change

Some host settings stay fixed for the lifetime of the process:

- BifrostQL reads `appsettings.json`, profile definitions, and host options once at startup, so changes to those settings need a restart.
- gRPC locks its service contract at startup, so new tables or columns appear on gRPC only after a restart.
- The `/_app-metadata` presentation overlay loads from its own source and isn't refreshed by a schema reload.

## Generated query and mutation fields

For every published table and view, BifrostQL generates query, analytical, and mutation fields on the root types `database` (queries) and `databaseInput` (mutations), and relationship fields on the table types.

### Query, analytical, and utility fields

For `orders` in `shop`, BifrostQL generates a paged query field on `database` and a matching `_paged` wrapper type:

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

`_primaryKey` takes the key's values as strings, in key order, and picks that one row.

Each table's sort enum includes ascending and descending entries for every column, plus relationship sorts such as `orders__exists_asc` on `customersSortEnum` and `customers__name_asc` on `ordersSortEnum`. Here's an excerpt of `customersSortEnum` after adding `phone`:

```graphql
enum customersSortEnum {
  id_asc
  id_desc
  name_asc
  name_desc
  email_asc
  email_desc
  phone_asc
  phone_desc
  orders__exists_asc
  # ...other relationship sorts
}
```

Each published table also gets analytical root fields on `database`:

- `<table>Aggregate(limit, offset, filter, groupBy, orderBy): [<table>_aggregate!]!` runs server-side `GROUP BY` queries with `_count`, `_sum`, `_avg`, `_min`, and `_max` over visible numeric columns (see [Aggregate Queries](/BifrostQL/guides/aggregate-queries/)).
- `<table>Pivot(rowKeys, pivotColumn, valueColumn, aggregate, filter): JSON!` runs server-side cross-tabulation (see [Pivot](/BifrostQL/concepts/pivot/)).

Tables configured with audit rules also expose change-history queries (see [Change History](/BifrostQL/guides/change-history/)). Relationships from foreign keys, name matches, `many-to-many` rules, and polymorphic metadata add parent fields, paged child collections, and single-link filter fields on each table type (see [Automatic Table Joins](/BifrostQL/guides/joins/)).

Every schema exposes five utility root fields on `database`:

- `_dbSchema(graphQlName: String): [dbTableSchema!]!` returns schema metadata for your tables (see [_dbSchema Reference](/BifrostQL/reference/db-schema/)).
- `_grants: [String!]!` and `_policyGrants: [String!]!` return the current caller's active grants.
- `_maxQueryRows: Int!` returns the configured row ceiling (`10000` by default).
- `_canCreate(table: String!, values: JSON): Boolean!` checks whether the caller can insert a row before submitting it (see [Ask before a create](/BifrostQL/guides/authorization/#ask-before-a-create)).

BifrostQL reads both base tables and views, and views get query, aggregate, pivot, and mutation fields just like base tables. If a view shouldn't accept writes, hide it with `visibility: hidden` or restrict write access in [Authorization](/BifrostQL/guides/authorization/).

### Mutation fields

For every published table, BifrostQL generates one mutation field and one batch field on `databaseInput`:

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

`sync`, `save`, and `delta` handle nested graph writes and delta updates across related tables (see [Mutations](/BifrostQL/guides/mutations/)). To expose only a subset of write forms, list the ones you want in `:root { mutation-forms: insert,update }`; BifrostQL leaves out the forms you don't list from the schema.

Each mutation input type follows your column constraints:

- `Insert_<table>` leaves out identity, computed, and `rowversion` columns, and requires only `NOT NULL` columns that have no database default.
- `Update_<table>` requires the table's primary-key columns and leaves every other column optional; for `Delete_<table>`, you pass the key.
- `Upsert_<table>` makes identity columns optional, keeps non-identity primary keys required when non-nullable, and follows the `Insert_<table>` rule for other columns.

The mutation field's return scalar matches the table's primary-key type: `Int` for integer keys or tables without a primary key, `BigInt` for `BigInt` keys, and `String` for `uuid` or `uniqueidentifier` keys.

Tables without a primary key still get a mutation field: `update` returns `0` without changing any rows, and passing `_primaryKey` returns an error such as `"Table 'nokey' has no primary key columns."`

## Controlling visibility and naming

### Hiding tables and columns

Metadata rules in `BifrostQL:Metadata` exclude internal tables and sensitive columns before BifrostQL builds the GraphQL schema:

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

BifrostQL leaves hidden tables and columns out of the generated schema altogether. See [Configuration](/BifrostQL/reference/configuration/) for the full metadata rule syntax.

### Identifier sanitization and schema prefixes

BifrostQL converts SQL table and column names into valid GraphQL identifiers with four rules:

- The first letter becomes lowercase, so `Orders` becomes `orders` and `UserId` becomes `userId`.
- Spaces and hyphens turn into underscores (`unit-price` becomes `unit_price`), and punctuation or non-ASCII characters are encoded as `_{hex}` (`Total$` becomes `total_24`).
- Names starting with `_` or a digit get a prefix so they're valid GraphQL identifiers: `_hidden` becomes `tbl_hidden`, `2024_sales` becomes `tbl_2024_sales`, and a column named `_internal` becomes `col_internal`.
- When two columns in the same table collide after sanitization, the second gets a numeric suffix, so `a b` and `a_b` become `a_b` and `a_b_1`.

By default, tables keep bare names without their database schema. When two schemas define tables with the same GraphQL name, the first keeps the bare name and later collisions get prefixed as `{schema}_{name}` (such as `sales_users`).

To prefix tables outside your default schema consistently, enable `schema-prefix` on `:root`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { schema-prefix: enabled; schema-prefix-format: camelcase; }"
    ]
  }
}
```

`schema-prefix-format` accepts `underscore` (producing `sales_users`) or `camelcase` (producing `salesUsers`). See [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) for `schema-prefix-default` and all naming keys.

## SQL to GraphQL type mapping

Each SQL dialect defines its own type mapper. The main types on SQL Server, PostgreSQL, and MySQL were checked against live databases; the other names and the SQLite column come from the dialects' code.

| SQL Type | SQL Server | PostgreSQL | MySQL | SQLite |
|----------|------------|------------|-------|--------|
| `int`, `integer`, `int4`, `serial`, `mediumint` | `Int` | `Int` | `Int` (also `smallint unsigned`, `mediumint unsigned`) | `Int` |
| `smallint`, `int2`, `smallserial` | `Short` | `Short` | `Short` | `Short` |
| `tinyint` | `Byte` | N/A | `Short`; `Byte` (`tinyint unsigned`); `Boolean` (`tinyint(1)`) | `Byte` |
| `bigint`, `int8`, `bigserial` | `BigInt` | `BigInt` | `BigInt` (also `int unsigned`, `bigint unsigned`) | `BigInt` |
| `decimal`, `numeric` | `Decimal` | `Decimal` | `Decimal` | `Decimal` |
| `money`, `smallmoney` | `Decimal` | `String` | N/A | N/A |
| `float`, `real`, `double` (`float4`, `float8`, `double precision`) | `Float` | `Float` | `Float` | `Float` |
| `bit`, `boolean`, `bool` | `Boolean` | `Boolean`; `bit` maps to `String` | `Boolean` (also `bit(1)`, `tinyint(1)`); `bit(n>1)` maps to `BigInt` | `Boolean` |
| `date` | `String` | `String` | `String` | `String` |
| `time` | `String` | `String` | not tested | not tested |
| `datetime`, `datetime2`, `smalldatetime` | `DateTime` | N/A | `DateTime` | `DateTime` |
| `timestamp`, `timestamptz`, `rowversion` | `String` | `String` (all temporal types) | `DateTime` | `DateTime` |
| `datetimeoffset` | `DateTimeOffset` | N/A | N/A | N/A |
| `json`, `jsonb` | `JSON` | `JSON` | `JSON` | `JSON` |
| `xml` | `String` | `String` | N/A | N/A |
| `uniqueidentifier`, `uuid` | `String` | `String` | `String` | `String` |
| `varchar`, `nvarchar`, `text`, `char` | `String` | `String` | `String` | `String` |
| `binary`, `varbinary`, `bytea`, `blob` | `String` | `String` | `String` | `String` |

Any unmapped database type defaults to `String`.

A few type representation details affect how clients read and send values:

- Binary columns (`binary`, `varbinary`, `bytea`, `blob`) return base64 strings such as `"aGVsbG8="`.
- PostgreSQL `Float` `NaN` values return as the string `"NaN"`.
- `BigInt` (`"9007199254740993"`) and `Decimal` (`"12.50"`) return as decimal strings so JSON clients don't lose precision or scale.
- On mutation inputs, SQL Server maps `datetime`, `datetime2`, and `datetimeoffset` to `String` (leaving `smalldatetime` as `DateTime`), and MySQL maps `datetime` and `timestamp` to `String`. PostgreSQL maps all temporal types to `String` on both reads and writes.
- `NOT NULL` database columns generate non-nullable (`!`) output fields.

## Related

- [GraphQL API Contract](/BifrostQL/reference/graphql-api/): go here when you need the exact shape of generated queries, filters, and mutations.
- [Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/): read a complete generated SDL from a sample database.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): look up any `:root`, table, or column key that changes schema generation.
- [SQL Dialects](/BifrostQL/reference/dialects/): compare engine-specific SQL generation, features, and limits.
- [Mutations](/BifrostQL/guides/mutations/): see examples of `insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, and batches.
- [Automatic Table Joins](/BifrostQL/guides/joins/): see how foreign keys, name matches, and join tables turn into nested fields.
