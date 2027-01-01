---
title: "GraphQL Table Joins, Foreign Keys, and M2M in BifrostQL"
description: "Query related SQL tables as nested GraphQL fields. How BifrostQL infers joins from foreign keys and column names, plus many-to-many and composite keys."
---

BifrostQL adds relationship fields directly to each generated table type. A to-one relationship (child to parent) returns the parent row object; a child collection (one-to-many or polymorphic) or many-to-many relationship returns a `<table>_paged` object with `data`, `total`, `offset`, and `limit` fields and accepts `filter`, `limit`, `offset`, and `sort` arguments.

## Automatic joins

At model load, BifrostQL discovers relationships in this order:

1. **Declared foreign keys** (single-column and composite), plus synthetic foreign keys injected by application-schema detection.
2. **Name-based matches** for tables with a single-column primary key, skipped for columns already linked by a single-column foreign key or when the child already links to that parent.
3. **Explicit `many-to-many` metadata** declarations.
4. **Auto-detected many-to-many bridges** from junction tables with two non-composite foreign keys.
5. **Polymorphic child collections** declared with `polymorphic-*` metadata.

For name-based matching, BifrostQL takes any column whose name ends in `id` (other than bare `id`), strips `id` along with any trailing `_` or `-`, and singularizes the stem (`customerId` or `customer_id` becomes `customer`). If that stem matches another table's singularized name and the column's SQL data type equals that table's single-column primary key type, BifrostQL links the two tables. The parent table's primary key column can have any name (such as `id` or `customerId`).

Name-based matching looks for the parent table in the child table's own schema first. If that schema has no match, BifrostQL links to the one schema in the database that defines the table. When two or more other schemas define it, no link is inferred; declare a foreign key instead. The same schema-resolution rule applies inside a table prefix group (for example, `app_order.customer_id` links to `app_customer`).

Given these tables:

```sql
CREATE TABLE customers (
  customerId INT PRIMARY KEY,
  name NVARCHAR(100)
);

CREATE TABLE orders (
  orderId INT PRIMARY KEY,
  customerId INT,  -- strips 'id' -> 'customer', matches table customers (INT PK)
  total DECIMAL(10,2)
);
```

You can join from orders to customers:

```graphql
{
  orders {
    data {
      orderId
      total
      customers {
        name
      }
    }
  }
}
```

Example response:

```json
{
  "data": {
    "orders": {
      "data": [
        {
          "orderId": 1001,
          "total": "149.50",
          "customers": {
            "name": "Acme Corp"
          }
        }
      ]
    }
  }
}
```

## Direct child collections

Parent rows expose a paged child collection for each foreign-key or name-based relationship pointing to them. Collection fields return `<child>_paged` and accept `filter`, `sort`, `limit`, and `offset` arguments:

```graphql
{
  customers {
    data {
      customerId
      name
      orders(filter: { total: { _gt: 100 } }, sort: [total_desc], limit: 10) {
        total
        data {
          orderId
          total
        }
      }
    }
  }
}
```

Example response:

```json
{
  "data": {
    "customers": {
      "data": [
        {
          "customerId": 1,
          "name": "Acme Corp",
          "orders": {
            "total": 2,
            "data": [
              { "orderId": 1004, "total": "275.00" },
              { "orderId": 1001, "total": "149.50" }
            ]
          }
        }
      ]
    }
  }
}
```

## Composite key joins

Tables linked by multiple columns require a declared multi-column `FOREIGN KEY` constraint. Name-based inference only considers parent tables with a single-column primary key, so composite joins are never inferred from column names.

```sql
CREATE TABLE inventory (
  orderId INT NOT NULL,
  lineNumber INT NOT NULL,
  quantity INT NOT NULL,
  PRIMARY KEY (orderId, lineNumber)
);

CREATE TABLE orderItems (
  orderId INT NOT NULL,
  lineNumber INT NOT NULL,
  sku NVARCHAR(50) NOT NULL,
  PRIMARY KEY (orderId, lineNumber),
  FOREIGN KEY (orderId, lineNumber) REFERENCES inventory (orderId, lineNumber)
);
```

Composite foreign keys are exposed as standard single-row and child-collection fields, joining on every column pair in the constraint:

```graphql
{
  orderItems {
    data {
      orderId
      lineNumber
      inventory {
        quantity
      }
    }
  }
}
```

## Nested joins

Joins can nest across multiple levels (except beneath a many-to-many collection):

```graphql
{
  orders {
    data {
      orderId
      customers {
        name
        addresses {
          data {
            street
            city
          }
        }
      }
    }
  }
}
```

BifrostQL emits one parameterized SQL statement per table in the selection, scoping each level to the parent page's distinct join keys, runs the statements in one database batch, and stitches the result sets in memory. See [Solving N+1 Queries](/BifrostQL/concepts/n-plus-one/) for the generated SQL pattern.

