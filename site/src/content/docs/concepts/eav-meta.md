---
title: "EAV Tables as a GraphQL _meta Field"
description: "Flatten Entity-Attribute-Value (EAV) tables into a GraphQL _meta JSON field and _metaTruncated flag using eav-* metadata."
---

Suppose your `products` table stores extra specs as key/value rows in a separate table (Entity-Attribute-Value, or EAV). BifrostQL flattens those rows into one read-only `_meta` JSON object per parent (the row the attributes belong to, here a product), like `{ "color": "orange", "sleeps": "2" }`. That needs a single-column primary key on the parent and a four-key rule. WordPress databases are set up for you on posts, terms, and comments; users stay closed until you open them ([WordPress auto-detection](#wordpress-auto-detection)).

To filter or sort by attribute values, query the attribute table directly with [Queries](/BifrostQL/guides/queries/).

## Add `_meta` to the shop database

Start with the SQL Server [shop database](/BifrostQL/getting-started/) and add a `product_attributes` table:

```sql
CREATE TABLE product_attributes (
  id INT IDENTITY PRIMARY KEY,
  product_id INT NOT NULL REFERENCES products(id),
  attr_name NVARCHAR(100) NULL,
  attr_value NVARCHAR(400) NULL
);

INSERT INTO product_attributes (product_id, attr_name, attr_value) VALUES
  (1, 'color', 'green'),
  (1, 'sleeps', '2'),
  (1, 'color', 'orange'),
  (2, 'fuel', 'gas'),
  (2, 'note', NULL),
  (2, NULL, 'skipped'),
  (2, '', 'skipped too');
```

Add this rule to `BifrostQL:Metadata` in `appsettings.json` ([configuration](/BifrostQL/reference/configuration/#eav-file-and-storage-metadata)). The rule takes effect when the host restarts:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.product_attributes { eav-parent: products; eav-fk: product_id; eav-key: attr_name; eav-value: attr_value }"
    ]
  }
}
```

All four keys are required together on the attribute table (called the meta table in logs). Set `eav-parent` to the parent table's bare name in the same schema.

| Key | Value |
|-----|-------|
| `eav-parent` | Name the parent table without a schema prefix. |
| `eav-fk` | Name the foreign-key column pointing to the parent's primary key. |
| `eav-key` | Name the column whose values become `_meta` JSON keys. |
| `eav-value` | Name the column whose values become `_meta` JSON values. |

Query `products` with `_meta` (BifrostQL's `JSON` scalar) and `_metaTruncated` (`Boolean`). Each parent reads at most 9,999 attribute rows by default (`max-query-rows` minus one), counted in rows rather than distinct keys. When a parent has more, `_metaTruncated` is `true`, so query `product_attributes` filtered by that product's `id`, in pages.

```graphql
{
  products(sort: [id_asc]) {
    data {
      id
      name
      _meta
      _metaTruncated
    }
  }
}
```

```json
{
  "data": {
    "products": {
      "data": [
        { "id": 1, "name": "Trail tent", "_meta": { "color": "orange", "sleeps": "2" }, "_metaTruncated": false },
        { "id": 2, "name": "Camp stove", "_meta": { "fuel": "gas", "note": null }, "_metaTruncated": false },
        { "id": 3, "name": "Headlamp", "_meta": {}, "_metaTruncated": false }
      ]
    }
  }
}
```

Trail tent keeps its last `color` row (`"orange"`). Camp stove turns the `NULL` value into JSON `null` and drops `NULL` and empty keys, which take no place under the limit and can't set `_metaTruncated`. Headlamp has no attributes, so it returns `{}`.

Because `_meta` is read-only, write attributes through `product_attributes` ([Mutations](/BifrostQL/guides/mutations/)):

```graphql
mutation {
  product_attributes(insert: { product_id: 3, attr_name: "lumens", attr_value: "300" })
}
```

Querying `products` again returns `"_meta": { "lumens": "300" }` for Headlamp.

## SQL statements

The three-product query above runs three SQL statements: one for `products`, one `IN (...)` query with `ROW_NUMBER()` on `product_attributes` for `_meta`, and one `GROUP BY` count query for `_metaTruncated`. Without `_metaTruncated`, `_meta` runs two statements. Those counts hold up to 500 parents per page; larger pages read attributes in groups of 500.

## If configuration fails

- **Missing rule**: Without a rule, querying `_meta` fails validation with `Cannot query field '_meta' on type 'products'.`
- **A missing key or a wrong table or column name**: The server starts, but the model won't load, and every request returns `"The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem."` Check the log for messages like `partial eav-* configuration`, `eav-parent does not name an existing table`, or `eav-value column does not exist on the meta table`. To fix a wrong `eav-parent`, use the bare name, `products`.

## WordPress auto-detection

WordPress databases get `_meta` and `_metaTruncated` on posts, comments, and terms through [application schema detection](/BifrostQL/concepts/app-schema-detection/), which is on by default. Set `:root { auto-detect-app: disabled }` to turn it off. Outside WordPress, BifrostQL never infers EAV links from table names.

In releases newer than NuGet `0.4.1326`, `wp_usermeta` is hidden by default, so `wp_users` has no `_meta` field. That protects `session_tokens`, which holds sign-in data ([WordPress](/BifrostQL/guides/wordpress/)). To expose it to a role, add `*.wp_usermeta { visibility: visible; policy-actions: read[support]; }`. Here `support` is your role; `policy-actions: read` without brackets opens the table to every caller.

## Limits and edge cases

- **Row order and duplicates**: Attributes load ordered by key, then by the attribute table's primary key. Duplicate keys count toward the row limit: with `:root { max-query-rows: 3 }` (2 rows), Trail tent's two `color` rows fill both places, returning `"_meta": { "color": "orange" }` and `"_metaTruncated": true`.
- **Value types**: An integer value column gives JSON numbers, and a text column gives JSON strings even when the text looks like a number (`"sleeps": "2"`).
- **Composite primary keys**: Parent tables with multi-column keys omit both fields. On a composite-key table like `order_item_facts`, selecting `_meta` fails with `Cannot query field '_meta' on type 'order_item_facts'.`
- **Multiple schemas**: Suppose another schema adds an `archive.products` table with no EAV rule. Because two schemas share the name `products`, BifrostQL prefixes the GraphQL type with the schema, so `dbo.products` becomes `dbo_products` and returns its attributes. `archive.products` becomes `archive_products` and still exposes `_meta` and `_metaTruncated`, returning `null` for both instead of omitting them.
- **No filtering or sorting**: Filtering on `_meta` fails with `In field '_meta': Unknown field.` Sorting fails with `Expected type 'productsSortEnum', found _meta_asc.` Filtering `products` through `product_attributes` fails with `In field 'product_attributes': Unknown field.` Query `product_attributes` instead.

## Security and read policies

`_meta` and `_metaTruncated` follow the attribute table's read policies. Tenant and row-scope filters limit which rows a caller sees, except that a row-scope filter needing a relationship join fails with `"EAV _meta cannot apply a row-scope filter that requires a relationship join."` Encrypted value columns decrypt before BifrostQL builds the JSON.

- **Denied column**: If a caller may not read `attr_value` (`policy-read-deny: attr_value`), queries selecting `_meta` or `_metaTruncated` are rejected with `ACCESS_DENIED` and `"The query references a field that is not permitted by authorization policy."` Querying the parent without them still succeeds.
- **Hidden attribute table**: Hiding the attribute table removes both fields from the parent type.

## Related

- [SQL Computed Columns in GraphQL](/BifrostQL/concepts/computed-columns-and-validation/): when you want read-only calculated fields from SQL expressions.
- [Metadata Key Reference: EAV](/BifrostQL/reference/metadata-keys/#eav): full reference for the four `eav-*` keys.
