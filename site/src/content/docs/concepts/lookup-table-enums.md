---
title: "GraphQL Enums from SQL Lookup Tables"
description: "Turn a SQL lookup table into a GraphQL enum in BifrostQL so referencing columns are typed, filterable, and writable by enum name."
---

In the [Quickstart](/BifrostQL/getting-started/) shop database, `orders.status` is free text, so callers have to guess valid values. Mark a SQL lookup table with `enum` metadata, and BifrostQL turns its rows into a GraphQL enum for table reads, filters, and writes. This works for columns that store the value string itself; a column that stores the lookup table's integer id isn't supported. If you only need to validate writes against a static list without a lookup table, use [`enum-values`](/BifrostQL/reference/metadata-keys/#enum) instead.

## Try it on the shop database

Create a `statuses` lookup table in the `shop` database and point `orders.status` at it. Every status already stored in `orders` has to exist in `statuses` before `ALTER TABLE` will succeed; if you'd rather skip the foreign key, map the column with [`enum-ref`](#how-columns-map) instead.

```sql
CREATE TABLE statuses (
    code NVARCHAR(20) NOT NULL PRIMARY KEY
);

INSERT INTO statuses (code)
VALUES ('open'), ('shipped'), ('on hold'), ('2nd try');

ALTER TABLE orders ADD CONSTRAINT fk_status FOREIGN KEY (status) REFERENCES statuses(code);
```

Add `dbo.statuses` to `BifrostQL:Metadata` in `appsettings.json`, then restart the host or [reload the schema](/BifrostQL/concepts/schema-generation/#reloading-the-schema):

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.statuses { enum: code }"
    ]
  }
}
```

Name `code` explicitly because it's the primary key. Auto-detection (`enum: true`) picks the first non-primary-key string column, which leaves a primary-key-only table unmapped. If the rule is `enum: true` and you add a description column later, auto-detection picks that new column rather than `code`, so a foreign key to `code` stays `String`; the `enum: code` rule on this page isn't affected.

BifrostQL generates three things from that rule:

- The enum `statusesValues` takes the table name plus `Values`, with members in the sort order of the stored values.
- The filter input `FilterTypestatusesValuesInput` supports `_eq`, `_neq`, `_in`, and `_nin`.
- The `orders.status` field takes the `statusesValues` type.

```graphql
enum statusesValues {
  _2ND_TRY
  ON_HOLD
  OPEN
  SHIPPED
}
```

Filter and read orders by enum name:

```graphql
{
  orders(filter: { status: { _eq: SHIPPED } }, sort: [id_asc]) {
    total
    data {
      id
      status
    }
  }
}
```

BifrostQL translates `SHIPPED` to `"shipped"` for SQL and maps stored values back to enum names in the response:

```json
{
  "data": {
    "orders": {
      "total": 2,
      "data": [
        { "id": 2, "status": "SHIPPED" },
        { "id": 3, "status": "SHIPPED" }
      ]
    }
  }
}
```

Enum literals are unquoted in GraphQL (`SHIPPED`), while variables pass the enum name as a JSON string:

```graphql
query ($s: statusesValues) {
  orders(filter: { status: { _eq: $s } }) {
    total
  }
}
```

Send `{"s": "SHIPPED"}` as the variables object to match shipped orders. Sending an unknown name like `{"s": "CANCELLED"}` fails validation with code `INVALID_VALUE` and the message `Variable '$s' is invalid. Unable to convert 'CANCELLED' to 'statusesValues'`.

Write an order by enum name:

```graphql
mutation {
  orders(insert: { customer_id: 1, region: "west", status: ON_HOLD })
}
```

BifrostQL writes `"on hold"` to SQL and returns the new order's id; it is `{"data": {"orders": 6}}` only when the table still holds the Quickstart's five orders (`SELECT status FROM orders WHERE id = 6` then returns `on hold`). Updates and upserts work the same way; this upsert stores `"2nd try"`:

```graphql
mutation {
  orders(upsert: { id: 6, customer_id: 1, region: "west", status: _2ND_TRY })
}
```

## How columns map

A column maps to an enum table in either of two ways:

- **Foreign key:** The column has a foreign key targeting the column you named in `enum: code`. If the foreign key points at another column, the referencing column stays a plain scalar.
- **`enum-ref` metadata:** The column sets `enum-ref: statuses` or `enum-ref: dbo.statuses` in `BifrostQL:Metadata`, mapping it without a foreign key.

To map `orders.status` without a foreign key, include both rules in `BifrostQL:Metadata`:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.statuses { enum: code }",
      "dbo.orders.status { enum-ref: statuses }"
    ]
  }
}
```