## Filtering by related tables

Each table's `filter` input includes an entry for every single-row (to-one) relationship it holds, so you can filter child rows by columns on a parent table:

```graphql
{
  orders(filter: { customers: { name: { _eq: "Acme Corp" } } }) {
    data {
      orderId
      total
    }
  }
}
```

- Collection relationships (one-to-many and many-to-many) are not included in `TableFilter<table>Input` and cannot be filtered from the parent table.
- Relationship filters require single-column keys and cannot be combined inside an `or` clause.
- Every traversed parent table still applies its own tenant, soft-delete, and authorization policy filters inside the sub-query.

## Many-to-many joins

Many-to-many relationships are detected automatically from qualifying junction tables or declared with `many-to-many` metadata. The target table is exposed as a `<target>_paged` field accepting `filter`, `limit`, `offset`, and `sort`.

Auto-detection creates a bidirectional many-to-many bridge when a junction table meets all three criteria:

1. It has exactly two non-composite foreign keys.
2. It has no extra columns outside its primary key and those two foreign-key columns.
3. Either its name references both parent table names (singular or plural, such as `post_tags`), or its primary key consists of exactly those two foreign-key columns (such as `enrollments(student_id, course_id)`).

```sql
CREATE TABLE posts (
  postId INT PRIMARY KEY,
  title NVARCHAR(200) NOT NULL
);

CREATE TABLE tags (
  tagId INT PRIMARY KEY,
  name NVARCHAR(100) NOT NULL
);

CREATE TABLE post_tags (
  postId INT NOT NULL REFERENCES posts (postId),
  tagId INT NOT NULL REFERENCES tags (tagId),
  PRIMARY KEY (postId, tagId)
);
```

```graphql
{
  posts {
    data {
      postId
      title
      tags {
        total
        data {
          tagId
          name
        }
      }
    }
  }
}
```

Declare a bridge manually when the junction table carries extra payload columns or uses a name auto-detection does not recognize:

```
"dbo.posts { many-to-many: tags:post_tags; }"
```

Declaring the rule on one table exposes the many-to-many field on both endpoints (`posts.tags` and `tags.posts`). The junction is a table name. A bare name (`post_tags`) resolves in the declaring table's schema first; failing that, to the one schema that has it. When two or more other schemas have it, model load reports it as ambiguous: name it as `schema.table` (`tags:blog.post_tags`).

Model load checks every `many-to-many` entry. An entry that is not `Target:Junction`, names a table that does not exist, or names a junction without a foreign key to both tables fails startup with the offending value. A negated entry (`!tags` or `!tags:post_tags`) on either endpoint prunes an auto-detected bridge in both directions and declares nothing.

## Polymorphic relationships

When a shared child table references several parent tables through a discriminator column and a shared key column, declare the mapping with `polymorphic-type-column`, `polymorphic-id-column`, and `polymorphic-map`. Polymorphic relationships do not require database foreign keys.

```sql
CREATE TABLE notes (
  noteId INT PRIMARY KEY,
  entity_type NVARCHAR(50) NOT NULL,
  entity_id INT NOT NULL,
  body NVARCHAR(MAX) NOT NULL
);
```

```
"dbo.notes { polymorphic-type-column: entity_type; polymorphic-id-column: entity_id; polymorphic-map: customer=customers, order=orders; }"
```

`polymorphic-map` uses `=` and `,` only (colons are reserved by the metadata rule parser). Each mapped parent table receives a paged child collection (`notes_paged`), and BifrostQL adds the discriminator equality (`entity_type = 'customer'` on `customers`, `entity_type = 'order'` on `orders`) at query time:

```graphql
{
  customers {
    data {
      customerId
      name
      notes(limit: 5) {
        total
        data {
          noteId
          body
        }
      }
    }
  }
}
```

