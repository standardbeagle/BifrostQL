---
title: BifrostQL _dbSchema Introspection & Grants Reference
description: "Complete GraphQL reference for _dbSchema, _grants, and _policyGrants: per-caller visibility projection, table and column fields, joins, and indexes."
---

`_dbSchema` is the schema-introspection root field that client tools and the shipped editor render from. It answers per caller: the model is projected through the same policy evaluator the data path enforces before anything is described, so the response never names a table or refused column the caller may not read.

```graphql
query {
  _dbSchema(graphQlName: "members") {
    graphQlName
    allowedActions
    columns { graphQlName readable writable }
  }
  _grants
  _policyGrants
}
```

## Root query fields

Four root fields on `database` describe the schema, effective grants, and server limits:

| Field | Return type | Behaviour |
|---|---|---|
| `_dbSchema(graphQlName: String)` | `[dbTableSchema!]!` | Returns the tables visible to the caller. Omit `graphQlName` (or pass `null`) to return every visible table that has at least one visible column. When `graphQlName` is supplied, it matches `dbTableSchema.graphQlName` case-sensitively; a table that does not exist, that the caller may not read, or that has no visible columns returns `[]`. |
| `_grants` | `[String!]!` | The caller's own grant set: the case-insensitive union of roles and permissions from the request's user context, sorted case-insensitively. An unauthenticated caller receives `[]`. |
| `_policyGrants` | `[String!]!` | Every grant name referenced anywhere in the model's policy metadata — `policy-actions` brackets, `policy-read-deny-roles`, `policy-write-deny-roles`, `policy-row-scope-roles`, `policy-row-scope-exempt`, `policy-write-scope-exempt`, column `read-requires` / `write-requires`, and the model's `policy-extra-grants` — de-duplicated and sorted case-insensitively. Lists grant names only, never which caller holds them. |
| `_maxQueryRows` | `Int!` | The model's row ceiling (`max-query-rows`, default `10000`), shared across all callers. Paging and grouping clients use it to size windows (for example requesting `min(want, ceiling - 1) + 1` rows) so a cap+1 sentinel stays under the ceiling. |

## Per-caller projection

`_dbSchema` projects the loaded model through the caller's roles and permissions:

