---
title: "GraphQL Table Joins, Foreign Keys, and Many-to-Many"
description: "Query related SQL tables as nested GraphQL fields. Covers foreign keys, name matching, composite keys, many-to-many, and polymorphic joins."
---

Your orders screen needs each order's customer name, line items, and product prices, which sit across four tables. BifrostQL reads your foreign keys and matching column names and exposes them as nested GraphQL fields you can fetch in one request. For single-table filters, sorting, and paging, see [Queries, Filtering, Sorting, and Paging](/BifrostQL/guides/queries/).

## Query related tables

These examples run on the `shop` database from the [Quickstart](/BifrostQL/getting-started/): `customers`, `products`, `orders` (with a foreign key to `customers`), and `order_items` (with foreign keys to `orders` and `products`). Fetch orders with their customer, line items, and products in one request:

```graphql
{
  orders(limit: 2, sort: [id_asc]) {
    data {
      id status
      customers { name }
      order_items {
        total
        data { quantity products { name price } }
      }
    }
  }
}
```

A to-one field (`orders.customers`, `order_items.products`) returns one object under the parent table's GraphQL name, which is why `customers` stays plural for a single customer. A child collection (`orders.order_items`) returns a paged object with `data`, `total` (the count of all matching children, whatever the limit), and `limit`; see [Row limits](#row-limits) for defaults and ceilings. The response below shows order 1 only; order 2 for Ben Ortiz (`shipped`, `total: 1`) follows in `data`:

```json
{
  "data": {
    "orders": {
      "data": [{
        "id": 1, "status": "open",
        "customers": { "name": "Ada Park" },
        "order_items": {
          "total": 2,
          "data": [
            { "quantity": 1, "products": { "name": "Trail tent", "price": "249.00" } },
            { "quantity": 2, "products": { "name": "Headlamp", "price": "32.00" } }
          ]
        }
      }]
    }
  }
}
```

On SQL Server, BifrostQL runs four SQL statements in one database batch for this request (`orders`, `customers`, `order_items`, and `products`), returning 2, 2, 3, and 3 rows; see [Solving N+1 Queries](/BifrostQL/concepts/n-plus-one/) for the SQL.

Still on `shop`, child and many-to-many collections accept `filter`, `sort`, `limit`, and `offset`. Fetch the first customer with their open orders highest ID first:

```graphql
{
  customers(limit: 1, sort: [id_asc]) {
    data {
      name
      orders(filter: { status: { _eq: "open" } }, sort: [id_desc], limit: 10) {
        total data { id status }
      }
    }
  }
}
```

Ada Park has two open orders, returned highest ID first:

```json
{
  "data": {
    "customers": {
      "data": [{
        "name": "Ada Park",
        "orders": {
          "total": 2,
          "data": [{ "id": 4, "status": "open" }, { "id": 1, "status": "open" }]
        }
      }]
    }
  }
}
```

## Automatic joins

When BifrostQL loads your schema, it discovers relationships in order:

1. Declared foreign keys (single-column and composite).
2. Name matches to parent tables with a single-column primary key.
3. Explicit `many-to-many` metadata rules.
4. Auto-detected many-to-many bridges from junction tables.
5. Polymorphic child collections from `polymorphic-*` metadata.

For name matching, BifrostQL takes the column's name without `id` or `_id` at the end and looks for a table whose singular name is the same: `customerId` and `customer_id` both find `customers`. The table needs a single-column primary key of the same SQL type. On a separate database without foreign keys, this links `orders.customerId` to `customers.customerId`:

```sql
CREATE TABLE customers (customerId INT PRIMARY KEY, name NVARCHAR(100));
CREATE TABLE orders (orderId INT PRIMARY KEY, customerId INT, total DECIMAL(10,2));
INSERT INTO customers VALUES (1, 'Acme Corp'), (2, 'Beta Supply');
INSERT INTO orders VALUES
  (1001, 1, 149.50), (1002, 2, 45.00), (1003, 2, 120.00), (1004, 1, 85.00);
```