Model load validates all three keys together. Omitting any of the three keys, naming a column that does not exist on the child table, writing a malformed `discriminator=parent_table` entry, naming an unknown or ambiguous parent table (resolved in the child's schema first, then unambiguously across the model), or mapping to a parent without a single-column primary key fails startup.

## Relationship field names

Relationship fields use each table's GraphQL name verbatim (a table named `customers` produces a field named `customers`, not `customer`).

| Relationship kind | Field name rule | Return type | Arguments | Example |
|---|---|---|---|---|
| Single FK or name-based to-one | Parent table's GraphQL name | `<parent>` | None | `orders.customers` |
| Multiple FKs to the same parent | FK column with trailing `_id`, `_key`, or `id` stripped (bare parent name is not emitted) | `<parent>` | None | `orders.billing_address`, `orders.shipping_address` |
| Reverse collection for multiple FKs | `<child>_by_<role>` | `<child>_paged` | `filter`, `limit`, `offset`, `sort` | `addresses.orders_by_billing_address` |
| Child collection (one-to-many or polymorphic) | Child table's GraphQL name | `<child>_paged` | `filter`, `limit`, `offset`, `sort` | `customers.orders`, `customers.notes` |
| Self-reference child collection | `<table>_children` | `<table>_paged` | `filter`, `limit`, `offset`, `sort` | `categories.categories_children` |
| Many-to-many | Target table's GraphQL name | `<target>_paged` | `filter`, `limit`, `offset`, `sort` | `posts.tags` |

A relationship field shares the table's field namespace with its columns, computed columns, and other links. When a column already has that name (an `invoice.customer` foreign-key column next to a `customer` link), the relationship takes the next free name: `customer_2`, then `customer_3`.

Model load also refuses two tables whose generated GraphQL names collide. A rollup table named `orders_aggregate` clashes with the aggregate row type of `orders`. Other clashes are `posts_paged`, `posts_batch`, and `ordersAggregate`. The error names the generated name and both tables.

## Application schema relationships

Prefer real database foreign keys where possible. Built-in detectors for WordPress and Drupal can also inject synthetic foreign keys during schema detection, so legacy databases without declared constraints still expose relationship fields.

For tables that share an underscore prefix (such as `wp_` or `app_`), BifrostQL automatically groups any prefix shared by three or more tables so name-based matching resolves within that prefix group first. Override automatic prefix detection on `:root`:

```
":root { prefix-groups: app_=app, v2_=v2; }"
```

Model load rejects a `prefix-groups` entry that is not `prefix=group` or whose prefix matches no table. See [App Schema Detection](/BifrostQL/concepts/app-schema-detection/) for detector options.

## Controlling join behavior

Use metadata rules to remove tables, prune bridges, disable synthetic foreign keys, or enforce read access on joined tables:

- **Hide a table from the schema and all relationships:**

  ```
  "dbo.sensitive_table { visibility: hidden; }"
  ```

  Hidden tables leave the exposed model before relationship discovery runs, so no other table emits a link to them. Setting `visibility: hidden` on a column omits that column from GraphQL types while leaving the column in the model so joins continue to work.

- **Prune an auto-detected many-to-many bridge:**

  ```
  "dbo.posts { many-to-many: !tags; }"
  ```

  A negated entry on either endpoint removes the auto-detected bridge in both directions.

- **Disable application-schema synthetic foreign keys:**

  ```
  ":root { auto-detect-app: disabled; }"
  ```

- **Restrict joined reads with authorization policies:** Table read policies (`policy-actions`, `policy-default: deny`, `policy-row-scope`), `tenant-filter`, and `soft-delete` run recursively on every joined table and every table traversed by a relationship filter. If a single-row link points to a row excluded by row scope, tenant filter, or soft-delete, that field resolves to `null`; if the caller lacks table read permission on the joined table, the query fails with an access-denied error.

## Rules and limits

- **Row limits on nested collections:** Omitting `limit` on a paged child or many-to-many collection returns up to `100` rows per parent. Any explicit `limit` (and `limit: -1`) is clamped per parent to `:root { max-query-rows: N }` (default `10000`, minimum `2`). `limit: 0` returns an empty `data` array while still returning `total`. Paged collections append the child table's primary key ascending as a tie-break after any caller `sort`.
- **Nesting under many-to-many:** Nesting another relationship field beneath a many-to-many collection is not supported and raises an execution error.
- **Composite-key restrictions:** Composite foreign keys join on every key column for single-row fields, child collections, and `_agg`, even on tables with a composite primary key. Relationship filters and many-to-many collections still need single-column keys and refuse composite links with an error.
- **Nested `_agg`:** Per-row `_agg` fields are supported only on root table fields, not beneath a nested join.
- **History target tables:** Tables configured as change-history targets have all relationship links stripped so trail rows are read only through `<table>History`.
- **Verify discovered relationships:** Run `bifrost schema --config bifrostql.json` to inspect the generated SDL and its relationship fields, query `_dbSchema` at runtime, or run `bifrost config-validate` to check metadata rules before starting the server.

## Related

- [Queries, Filtering, Sorting, and Paging](/BifrostQL/guides/queries/)
- [Solving N+1 Queries](/BifrostQL/concepts/n-plus-one/)
- [Schema Generation](/BifrostQL/concepts/schema-generation/)
- [App Schema Detection](/BifrostQL/concepts/app-schema-detection/)
- [Authorization Policies](/BifrostQL/guides/authorization/)
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)
- [Configuration Reference](/BifrostQL/reference/configuration/)
