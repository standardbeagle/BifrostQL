---
title: "Building an App on BifrostQL"
description: "BifrostQL is your app's backend: the schema plus metadata. How to build a product with no API code, what to reach for first, and what to do when something is missing."
---

BifrostQL is the backend, not a library under one. Think of it as Hasura plus the other front doors
(gRPC, OData, pgwire, MCP, S3, LDAP) with less manual configuration: point it at a database and the API
exists. Your product's backend is **the database schema plus BifrostQL metadata**. The browser talks to it
through `@bifrostql/react`, whose hooks handle reads, policy-aware tables, validated writes and batch
writes in one transaction.

So when you build an app on BifrostQL, you write:

1. **The schema**: tables, keys, constraints, views for derived figures, and SQL functions or triggers for
   integrity rules a constraint cannot state.
2. **Metadata**: the rule lines that turn the schema into a product: tenancy, authorization, state
   machines, computed columns, validation, soft delete, audit columns, history, events.
3. **The UI**: React with `@bifrostql/react`.

You do not write an API. No controllers, no resolvers, no service layer, no hand-written GraphQL
operations, no data-access code.

## Reach for these, in this order

1. **Metadata.** Most product rules are one line. Check the
   [configuration reference](/BifrostQL/reference/configuration/) and the
   [metadata keys](/BifrostQL/reference/metadata-keys/) before anything else.
2. **Schema and SQL.** A constraint, a view, a generated column, a SQL function or trigger for an
   integrity rule, a scheduled job (`pg_cron`) for time-based work. BifrostQL publishes views like tables.
3. **A new BifrostQL feature.** If a behaviour cannot be met with metadata and SQL, the missing piece is
   a generic BifrostQL capability (usually a metadata key or module). Add it to BifrostQL, or file it, and
   use it from metadata. Find these gaps while you design, before you build.
4. **Never application code around a gap.** [Server operations](/BifrostQL/guides/server-operations/),
   [mutation hooks](/BifrostQL/guides/mutation-hooks/) and the
   [extension points](/BifrostQL/guides/extensibility/) exist for integrations and for BifrostQL's own
   modules. An app that uses them to hold product logic is rebuilding the backend BifrostQL already is.

## What is already there