A data type mismatch blocks the match (`VARCHAR` or `BIGINT` won't link to `INT`). BifrostQL checks the child table's own schema first; if nothing matches there, it links to the one other schema that defines the table, and skips the link if two or more schemas do.

When three or more tables share a prefix such as `app_`, BifrostQL leaves the prefix out when it matches names, so `app_orders.customer_id` finds `app_customers`. With only two such tables, or to choose the prefixes yourself, write `prefix-groups` on `:root`; each entry is `prefix=group name`. A rule is one line under `BifrostQL:Metadata` in `appsettings.json` (a table or `:root`, then keys and values in braces; see the [Configuration Reference](/BifrostQL/reference/configuration/)):

```json
{ "BifrostQL": { "Metadata": [":root { prefix-groups: app_=app; }"] } }
```

A listed prefix that matches no table is refused ([configuration errors](#configuration-errors)).

WordPress and Drupal databases get their missing foreign keys from [App Schema Detection](/BifrostQL/concepts/app-schema-detection/); `:root { auto-detect-app: disabled; }` turns that off.

## Filtering by related tables

A filter on a linked table picks which root rows come back; a filter inside a nested collection (as in [Query related tables](#query-related-tables)) picks which children come back without filtering which parents appear.

Relationship filters only support single-column keys and to-one links. `TableFilter<table>Input` includes every to-one relationship on a table, not one-to-many or many-to-many collections, so you can't filter a parent by its child collection. Filtering across a composite foreign key fails at query time because relationship filters do not support composite keys.

On `shop`, filter `orders` by the customer's name:

```graphql
{
  orders(filter: { customers: { name: { _eq: "Ada Park" } } }, sort: [id_asc]) {
    total data { id }
  }
}
```

That returns `total: 2` with order IDs `1` and `4`.

On the standalone `customers`/`orders` database from [Automatic joins](#automatic-joins), relationship filters work inside `or` clauses too, returning `Acme Corp`'s orders along with any order under `60` (order IDs `1001`, `1002`, and `1004`):

```graphql
{
  orders(filter: {
    or: [{ customers: { name: { _eq: "Acme Corp" } } }, { total: { _lt: 60 } }]
  }) {
    data { orderId total }
  }
}
```

## Composite key joins

On a separate database with `inventory` and `orderItems`, multi-column links need a declared composite `FOREIGN KEY` because name matching only checks single-column primary keys:

```sql
CREATE TABLE inventory (
  orderId INT NOT NULL, lineNumber INT NOT NULL, quantity INT NOT NULL,
  PRIMARY KEY (orderId, lineNumber)
);
CREATE TABLE orderItems (
  orderId INT NOT NULL, lineNumber INT NOT NULL, sku NVARCHAR(50) NOT NULL,
  PRIMARY KEY (orderId, lineNumber),
  FOREIGN KEY (orderId, lineNumber) REFERENCES inventory (orderId, lineNumber)
);
INSERT INTO inventory VALUES (1, 1, 5);
INSERT INTO orderItems VALUES (1, 1, 'TENT-01');
```

BifrostQL joins on every column pair for single-row navigation, reverse child collections, and per-row `_agg` rollups (see [Aggregates](/BifrostQL/guides/queries/#aggregates)):

```graphql
{
  orderItems { data { orderId lineNumber inventory { quantity } } }
}
```

Keep `_agg` on the root table's `data` selection; placing it under a nested join fails at query time because `_agg` is only supported on root table fields.

Two features reject composite foreign keys: [relationship filters](#filtering-by-related-tables) fail at query time, and `many-to-many` metadata rules over a composite key are refused ([configuration errors](#configuration-errors)), telling you to remove the rule and query through the junction table's own relationships.

## Many-to-many joins

On `shop`, adding `tags` and a `product_tags` junction table (with foreign keys to `products` and `tags`) automatically adds paged collections in both directions, at `products.tags` and `tags.products`:

```sql
CREATE TABLE tags (id INT IDENTITY PRIMARY KEY, name NVARCHAR(40) NOT NULL);
CREATE TABLE product_tags (
  product_id INT NOT NULL REFERENCES products(id),
  tag_id INT NOT NULL REFERENCES tags(id),
  PRIMARY KEY (product_id, tag_id)
);
INSERT INTO tags (name) VALUES ('camping'), ('lighting');
INSERT INTO product_tags VALUES (1,1),(2,1),(3,1),(3,2);
```

```graphql
{
  products(sort: [id_asc]) { data { name tags { total data { name } } } }
}
```

Headlamp returns `total: 2` with `camping` and `lighting`.

A junction table gets that automatic bridge when it meets all three rules:

1. It has exactly two single-column foreign keys.
2. It has no other columns outside its primary key and those two keys.
3. Its name references both parent tables, or its primary key is exactly those two keys.

In `shop`, `order_items` holds `quantity`, so auto-detection skips it. Keep querying through `order_items` when you need `quantity`, or declare the bridge in `appsettings.json` to jump straight between `orders` and `products`:

```json
{ "BifrostQL": { "Metadata": ["dbo.orders { many-to-many: products:order_items; }"] } }
```

One rule exposes both sides: `orders.products` returns Trail tent and Headlamp for order 1, and `products.orders` returns orders 1 and 5 for Trail tent.

A bare junction name resolves in the declaring table's schema first, then in the one other schema that has it; if several do, schema-qualify it (`tags:catalog.product_tags`) or it is refused as ambiguous. A junction without foreign keys to both tables is also refused ([configuration errors](#configuration-errors)), logging `the junction table has no foreign key to both` followed by both table names.

Remove an auto-detected bridge in both directions with a negated rule (`!tags` or `!tags:product_tags`) on either endpoint:

```json
{ "BifrostQL": { "Metadata": ["dbo.products { many-to-many: !tags; }"] } }
```

You can't nest another join beneath a many-to-many collection; doing so fails at query time because the child cannot be correlated through the junction table.

## Polymorphic relationships

On `shop`, one `notes` table can hold notes for both `customers` and `orders` using a type column (`entity_type`) and an ID column (`entity_id`), with no foreign keys:

```sql
CREATE TABLE notes (
  noteId INT PRIMARY KEY, entity_type NVARCHAR(50) NOT NULL,
  entity_id INT NOT NULL, body NVARCHAR(MAX) NOT NULL
);
INSERT INTO notes VALUES
  (1, 'customer', 1, 'Prefers email updates'),
  (2, 'order', 1, 'Leave at side gate');
```

Declare `polymorphic-type-column`, `polymorphic-id-column`, and `polymorphic-map` in `appsettings.json`:

```json
{ "BifrostQL": { "Metadata": [
  "dbo.notes { polymorphic-type-column: entity_type; polymorphic-id-column: entity_id; polymorphic-map: customer=customers, order=orders; }"
] } }
```

`polymorphic-map` pairs each type value with its parent table using `=` and commas. Each mapped parent gets a paged `notes` collection filtered to its type (`entity_type = 'customer'` on `customers`):

```graphql
{
  customers { data { name notes(limit: 5) { total data { noteId body } } } }
}
```

Omitting `polymorphic-map` is refused ([configuration errors](#configuration-errors)), logging `dbo.notes [polymorphic-map]: '' - is required with the other polymorphic-* keys; it maps each discriminator value to a parent table`.

## Access control and hiding joins

Setting `visibility: hidden` on a table in `BifrostQL:Metadata` (`dbo.sensitive_table { visibility: hidden; }`) hides the table and removes every link to it from other tables. Setting it on a foreign-key column omits that column from the GraphQL type while keeping the relationship working.

A [change history](/BifrostQL/guides/change-history/) target table gets no relationship links either; read it through `<table>History`.

Read policies, `tenant-filter`, and `soft-delete` apply on every joined table and every table a relationship filter touches:

- A to-one link to a row hidden by `tenant-filter` or `soft-delete` resolves to `null`.
- If a joined table requires a tenant claim that the request lacks, the query fails with `Tenant context required but not found. Expected 'tenant_id' in user context for table 'dbo.customers'.`
- An unreadable joined table returns `null` for the whole root field with error code `ACCESS_DENIED` and message `Access denied by authorization policy.`

## Field names and collisions

Relationship fields follow these naming rules:

| Relationship kind | Field name rule | Return shape | Example |
|---|---|---|---|
| Single FK or name-based to-one | Parent table's GraphQL name | Single parent object | `orders.customers` |
| Multiple FKs to the same parent | Role name from the FK column with trailing `_id`, `_key`, or `id` stripped | Single parent object | `shipments.billing_address`, `shipments.shipping_address` |
| Reverse collection for multiple FKs | `<child>_by_<role>` | Paged collection | `addresses.shipments_by_billing_address` |
| Child collection (one-to-many or polymorphic) | Child table's GraphQL name | Paged collection | `customers.orders`, `customers.notes` |
| Self-reference (FK from a table to itself) | `<table>_children` for the child collection | Paged collection | `categories.categories_children` |
| Many-to-many | Target table's GraphQL name | Paged collection | `products.tags`, `orders.products` |

Relationship fields share a table's namespace with its columns. If a column already uses that name (an `invoice.customer` foreign-key column next to a parent table named `customer`), or if two relationships resolve to the same name, the second gets `_2` (`customer_2`).

If two tables produce the same generated GraphQL type name, the schema is refused ([configuration errors](#configuration-errors)), logging `generated GraphQL type 'orders_aggregate' is produced by both dbo.orders and dbo.orders_aggregate; the schema cannot define it twice. Rename one of the tables (or disable the feature that generates the name).`

## Row limits

Nested collections follow these paging rules:

- An omitted `limit` returns up to `100` rows per parent with `limit: null` in the response, while `total` reports all matching children (for example, `total: 150` with 100 rows in `data`).
- An explicit `limit` asks for more or fewer rows per parent; `limit: 0` returns an empty `data` array while still returning `total`.
- `limit: -1` requests every matching child up to the `max-query-rows` ceiling.
- The `max-query-rows` ceiling defaults to `10000` on both root queries and per-parent nested collections, clamping any higher `limit` and `limit: -1`.
- Nested collections append the child's primary key ascending as a tie-break.
- Setting `:root { max-query-rows: N; }` changes the ceiling for the whole model (minimum `2`). Setting `1` is refused ([configuration errors](#configuration-errors)) with `'1' must be at least 2; a paged read spends one row of the ceiling on the truncation sentinel, so a ceiling of 1 returns empty pages.`

## Configuration errors

By design, when model load rejects a rule (`many-to-many`, `polymorphic-*`, `prefix-groups`, `max-query-rows`, or a type-name collision), the host stays running instead of exiting. Every GraphQL request gets this error while the server log names the rule and table:

```json
{ "errors": [{ "message": "The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem." }] }
```

Check metadata rules before the server starts with `bifrost config-validate` ([Validating configuration](/BifrostQL/reference/configuration/#validating-configuration)).

## Related

- [Queries, Filtering, Sorting, and Paging](/BifrostQL/guides/queries/): filter operators, sort enums, `_agg` rollups, and root paging.
- [Solving N+1 Queries](/BifrostQL/concepts/n-plus-one/): the batched SQL BifrostQL runs across joined tables.
- [Schema Generation](/BifrostQL/concepts/schema-generation/): how SQL tables, columns, and names become GraphQL types.
- [App Schema Detection](/BifrostQL/concepts/app-schema-detection/): built-in relationship rules for WordPress and Drupal.
- [Authorization Policies](/BifrostQL/guides/authorization/): table permissions, `tenant-filter`, and row-level read rules.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): every metadata key for relationships, visibility, and row limits.
- [Configuration Reference](/BifrostQL/reference/configuration/): `appsettings.json`, `BifrostQL:Metadata` selector syntax, and `bifrost config-validate`.
