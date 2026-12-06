---
name: bifrostql-client-contract
description: "Plan, spec or write a client against a BifrostQL GraphQL API: queries, paging, filters, sorting, relationships, mutations, batch writes and error handling. Use when: writing a client spec or API integration for a BifrostQL endpoint, generating GraphQL operations or types for a BifrostQL schema, deciding how a client should page, filter or handle errors, or reviewing client code that talks to BifrostQL."
---

# Write a client against BifrostQL

BifrostQL generates its GraphQL schema from the database and its metadata. A client is written
against two things: the **rules** (the same for every BifrostQL API) and the **project's own SDL**
(which tables, columns and modules exist). Never infer either from BifrostQL's source.

## 1. Get the project's schema first

- `bifrost schema --config bifrostql.json` prints the SDL the host serves (install:
  `dotnet tool install -g BifrostQL.Tool`; `--json` gives `{success, tableCount, sdl}`).
- Or run standard introspection against the endpoint. Default path `/graphql`; the host can change
  it with `BifrostQL:Path`.
- Feed that SDL to the codegen the client already uses. Re-run it whenever the database or
  metadata changes: column renames, new tables and metadata such as `soft-delete` change the schema.
- If the host defines [request profiles](https://dev.standardbeagle.com/BifrostQL/guides/profiles/),
  each profile can have its own schema. Introspect with the same `X-BifrostQL-Profile` header
  (or `?profile=`) the client will send, and generate types per profile.
- `_dbSchema` is filtered by the caller's grants, so it describes what *this identity* may see.
  Use it for runtime UI decisions, not for codegen.

## 2. The rules, and where they are checked

Read the [GraphQL API Contract](https://dev.standardbeagle.com/BifrostQL/reference/graphql-api/)
before writing operations. It is generated from the schema generator and checked in CI. The points
clients most often get wrong:

| Topic | Rule |
|---|---|
| Root types | Query root `database`, mutation root `databaseInput`, no subscriptions |
| List shape | `<table>(...)` returns `<table>_paged { data total offset limit }`; `total` counts every row the filter matches |
| Paging | Omitted `limit` returns 100 rows. A `limit` above the row ceiling (default 10,000, `_maxQueryRows` reports it) is clamped, not refused; compare `data` length with `total` to detect more rows. `limit: 0` returns no rows |
| By key | `_primaryKey: ["42"]`: key values as strings, in key-column order (composite keys pass every part) |
| Sorting | `sort: [col_asc, other_desc]`, applied in order |
| Filters | Per-column operators from the contract page, nestable `and` / `or`, and filters on single-row relationships |
| Relationships | `orders.customers` (parent, named after the referenced table) and `customers.orders` (paged child collection with its own `filter` / `limit` / `offset` / `sort`) |
| Writes | One form per call (`insert`, `update`, `upsert`, `delete`, or `sync` / `save` / `delta`). The return depends on the form: `insert` gives the new key, `delete` and `delta` give the affected row count, `update` gives the key (single-column key, `0` if nothing changed) or the count (composite key). Read the row back if you need more |
| Batch | `<table>_batch(actions: [...])` runs in one transaction and returns total rows affected. Each action names exactly one of `insert`, `update`, `delete`, `upsert`, or the batch is refused (`INVALID_BATCH_ACTION`) |
| Idempotency | Tables with `operation-id` metadata take `_operationId` (or an `Idempotency-Key` header; `@bifrostql/binary-client` puts that header in the frame, gRPC reads `idempotency-key` metadata, MCP write tools take `operation_id`); a retry returns the first result. RESP and S3 writes cannot carry one |

The [Sample Generated Schema](https://dev.standardbeagle.com/BifrostQL/reference/graphql-sample-schema/)
shows the complete SDL for a two-table database, with exact input and type names.

## 3. Errors

- Errors arrive as GraphQL `errors[]` entries on HTTP 200. Branch on `extensions.code`, never on
  `message` text.
- The contract page's **Error codes** table is the complete list of BifrostQL codes, with their
  meaning. A constraint failure may also carry `extensions.constraint`.
- Database driver text is never sent to clients in a normal deployment, so a client cannot parse
  it and should not try.
- Profile errors (`Unknown profile 'x'.`, `Profile requires authentication.`, `Profile requires
  an additional role.`, `The requested profile failed to load.`) arrive with no `data` and no
  `extensions.code`. Treat them as configuration or permission errors, not retryable ones.
- Authentication failures happen before GraphQL: an unauthenticated API call (bearer token or JSON
  request) gets HTTP 401.

## 4. Features that depend on metadata

Many arguments and fields exist only when the table's metadata turns them on (`_includeDeleted` with
`soft-delete`, `_search` with `search`, `<table>History` with change history, `_operationId` with
`operation-id`). Check the project's SDL for the field. To learn what a key does, use the
[Metadata Key Reference](https://dev.standardbeagle.com/BifrostQL/reference/metadata-keys/).

## 5. Writing the spec

For each operation the client needs, record: the GraphQL operation text, the table's metadata it
relies on, the paging and limit behaviour, and the `extensions.code` values it handles. Cite the
contract page for rules and the project SDL for names. If a needed field is missing from the SDL,
say which metadata would add it rather than assuming it exists. To check a feature or the version it
shipped in, use the `bifrostql-verify-feature` skill.

Guides with more detail: [Queries](https://dev.standardbeagle.com/BifrostQL/guides/queries/),
[Mutations](https://dev.standardbeagle.com/BifrostQL/guides/mutations/),
[Aggregate Queries](https://dev.standardbeagle.com/BifrostQL/guides/aggregate-queries/),
[Authentication](https://dev.standardbeagle.com/BifrostQL/guides/authentication/).