| You need | Use | Guide |
|---|---|---|
| A CRUD API for every table, with relations, filters, sorting, pagination | nothing: generated from the schema | [Schema generation](/BifrostQL/concepts/schema-generation/), [Queries](/BifrostQL/guides/queries/), [Joins](/BifrostQL/guides/joins/) |
| Writes, upserts, batch and graph saves in one transaction | generated mutations, `<table>_batch` | [Mutations](/BifrostQL/guides/mutations/) |
| Totals, group-by, rollups | aggregate queries, or a view | [Aggregate queries](/BifrostQL/guides/aggregate-queries/) |
| Multi-tenant isolation | `tenant-filter`, `auto-filter`, the org model | [Multi-tenant org model](/BifrostQL/guides/org-model/), [Modules](/BifrostQL/guides/modules/) |
| Sign-in | local login, OIDC, JWT | [Authentication](/BifrostQL/guides/authentication/) |
| Who may read or write which tables, rows and columns | `policy-*`, `read-requires`, `write-requires`, masking | [Authorization](/BifrostQL/guides/authorization/), [Field encryption and masking](/BifrostQL/concepts/field-encryption/) |
| Lifecycles (draft → submitted → locked) with role-gated transitions | `state-column`, `transitions` | [State machines](/BifrostQL/guides/state-machines/) |
| Approvals, undo windows | approval and deferred-effect metadata | [Approval workflows](/BifrostQL/guides/approval-workflows/), [Deferred effects](/BifrostQL/guides/deferred-effects/) |
| Per-row derived values | `computed-sql`, `computed-expr` (a value from the row's own columns); for values across rows, a view | [Computed columns and validation](/BifrostQL/concepts/computed-columns-and-validation/) |
| Field validation, declared once and applied at every boundary | `required`, `min`, `max`, `min-length`, `max-length`, `pattern`, `enum` (plus what the column type implies: length, precision, nullability) | [Computed columns and validation](/BifrostQL/concepts/computed-columns-and-validation/) |
| Archive instead of delete | `soft-delete` | [Modules](/BifrostQL/guides/modules/) |
| Who changed what | audit columns (`created-by`, `updated-on`, …), change history | [Recording change history](/BifrostQL/guides/change-history/) |
| Events to other systems | transactional outbox, webhooks, NATS | [Emitting change events](/BifrostQL/guides/cdc-events/) |
| Files | file storage metadata | [File storage](/BifrostQL/guides/file-storage/) |
| Search | full-text search metadata | [Full-text search](/BifrostQL/guides/full-text-search/) |
| Retention, erasure, compliance | retention metadata | [Retention](/BifrostQL/guides/retention/), [Compliance controls](/BifrostQL/guides/compliance-controls/) |
| Serving the SPA from the same host | `UseBifrostSpa` | [Hosted SPA](/BifrostQL/guides/hosted-spa/) |
| BI tools, other services, agents | pgwire, gRPC, OData, MCP, S3 | [Protocol adapters](/BifrostQL/concepts/protocol-adapters/) |

## Validation lives in metadata

Declare each field's rules once, as metadata. BifrostQL derives the effective rules from that metadata and
the column's type, enforces them on every write whatever the door (GraphQL, batch, import, every protocol
adapter, since all share one write pipeline), and publishes the same rules per column in `_dbSchema`
(`required`, `minLength`, `maxLength`, `min`, `max`, `step`, `pattern`, `patternMessage`, `precision`,
`scale`, `enumValues`) so a client checks exactly what the server will refuse. `@bifrostql/react` applies
them before sending: `validateRow(rules, row, mode)` for any form, `validate` on the write hooks, and
`BifrostTable` editing, each answering with the server's sentence per field ([Validate before
sending](/BifrostQL/guides/react-hooks/#validate-before-sending)). Never write a validation rule by hand
in a form, a screen or a service: change the metadata and every boundary follows.

## The UI: `@bifrostql/react`

The [React hooks](/BifrostQL/guides/react-hooks/) are high level. A screen states what it shows; the hooks
do the rest:

- `useBifrostQuery` and `useBifrostInfinite` read tables with declarative filters, sorting and paging.
- `useBifrostTable` is a whole headless table: sorting, filters, paging, selection, aggregates, URL state
  and inline editing that follows the server's policy (a column the caller may not write is not editable)
  and its validation rules (a cell that breaks one shows the server's sentence and is not saved).
- `useBifrostMutation` and `useBifrostDiff` write with idempotency keys and send only changed fields.
  With `validate` they check the row against the table's `_dbSchema` rules first and refuse it unsent,
  with the server's error and the refusals per field.
- `useBifrostBatch` writes many rows across a document in one transaction.
- `usePolicy` tells the UI what the caller may see and do, so navigation and buttons follow the same
  policy the server enforces.
- `BifrostTable` renders a full data grid from `useBifrostTable`: theming (pass your design tokens),
  inline editing, CSV export and row actions. A grid screen is usually about 100 lines of JSX, most of it
  column and action settings.

Because every screen reads the same schema and metadata (`_dbSchema`), grids are `BifrostTable` with your
theme and per-table settings, and forms and detail screens are best built once as generic components
configured per table, not written screen by screen.

## Designing an app: a checklist

1. Write the schema for the whole product first, with tenancy (`account_id` or `tenant_id` on every tenant
   table).
2. Write the metadata for every table: tenancy, policies, state machines, validation, computed columns,
   soft delete, audit, history.
3. For each product rule, name the line that delivers it: a constraint, a view, a function, or a metadata
   key. A rule with no line is a BifrostQL gap: write it down as a feature for BifrostQL.
4. Build the data layer whole, with tests that sign in as each role and check what it can read and write.
5. Then build the UI on the hooks: generic screens from the schema, hand-written ones only where a screen
   is really different.