- **Table visibility.** A table the caller may not read is omitted from the result. Querying `_dbSchema(graphQlName: "x")` for a table the caller may not read returns `[]`, identical to a table that does not exist. A table whose read policy fails to evaluate is omitted fail-closed for every caller, admins included.
- **Tables with no visible columns.** A table the caller may read that has zero readable columns is also omitted, because nothing on it is selectable and `labelColumn` is non-null (`String!`). A table whose readable columns are all `visibility: hidden` is omitted the same way.
- **Column visibility and masking.** Columns marked `visibility: hidden` and blind-index target columns are omitted from `columns` for every caller, admins included, and are never named as `labelColumn`, because they are not fields of the generated GraphQL type. For policy-gated columns, visibility depends on the resolved read disposition from [`policy-read-deny`, `read-requires`, and `deny-mode`](/BifrostQL/reference/metadata-keys/#policy):

| Resolved read disposition | Metadata source | Presence in `columns` | `readable` | Selection behaviour |
|---|---|---|---|---|
| `allow` | No restriction, or caller holds a required grant / admin role | Listed | `true` | Returns the stored value. |
| `null` (mask) | `read-requires` (default `deny-mode: null`), or `policy-read-deny` with `deny-mode: null` | Listed | `false` | Selection succeeds with the value nulled; filters, sorts, and aggregates still refuse the column. |
| `refuse` | `policy-read-deny` (default `deny-mode: refuse`), or `read-requires` with `deny-mode: refuse` | Omitted | — | Selection fails with `ACCESS_DENIED`. |

- **Primary keys and indexes.** `primaryKeys` omits any key column the caller cannot see. `indexes` omits any index whose key includes a column not visible to the caller, so a partial column list is never advertised as a usable sort path.
- **Relationships.** A foreign-key link (`singleJoins` / `multiJoins`) is emitted only when both end tables and all key columns of the link are visible; a polymorphic link also needs its discriminator column (`polymorphicTypeColumn`) to be visible. A foreign key that turns its column into a [lookup-table enum](/BifrostQL/concepts/lookup-table-enums/#fk-navigation-is-suppressed) is not listed in `singleJoins`, matching the GraphQL type, which has no navigation field for it. A many-to-many bridge (`manyToManyJoins`) is emitted only when the source, junction, and target tables and all four link columns are visible.
- **Raw metadata.** Table and column `metadata` returns the full metadata bag only to admin callers. Non-admin callers receive only the `display-format` and `display-format-preview` entries, plus a column's `label` and a table's `title` and `concurrency-token`, when present (or `[]` when none is set), stripping all other keys including `policy-*` rules. The `concurrency-token` entry names the column an [update must send back](/BifrostQL/guides/mutations/#optimistic-concurrency), and a caller gets it only when their reads return that column; in versions up to NuGet `0.4.1326` only admin callers get it. A table's `label` stays admin-only: it names the label column, which may be one the caller cannot read, so read `labelColumn` instead.
- **Admin identity and unauthenticated callers.** A caller counts as admin only when holding the role named in `:root { policy-admin-role: <role> }` (see [The admin role](/BifrostQL/guides/authorization/#the-admin-role)). When `policy-admin-role` is unset, no external caller is an admin, even if their token carries a role named `admin`. An unauthenticated caller (including requests on an endpoint with `DisableAuth: true`) is evaluated as an anonymous identity with no grants (`_grants` returns `[]`): tables with no policy metadata remain unrestricted (unless `:root { policy-default: deny }` is set), while policy-bearing tables apply their rules against an empty grant set.

:::note[Changed in 0.4.19]
Per-caller projection of `_dbSchema`, the `allowedActions`, `readable`, and `writable` fields, the `_grants` and `_policyGrants` root fields, and stripping non-`display-format` entries from `metadata` for non-admin callers shipped in `0.4.19` (NuGet `0.4.685`). Non-admin consumers that previously read raw table or column `metadata` should read the typed fields on `dbTableSchema` and `dbColumnSchema` instead.
:::

## dbTableSchema fields

| Field | Type | Meaning |
|---|---|---|
| `schema` | `String!` | Database schema name of the table. |
| `dbName` | `String!` | Database table name. |
| `graphQlName` | `String!` | GraphQL type and root query field name for the table. |
| `primaryKeys` | `[String!]` | GraphQL names of the table's primary-key columns that are visible to the caller. |
| `labelColumn` | `String!` | GraphQL name of the column used to label a row. Resolved in order: table metadata `label`; if the table has a primary key, the first non-PK column named `name`, `title`, `label`, or `display_name`, else the first non-PK text column (any engine's spelling) that identifies a row: one whose name says so (`full_name`, `email`, `sku`, `order_number`, `reference`, ...), one with a unique constraint or unique single-column index, or, in a lookup table, any text column. A text column that repeats across rows, such as `orders.status`, is never the label. Otherwise the row is named by its key: the caller's first visible key column, else its first visible column. A label column that is not visible to the caller or is `visibility: hidden` falls back the same way. |
| `isEditable` | `Boolean!` | Compatibility field: `true` when the table has at least one primary-key column. For what the caller may do, read `allowedActions`. |
| `allowedActions` | `[String!]!` | Subset of `read`, `create`, `update`, `delete` (in that order) that the caller may perform, resolved via the policy evaluator. When a table's policy lists any actions, an omitted action is absent for everyone, admins included. A write the server's own database login holds no grant for (`INSERT`, `UPDATE` or `DELETE`, read once at model load) is absent for every caller, admins included: a `SELECT`-only login gets `["read"]`. When the server cannot read the login's grants, only the policy applies. Presentation only: the database still refuses the write. |
| `metadata` | `[dbMetadataSchema!]!` | Table metadata pairs. Admin callers receive the full bag; non-admin callers receive only `display-format`, `display-format-preview` and `title` when set, and `concurrency-token` when they may read the column it names, otherwise `[]`. The table's `label` is admin-only; `labelColumn` carries the resolved label column. |
| `multiJoins` | `[dbJoinSchema!]!` | Visible one-to-many (parent-to-child) links originating from this table. |
| `singleJoins` | `[dbJoinSchema!]!` | Visible many-to-one (child-to-parent) links originating from this table. |
| `manyToManyJoins` | `[dbManyToManyJoinSchema!]!` | Visible many-to-many bridges originating from this table. |
| `columns` | `[dbColumnSchema!]!` | Columns visible to the caller, in table order. |
| `indexes` | `[dbIndexSchema!]!` | Table indexes whose key columns are all visible to the caller. |

## dbColumnSchema fields

| Field | Type | Meaning |
|---|---|---|
| `dbName` | `String!` | Database column name. |
| `graphQlName` | `String!` | GraphQL field name. |
| `readable` | `Boolean!` | `true` when the caller may read the column's values; `false` when the column is masked (`deny-mode: null`), meaning selection succeeds with `null`. Refused columns (`deny-mode: refuse`) are omitted from `columns`. |
| `writable` | `Boolean!` | `writable` is `false` when the caller may not write the column (`write-requires` grant unmet, or `policy-write-deny` applies), or when only the server fills the column, which is whenever `isReadOnly` is `true` (an identity, computed, or auto-populated column). In that case, `writable` is `false` for every caller, including admins. Column-level only; table-level write actions are reported by `allowedActions`. |
| `paramType` | `String!` | GraphQL type string for the column's effective data type, including `!` when non-null (for example `Int!`, `String`, `DateTime!`). |
| `dbType` | `String!` | Raw database column data type name. |
| `isNullable` | `Boolean!` | `true` when the database column permits `NULL`. |
| `isReadOnly` | `Boolean!` | `true` when the caller can never write a value to the column: an identity, a computed/generated column, or one that carries an auto-populate marker (`created-on`, `created-by`, `updated-on`, `updated-by`, `deleted-on`, `deleted-by`). A primary key that is none of these is `false`: an insert supplies it. Read `isPrimaryKey` to tell a key, which an update cannot change. |
| `isPrimaryKey` | `Boolean!` | `true` when the column is part of the primary key. |
| `isUnique` | `Boolean!` | `true` when the column has a unique constraint. |
| `isIdentity` | `Boolean!` | `true` when the database auto-generates identity or auto-increment values for the column. |
| `isCreatedOnColumn` | `Boolean!` | `true` when column metadata sets `populate: created-on`. |
| `isCreatedByColumn` | `Boolean!` | `true` when column metadata sets `populate: created-by`. |
| `isUpdatedOnColumn` | `Boolean!` | `true` when column metadata sets `populate: updated-on`. |
| `isUpdatedByColumn` | `Boolean!` | `true` when column metadata sets `populate: updated-by`. |
| `isDeletedOnColumn` | `Boolean!` | `true` when column metadata sets `populate: deleted-on`. |
| `isDeletedColumn` | `Boolean!` | `true` when column metadata sets `populate: deleted-by`. |
| `isLargeValue` | `Boolean!` | Dialect-decided LOB indicator: `true` for large-object types (such as `blob`, `bytea`, `varbinary(max)`, `nvarchar(max)`, SQL Server or MySQL `text`) that clients should fetch on demand; `false` for ordinary string types (such as PostgreSQL `text` and SQLite `TEXT`). |
| `maxLength` | `Int` | Maximum character length: the column's `maxlength` metadata when set (binary columns included), otherwise the schema's character length for non-binary columns; `null` for a binary or unbounded column with no `maxlength` metadata. |
| `minLength` | `Int` | Minimum character length from `minlength` metadata. |
| `lengthUnit` | `String!` | What `maxLength` and `minLength` count, as the database enforces the column's length: `codePoints` on MySQL, PostgreSQL and SQLite (characters); `utf16CodeUnits` on SQL Server `nchar`/`nvarchar` and on `char`/`varchar` with a single-byte code page (an emoji counts two); `utf8Bytes` on SQL Server `char`/`varchar` under a `_UTF8` collation. Server validation counts a value the same way, and `@bifrostql/react`'s `textLength` does too. |
| `min` | `String` | Minimum bound as a string (numeric or ISO date). Uses `min` metadata when set; for non-time-only temporal columns without declared `min`, falls back to the dialect's storable minimum formatted as `yyyy-MM-dd`. |
| `max` | `String` | Maximum bound as a string (numeric or ISO date). Uses `max` metadata when set; for non-time-only temporal columns without declared `max`, falls back to the dialect's storable maximum formatted as `yyyy-MM-dd`. |
| `step` | `String` | Numeric step increment from `step` metadata. |
| `required` | `Boolean!` | `true` when `required` metadata is enabled, or when the column is `NOT NULL` with no database default, not identity, not computed, and not auto-populated. |
| `precision` | `Float` | Declared numeric precision for exact numeric columns (`decimal` / `numeric`) from the schema. |
| `scale` | `Float` | Declared numeric scale paired with `precision`. |
| `pattern` | `String` | Regular expression from `pattern` metadata. |
| `patternMessage` | `String` | Validation message from `pattern-message` metadata, falling back to `title` metadata. Server validation refuses a pattern failure with the same text. |
| `inputType` | `String` | HTML5 input type override from `input-type` metadata. |
| `defaultValue` | `String` | Default value text from column `default` metadata. |
| `enumValues` | `[String!]` | Trimmed list of allowed values from `enum-values` metadata. Server validation refuses a write of any other value with `<field> must be one of: <values>.` |
| `enumLabels` | `[String!]` | Trimmed display labels from `enum-labels` metadata, one per `enumValues` entry in the same order; `null` when unset. Model load refuses `enum-labels` without `enum-values` or with a different count. |
| `metadata` | `[dbMetadataSchema!]!` | Column metadata pairs. Admin callers receive the full bag; non-admin callers receive only `display-format`, `display-format-preview` and `label` when set, otherwise `[]`. Use `label` as the column's heading in generated lists, forms and exports. |

## dbJoinSchema fields

Used for both `multiJoins` and `singleJoins` on `dbTableSchema`:

| Field | Type | Meaning |
|---|---|---|
| `name` | `String!` | Internal relationship identifier. |
| `fieldName` | `String!` | GraphQL field name on the source table type that navigates this link. |
| `sourceColumnNames` | `[String!]!` | GraphQL names of the source table's key columns participating in the join. |
| `destinationTable` | `String!` | GraphQL name of the target table. |
| `destinationColumnNames` | `[String!]!` | GraphQL names of the destination table's key columns participating in the join. |
| `relationshipKind` | `String!` | How the link was established: `"foreign-key"`, `"name-based"`, or `"polymorphic"`. |
| `onDelete` | `String` | The database foreign key's ON DELETE rule: `"CASCADE"`, `"SET NULL"`, `"SET DEFAULT"`, `"RESTRICT"` or `"NO ACTION"`, the same spelling on every engine. `null` for a name-based or polymorphic link, a key declared in metadata, or when the database did not report it. |
| `metadata` | `[dbMetadataSchema!]!` | Always an empty list: a join carries no metadata pairs. |
| `isPolymorphic` | `Boolean` | `true` when the link carries a polymorphic discriminator predicate, `false` otherwise. |
| `polymorphicTypeColumn` | `String` | GraphQL name of the discriminator column on polymorphic links; `null` otherwise. |
| `polymorphicTypeValue` | `String` | Discriminator value matched by this link on polymorphic links; `null` otherwise. |

## dbManyToManyJoinSchema fields

| Field | Type | Meaning |
|---|---|---|
| `name` | `String!` | GraphQL name of the junction table. |
| `targetTable` | `String!` | GraphQL name of the target table. |
| `junctionTable` | `String!` | GraphQL name of the junction table. |
| `junctionTargetField` | `String!` | Single-join field name on the junction type that resolves the target row. |
| `sourceColumnNames` | `[String!]!` | GraphQL name of the source table's key column. |
| `junctionSourceColumnNames` | `[String!]!` | GraphQL name of the junction column referencing the source table. |
| `junctionTargetColumnNames` | `[String!]!` | GraphQL name of the junction column referencing the target table. |
| `targetColumnNames` | `[String!]!` | GraphQL name of the target table's key column. |
| `hasPayload` | `Boolean!` | `true` when the junction table has columns beyond its primary key and the two foreign-key columns. |

## dbIndexSchema fields

| Field | Type | Meaning |
|---|---|---|
| `name` | `String!` | Index name from the database catalog. |
| `isUnique` | `Boolean!` | `true` when the index enforces uniqueness (includes primary-key indexes). |
| `isClustered` | `Boolean!` | `true` when the index defines physical row order (such as a SQL Server clustered index or InnoDB primary key). |
| `isPrimaryKey` | `Boolean!` | `true` when the index backs the table's primary-key constraint. |
| `columns` | `[String!]!` | GraphQL names of the index key columns in index-key order (leading column first; included/covering columns are not listed). |

## dbMetadataSchema fields

| Field | Type | Meaning |
|---|---|---|
| `key` | `String!` | Metadata key name. |
| `value` | `String!` | Metadata value as a string. |

## Examples

### Admin vs. restricted caller

Suppose `main.members` is a SQLite table whose `id` is an `INTEGER PRIMARY KEY`, so the server fills it, and has:

- `:root { policy-admin-role: admin }`
- `main.members { policy-actions: read, update[members.manage] }`
- `main.members.cost_rate { read-requires: rates.view_cost; write-requires: members.manage }`
- `main.members.joined_at { display-format: date }`

Running this query:

```graphql
query {
  _dbSchema(graphQlName: "members") {
    graphQlName
    allowedActions
    metadata { key value }
    columns {
      graphQlName
      readable
      writable
      metadata { key value }
    }
  }
  _grants
  _policyGrants
}
```

A restricted caller holding only the `member` role sees `allowedActions: ["read"]`, `cost_rate` listed with `readable: false` and `writable: false`, an empty table `metadata` list, and only `display-format` on `joined_at`:

```json
{
  "data": {
    "_dbSchema": [
      {
        "graphQlName": "members",
        "allowedActions": ["read"],
        "metadata": [],
        "columns": [
          { "graphQlName": "id", "readable": true, "writable": false, "metadata": [] },
          { "graphQlName": "name", "readable": true, "writable": true, "metadata": [] },
          { "graphQlName": "cost_rate", "readable": false, "writable": false, "metadata": [] },
          {
            "graphQlName": "joined_at",
            "readable": true,
            "writable": true,
            "metadata": [{ "key": "display-format", "value": "date" }]
          }
        ]
      }
    ],
    "_grants": ["member"],
    "_policyGrants": ["members.manage", "rates.view_cost"]
  }
}
```

An admin caller holding the configured `policy-admin-role` (`admin`) sees every declared action, `readable: true` and `writable: true` on `cost_rate`, and the raw metadata pairs including the `policy-*` and `*-requires` keys:

```json
{
  "data": {
    "_dbSchema": [
      {
        "graphQlName": "members",
        "allowedActions": ["read", "update"],
        "metadata": [
          { "key": "policy-actions", "value": "read, update[members.manage]" },
          { "key": "policy-admin-role", "value": "admin" }
        ],
        "columns": [
          { "graphQlName": "id", "readable": true, "writable": false, "metadata": [] },
          { "graphQlName": "name", "readable": true, "writable": true, "metadata": [] },
          {
            "graphQlName": "cost_rate",
            "readable": true,
            "writable": true,
            "metadata": [
              { "key": "read-requires", "value": "rates.view_cost" },
              { "key": "write-requires", "value": "members.manage" }
            ]
          },
          {
            "graphQlName": "joined_at",
            "readable": true,
            "writable": true,
            "metadata": [{ "key": "display-format", "value": "date" }]
          }
        ]
      }
    ],
    "_grants": ["admin"],
    "_policyGrants": ["members.manage", "rates.view_cost"]
  }
}
```

### List every visible table and the row ceiling

Omit `graphQlName` to fetch every table the caller may read alongside `_maxQueryRows`:

```graphql
query {
  _maxQueryRows
  _dbSchema {
    schema
    graphQlName
    labelColumn
    primaryKeys
    allowedActions
    indexes { name isClustered columns }
  }
}
```

## Related

- [BifrostQL Authorization: Row Scope and Column Permissions](/BifrostQL/guides/authorization/) — policy keys, `policy-admin-role`, `deny-mode`, and `_can`.
- [Authentication: Local Login, MFA, OIDC, and JWT](/BifrostQL/guides/authentication/) — how caller roles and permissions populate `_grants`.
- [GraphQL API Contract](/BifrostQL/reference/graphql-api/) — generated query/mutation contract, limits (`_maxQueryRows`), and error codes.
- [Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/) — full generated SDL including `dbTableSchema` and its nested types.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#policy) — complete allow-list of policy, UI, and validation metadata keys.
