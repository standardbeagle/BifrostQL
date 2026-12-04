---
title: "GraphQL Enums from SQL Lookup Tables"
description: "Turn a SQL lookup table into a GraphQL enum with one metadata rule. Referencing columns become typed, filterable and writable by enum name."
---

A lookup table — a small table whose rows are a fixed set of allowed values (`status`, `priority`, `category`) — can be surfaced as a real GraphQL enum instead of a free-form string. Mark the table with `enum:` metadata and BifrostQL emits a GraphQL enum type named `{Table}Values`. Every column that references that table is then typed as the enum, can be filtered by enum name, and is written by enum name on insert/update/upsert.

Enums work when the referencing column stores the value string itself (for example, `orders.status = "active"`), with no id translation. Columns that store a lookup table's integer primary key are not mapped; see [Not supported yet](#not-supported-yet).

## Configuration

| Key | Scope | Value syntax | Default | When invalid or empty |
|---|---|---|---|---|
| [`enum`](/BifrostQL/reference/metadata-keys/#enum) | Table | `true` \| `<valueColumn>` \| `<valueColumn>:<labelColumn>` | Unset | Explicit missing `<valueColumn>` fails model load; `true` with no non-PK string column, an empty value set, or a query error leaves referencing columns as plain scalars |
| [`enum-ref`](/BifrostQL/reference/metadata-keys/#enum) | Column | `[schema.]table` | Unset | Ambiguous bare name across multiple other schemas fails schema build; unknown or non-enum target leaves the column as a plain scalar |

### Mark the lookup table

```text
dbo.status { enum: true }            # auto value column (first non-PK string column)
dbo.status { enum: code }            # explicit value column
dbo.status { enum: code:display }    # value column + label column
```

- `enum: true` auto-detects the value column: the first non-primary-key string-typed column (`varchar`, `nvarchar`, `char`, `nchar`, `text`, `ntext`).
- Naming an explicit value column (`enum: code`) requires that column to exist on the table; a missing column fails model load during configuration validation.
- The optional label column in `enum: code:display` is parsed into `EnumTableConfig.LabelColumn`. It is not emitted in the generated GraphQL enum SDL and is not used during GraphQL read, filter, or write mapping.

The emitted enum type is named after the table's GraphQL name with a `Values` suffix — e.g. table `status` yields the enum type `statusValues`.

### Force a column onto an enum

When a referencing column has no foreign key (or you want to override detection), point it at the enum table explicitly:

```text
dbo.orders.status_col { enum-ref: dbo.status }
```

`enum-ref` makes `status_col` render as the `status` enum even without an FK. A qualified `schema.table` value names exactly that table. A bare `status` resolves to the `status` table in the column's own schema; when the column's schema has no such table, it resolves to the one `status` table in the database. If two other schemas both define `status`, the bare name is ambiguous and schema build fails: qualify it.

Enum tables are identified by schema and name together. `sales.status` (an enum) and `hr.status` (a plain table) can coexist: columns that reference `hr.status` stay plain scalars, and same-named enum tables in two schemas each emit their own enum type (named from each table's GraphQL name).

### Lookup enums vs. column-level `enum-values`

Column-level [`enum-values`](/BifrostQL/reference/metadata-keys/#enum) and [`enum-labels`](/BifrostQL/reference/metadata-keys/#enum) declare static comma-separated lists that BifrostQL exposes in `_dbSchema` metadata for UI clients, and server validation refuses a write of any value outside `enum-values` (`status must be one of: open, closed.`). `enum-labels` gives one label per value, in the same order; model load refuses labels without `enum-values` or with a different count. They do not emit a GraphQL `enum` type, and the column keeps its underlying scalar type in queries, filters, and mutations. Lookup-table `enum` and `enum-ref` load distinct rows from a database table at schema-build time and generate a typed GraphQL enum (`{Table}Values`) and filter input (`FilterType{Table}ValuesInput`).

## How a column becomes an enum

A column resolves to an enum table when, in priority order:

1. it carries `enum-ref` metadata naming an enum table, **or**
2. it has a foreign key whose target table is an enum table **and** whose targeted column is that enum table's resolved value column.

The enum's members are the **sanitized distinct values** of the value column, read once at schema-build time. Sanitization applies these steps in order:

1. Trim whitespace and convert to uppercase.
2. Replace spaces and hyphens (`-`) with underscores (`_`).
3. Remove all other characters outside `[A-Z0-9_]`.
4. Collapse consecutive underscores into one and trim leading and trailing underscores.
5. Prefix a leading digit with `_` (for example, `2fa` → `_2FA`).

For example, `on hold` → `ON_HOLD`, `high-priority` → `HIGH_PRIORITY`, and `tier 1!` → `TIER_1`. Values that are empty after sanitization are dropped. When two distinct database values sanitize to the same member name (for example, `on hold` and `on-hold` both produce `ON_HOLD`), the first value loaded wins and later collisions are skipped. A table whose value set sanitizes to nothing does not participate as an enum and its columns stay plain scalars. If reading a table's values fails with a database error, the table degrades to plain scalars and BifrostQL logs a warning naming the table and value column through `BifrostErrorSink`. When no logger is attached (the HTTP middleware attaches one), the warning is dropped.

## Read, filter, and write

BifrostQL translates between the stored value and the GraphQL enum name in three places:

- **Read** — the stored value maps to its enum name in the response. A stored `"active"` value returns as `ACTIVE`.
- **Filter** — `status: { _eq: ACTIVE }` translates `ACTIVE` to its stored value before the WHERE clause is built. Both scalar operands (`_eq`, `_neq`) and collection operands (`_in`, `_nin`) are translated.
- **Write** — on insert, update, and upsert the supplied enum name is written as its stored value.

This works on nested (joined) selections too — an enum column read through a relationship is mapped the same way as a top-level column.

### Worked example

Given a lookup table `dbo.status` and an `dbo.orders` table whose `status` column references `dbo.status(code)`:

```sql
CREATE TABLE dbo.status (
    code VARCHAR(32) NOT NULL PRIMARY KEY
);

INSERT INTO dbo.status (code) VALUES ('active'), ('on hold'), ('closed');

CREATE TABLE dbo.orders (
    id          INT IDENTITY(1,1) PRIMARY KEY,
    customer_id INT         NOT NULL,
    status      VARCHAR(32) NOT NULL REFERENCES dbo.status(code)
);
```

Mark the lookup table in `BifrostQL:Metadata`:

```text
dbo.status { enum: code }
```

BifrostQL emits the enum type, its filter input, and the typed column on `orders`:

```graphql
enum statusValues {
    ACTIVE
    ON_HOLD
    CLOSED
}

input FilterTypestatusValuesInput {
    _eq: statusValues
    _neq: statusValues
    _in: [statusValues]
    _nin: [statusValues]
}

type orders {
    id: Int!
    customer_id: Int!
    status: statusValues!
}
```

Filter by enum name:

```graphql
{
  orders(filter: { status: { _eq: ACTIVE } }) {
    data {
      id
      status
    }
  }
}
```

Response:

```json
{
  "data": {
    "orders": {
      "data": [
        { "id": 1, "status": "ACTIVE" }
      ]
    }
  }
}
```

Write by enum name:

```graphql
mutation {
  orders(insert: { customer_id: 42, status: ON_HOLD })
}
```

BifrostQL translates `ON_HOLD` to `"on hold"` for the `INSERT` and returns the generated key:

```json
{
  "data": {
    "orders": 2
  }
}
```

## FK navigation is suppressed

When a column becomes an enum *via its foreign key*, the column already carries the value, so the redundant single-link navigation field of the same name is **not** emitted. This avoids a field collision between the enum column and its parent navigation; the enum scalar is the single surface for that relationship.

## Drift behavior

Enum membership is captured at schema-build time. It does not refresh on its own. If a stored value is not a declared member — for example a value inserted into the lookup table after the schema was built, or a value that does not sanitize to a valid name — then:

- **On read**, that field resolves to `null` and BifrostQL logs a warning (`Enum drift: value '<value>' on <schema>.<table>.<field> is not a declared enum member; returning null.`). For a nullable column the rest of the row is unaffected. A `NOT NULL` column is typed non-null (for example `status: statusValues!`), so the null fails GraphQL's non-null check: the response carries an error and that row comes back as `null` in `data`.
- **On filter or write**, GraphQL validation rejects undeclared enum names because the field and filter input are typed as the generated enum. On write paths that send a string value directly into the mutation pipeline, an unrecognized enum name fails with `'<name>' is not a valid <field> value.`.

To pick up lookup-table data changes, restart the host or call `BifrostSetupOptions.ResetSchema(services)` in host code, which clears `PathCache<Inputs>` so the next request rebuilds the schema and reloads enum values (see [Schema caching](/BifrostQL/concepts/schema-generation/#schema-caching)).

## Security and scope

Enum membership is built **per connection** and shared across all requests served by that schema. Because the enum type is baked into the shared schema, membership **cannot be tenant-scoped** — every tenant sees the same enum members.

If the lookup table declares a `soft-delete` column, soft-deleted rows are excluded from enum membership (`WHERE <soft-delete-column> IS NULL`), because soft-delete is a context-free predicate.

Row-level tenant filtering still applies to data queries through the normal filter pipeline, leaving enum membership global. Do not rely on enum membership to hide tenant-specific values.

## Not supported yet

**FK-by-id enums.** A referencing column that stores the lookup table's primary-key integer (rather than the value string) is not mapped to an enum today. Only columns that store the value string itself — where the FK targets the enum table's value column — are mapped.

## Related

- [Metadata Key Reference: Enum](/BifrostQL/reference/metadata-keys/#enum)
- [Schema Generation](/BifrostQL/concepts/schema-generation/)
- [Queries and Filtering](/BifrostQL/guides/queries/)
- [Mutations](/BifrostQL/guides/mutations/)
- [Modules (Soft-Delete and Tenant Isolation)](/BifrostQL/guides/modules/)
