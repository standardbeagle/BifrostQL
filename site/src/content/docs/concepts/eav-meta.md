---
title: "EAV Tables as a GraphQL JSON _meta Field"
description: "Flatten entity-attribute-value tables like WordPress wp_postmeta into a batched GraphQL JSON _meta field and _metaTruncated flag using eav-* metadata."
---

Many schemas keep a row's dynamic, open-ended attributes in a key/value **side table** — the classic Entity-Attribute-Value (EAV) pattern. WordPress's `wp_postmeta` is the canonical example: one row per attribute, joined back to the post by `post_id`.

BifrostQL collapses that side table into a single `_meta` field on the parent type, returned as a nested JSON object, so the client parses the response once.

```sql
-- wp_postmeta
| post_id | meta_key | meta_value |
|---------|----------|------------|
| 1       | color    | red        |
| 1       | size     | L          |
```

```graphql
{
  wp_posts {
    data {
      iD
      _meta
    }
  }
}
```

```json
{
  "data": {
    "wp_posts": {
      "data": [
        {
          "iD": 1,
          "_meta": { "color": "red", "size": "L" }
        }
      ]
    }
  }
}
```

`_meta` is BifrostQL's registered `JSON` scalar, so the attributes arrive as one structured object on the parent row.

When a parent can have many attributes, select `_metaTruncated` beside `_meta` to check whether the result reached the per-parent attribute cap:

```graphql
{
  wp_posts {
    data {
      iD
      _meta
      _metaTruncated
    }
  }
}
```

```json
{
  "data": {
    "wp_posts": {
      "data": [
        {
          "iD": 1,
          "_meta": { "color": "red", "size": "L" },
          "_metaTruncated": false
        }
      ]
    }
  }
}
```

## Configuration

WordPress databases get `eav-*` rules automatically for `postmeta`, `usermeta`, `termmeta`, and `commentmeta` from [application schema detection](/BifrostQL/concepts/app-schema-detection/), which is enabled by default. Set `:root { auto-detect-app: disabled }` to turn that off.

For any other schema, or when auto-detection is disabled, EAV links are not inferred from table names. Declare all four `eav-*` keys on the meta table using its schema-qualified selector (in MySQL, the schema is the database name):

```text
wordpress.wp_postmeta {
  eav-parent: wp_posts;
  eav-fk: post_id;
  eav-key: meta_key;
  eav-value: meta_value
}
```

| Key | Meaning |
|-----|---------|
| `eav-parent` | Bare database name of the parent table in the same schema |
| `eav-fk` | Foreign-key column on the meta table pointing at the parent |
| `eav-key` | Column on the meta table holding the attribute name |
| `eav-value` | Column on the meta table holding the attribute value |

`eav-parent` takes a bare table name (without a schema prefix) and resolves only inside the meta table's own schema. When two schemas define tables with the same name, a meta table binds only to the parent in its own schema. The same-named table in the other schema still shows the `_meta` and `_metaTruncated` fields, and they return `null`.

Model load validates `eav-*` metadata and fails fast if:

- Any of `eav-parent`, `eav-fk`, `eav-key`, or `eav-value` is set without the other three.
- `eav-parent` does not name an existing table in the same schema as the meta table.
- `eav-fk`, `eav-key`, or `eav-value` does not name an existing column on the meta table.

## How it works

At model build, BifrostQL reads the `eav-*` metadata and adds read-only `_meta` (`JSON`) and `_metaTruncated` (`Boolean`) fields to each single-primary-key parent table through the [computed-column](/BifrostQL/concepts/computed-columns-and-validation/) provider pipeline.

For each page of parent rows, BifrostQL collects the parents' primary keys, runs a batched `WHERE fk IN (...)` query against the meta table (chunked at 500 keys per statement), and returns each row's attributes as a JSON object.

Both `_meta` and `_metaTruncated` run through the meta table's full read chain: tenant filters and row-scope filters apply to the meta query, column read guards check `eav-key` and `eav-value` (a denied column aborts the query), column filter guards check `eav-fk`, and field-encryption read projection decrypts encrypted columns before serializing into `_meta`. A row-scope filter on the meta table that requires a relationship join is rejected with an execution error.

*Maintainer note:* `EavConfigCollector` reads the table metadata at model build, `ComputedColumnConfigCollector.AddEavMeta` attaches the fields, and `EavMetaProvider` and `EavMetaTruncatedProvider` (both `IBatchComputedColumnProvider` implementations) execute the batched reads.

## Scope & limits

- **Read-only, single-primary-key parents only:** `_meta` and `_metaTruncated` are emitted only on parent tables with a single-column primary key. On composite-PK or keyless parent tables, both fields are omitted from the GraphQL schema (selecting `_meta` fails schema validation rather than returning `null`). To create, update, or delete attributes, use the meta table's own GraphQL mutations (`insert`, `update`, `upsert`, `delete`, or `<table>_batch`; see [Mutations](/BifrostQL/guides/mutations/)).
- **Batched queries per page:** Parent keys are queried in chunks of 500 per `WHERE fk IN (...)` query, rather than one query per parent row.
- **Attribute cap and ordering:** Each parent returns at most `max-query-rows - 1` attributes (9,999 by default, based on the default `max-query-rows` of 10,000), ordered by attribute key and then by the meta table's primary key. Attributes beyond the cap are not read.
- **`_metaTruncated` and query count:** `_metaTruncated` is `true` when a parent has more matching attribute rows than the cap and `false` when `_meta` is complete. `_meta` reserves no key, so every attribute key reads back as data. Because `_metaTruncated` counts rows in its own `GROUP BY` query, selecting both `_meta` and `_metaTruncated` queries the meta table twice per page.
- **Empty sets, duplicate keys, and `NULL`s:** A parent row with no matching attributes returns `{}`. Rows with a `NULL` or empty attribute key are skipped. A `NULL` attribute value serializes as JSON `null`. When a parent has multiple rows with the same attribute key within the cap window, the last row in key and meta-table primary-key order wins in the `_meta` object, and every duplicate row still counts toward the per-parent cap.
- **Value types in `_meta`:** Each attribute value uses the JSON type matching the database column's read CLR type: strings emit as JSON strings (so text columns such as WordPress `meta_value` always produce strings, even for numeric text), booleans as JSON booleans, integers/decimals/finite floats as JSON numbers, `NULL` as `null`, and other values (including non-finite floats) as strings.
- **Opaque to SQL:** You cannot filter or sort by an attribute inside `_meta`. Filtering by attribute is not supported; if you need attribute filtering or sorting, model the attributes as table columns or query the meta table directly.

## Related

- [Automatic Application Schema Detection](/BifrostQL/concepts/app-schema-detection/)
- [GraphQL API for a WordPress Database](/BifrostQL/guides/wordpress/)
- [SQL Computed Columns in GraphQL](/BifrostQL/concepts/computed-columns-and-validation/)
- [Metadata Key Reference: EAV](/BifrostQL/reference/metadata-keys/#eav)
- [Configuration Reference: EAV, file, and storage metadata](/BifrostQL/reference/configuration/#eav-file-and-storage-metadata)