BifrostQL identifies enum tables by schema and name together, so `sales.status` (an enum table) and `hr.status` (a plain table) can sit side by side while columns referencing `hr.status` stay plain scalars. A qualified `enum-ref: dbo.statuses` matches that exact table. A bare `enum-ref: status` matches a `status` table in the column's own schema first. When the column's own schema has none, it matches the only `status` table in the database; if two other schemas both define one, the schema build fails (see [Troubleshooting](#troubleshooting)).

## Where enums apply

Table outputs (including nested joins), filter inputs, and insert, update, and upsert inputs all use the enum type.

Aggregates and pivots return the stored strings: `ordersAggregate(groupBy: [status])` returns values like `"2nd try"` and `"open"`, and pivot column headers use values like `"on hold"`. [`_dbSchema`](/BifrostQL/reference/db-schema/), the query that describes your tables, reports the column's underlying type (`String!` for `orders.status`).

## How values become enum names

GraphQL names allow letters, digits, and underscores and can't start with a digit. BifrostQL converts each distinct stored value to an uppercase member name:

1. It trims whitespace and converts letters to uppercase.
2. It replaces spaces and hyphens (`-`) with underscores (`_`).
3. It removes characters outside `[A-Z0-9_]`.
4. It collapses consecutive underscores into one and trims leading and trailing underscores.
5. It prefixes a leading digit with `_` (so `2nd try` becomes `_2ND_TRY`).

Values that sanitize to nothing (like `***`) get no enum member, so rows storing them cause drift (a stored value with no matching enum member) and read as `null` or an error (see [Drift, reloads, and scope](#drift-reloads-and-scope)).

When two different stored values give the same member name (as `on hold` and `on-hold` do), both get members. The first value in sort order takes the base name (`ON_HOLD`), later ones take `ON_HOLD_2` and so on, and the server log names each value that gets a suffix.

:::caution
Adding or removing a colliding value can shift those names on the next schema load, so an existing client can keep sending `ON_HOLD` and filter or write a different stored value. Rename or merge the two lookup rows, and look for the message in the server log after adding a row.
:::

## FK navigation is suppressed

When a column becomes an enum through a foreign key, BifrostQL omits the single-row navigation field (the nested field for reading the related row) for that relationship. On `orders`, `customers` remains a navigation field while `statuses` is omitted.

## Drift, reloads, and scope

BifrostQL reads enum values once at schema build, so the same members apply to every tenant (each customer or organization sharing the schema) and don't refresh on their own. When you insert a new lookup row (like `lost`), reload the schema or restart the host so it reads as `LOST`.

A stored value that differs from a lookup value only in what the column's comparison ignores (letter case under a case-insensitive collation, or trailing spaces on some engines) still reads as that member. Filters and writes use the lookup value's stored spelling. Any other unrecognized value is drift, including a retired status excluded by `soft-delete` (a rule that hides rows marked as deleted, for example `dbo.statuses { enum: code; soft-delete: deleted_at }`):

- **Nullable column:** The field resolves to `null`, and the server logs `Enum drift: value 'lost' on dbo.orders.status is not a declared enum member; returning null.`
- **`NOT NULL` column:** GraphQL rejects the `null`, so the client receives `Error trying to resolve field 'status'.` That row returns `null`, while other rows still return.

To recover, either add the missing lookup row and reload the schema, or correct the data in the row (which doesn't require a schema reload).

## Not supported yet

Columns that store a lookup table's integer primary key (such as `status_id` pointing to `statuses.id`) stay plain scalars and keep their foreign-key navigation fields.

## Metadata reference

| Key | Scope | Value syntax | Notes |
| --- | --- | --- | --- |
| [`enum`](/BifrostQL/reference/metadata-keys/#enum) | Table | `true` \| `<valueColumn>` \| `<valueColumn>:<labelColumn>` | `enum` marks a lookup table. The optional `:<labelColumn>` names a display column, though BifrostQL doesn't expose it in the GraphQL schema today. |
| [`enum-ref`](/BifrostQL/reference/metadata-keys/#enum) | Column | `[schema.]table` | `enum-ref` maps a column without a foreign key, and an unknown target table leaves the column as `String`. |

## Troubleshooting

- **Column is still `String`:** This happens when the column has no foreign key and no `enum-ref`, when the foreign key points at a column other than the one in the `enum` rule, when `enum: true` picks another column, when `enum-ref` names a table that doesn't exist, or when the schema hasn't been reloaded. Fix the mapping or reload the schema.
- **Missing value column (`enum: nope`):** The host keeps running, refuses every request, and logs:

  ```text
  dbo.statuses [enum]: 'nope' - Enum value column 'nope' configured on table 'statuses' does not exist.
  ```

  Correct the column name in the rule and restart the host.

- **Ambiguous bare `enum-ref`:** When the column's own schema has no table with that name and two other schemas do, the schema build fails with:

  ```text
  enum-ref 'status' on a column of '<schema>.<table>' is ambiguous: more than one schema defines a table named 'status'. Qualify it as 'schema.status'.
  ```

  Qualify the target as `schema.table` and reload the schema.

- **Quoted enum literal:** Passing `_eq: "open"` fails validation with:

  ```text
  Argument 'filter' has invalid value. In field 'status': [In field '_eq': [Expected type 'statusesValues', found "open".]]
  ```

  Remove the quotes and pass the member name (`OPEN`).

- **Unknown enum name:** Passing an undeclared inline name like `CANCELLED` in an update fails validation with:

  ```text
  Argument 'update' has invalid value. In field 'status': [Expected type 'statusesValues', found CANCELLED.]
  ```

  A write that gets past GraphQL validation with an invalid value fails when it runs with `'<name>' is not a valid <field> value.` Check the declared members, or add the missing lookup row and reload.

## Related

- [Metadata Key Reference: Enum](/BifrostQL/reference/metadata-keys/#enum): full syntax for `enum`, `enum-ref`, and static `enum-values`.
- [Schema Generation](/BifrostQL/concepts/schema-generation/): reload the cached schema after adding lookup rows.
- [Queries and Filtering](/BifrostQL/guides/queries/): combine enum filters with variables, sorting, and nested reads.
- [Mutations](/BifrostQL/guides/mutations/): run inserts, updates, upserts, and batch writes.
- [Modules](/BifrostQL/guides/modules/): configure `soft-delete` on lookup tables and other table modules.
