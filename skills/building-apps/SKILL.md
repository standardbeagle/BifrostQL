---
name: building-apps-on-bifrostql
description: How to design and build a product on BifrostQL. BifrostQL is the app's backend (schema + metadata), not a library under one. Use when writing a spec, plan, task or code for any application that uses BifrostQL, @bifrostql/react, or a BifrostQL host — before designing any API, service layer, resolver, server operation or data-access code.
---

# Building an app on BifrostQL

Read the public guide first: `site/src/content/docs/guides/building-apps.mdx`
(https://dev.standardbeagle.com/BifrostQL/guides/building-apps/). This skill is the short form for agents.

## The model

BifrostQL is the backend. It is like Hasura plus gRPC, OData, pgwire, MCP and S3 front doors, with less
manual configuration. An app's backend is **its database schema plus BifrostQL metadata**. The UI uses
`@bifrostql/react` (high-level hooks: policy-aware tables, validated writes, batch writes in one
transaction).

`SKILLS.md` and `AGENTS.md` in this repo are for people changing BifrostQL itself. Their filter
transformers, resolvers, mutation transformers and server operations are BifrostQL's internals and
integration points, not how an app is built.

## Rules for any app on BifrostQL

1. **No application API code.** No controllers, REST routes, resolvers, server operations
   (`IBifrostOperation`), mutation transformers or hooks holding product logic, no service or
   data-access layer. The host's `Program.cs` is configuration.
2. **Order of preference** for every product rule:
   1. a metadata line (check `reference/configuration.md`, `reference/metadata-keys*`, and
      `src/BifrostQL.Abstractions/Model/MetadataKeys.cs`; never invent a key);
   2. schema and SQL: a constraint, a view (published like a table), a generated column, a SQL function or
      trigger for an integrity rule, a `pg_cron` job for time-based work;
   3. a **BifrostQL gap**: a generic feature (a metadata key or module) added to BifrostQL. Name the
      behaviour, the rule needing it, why config cannot do it today (cite the file), and the smallest
      generic feature.
3. **Find gaps while designing.** A spec or plan for an app lists its BifrostQL gaps; they are built in
   BifrostQL before the app's build starts. The app never works around one in its own code.
4. **Use what ships.** Tenancy (`tenant-filter`, `auto-filter`, the org model), authentication (local,
   OIDC, JWT), authorization (`policy-*`, `read-requires`, `write-requires`, masking), state machines
   (`state-column`, `transitions`), approvals, deferred effects, computed columns (own-row only; a view
   for cross-row figures), validation (`required`, `min`, `max`, `pattern`, `enum`, lengths), soft delete,
   audit columns, change history, outbox events, file storage, search, aggregates, hosted SPA.
5. **Validation is metadata, applied at every boundary.** Declare field rules once as metadata; the
   server enforces them on every write path and publishes them per column in `_dbSchema` for clients.
   No hand-written validation in forms, screens or services. In `@bifrostql/react`, pass the write hooks
   the `validate` option so they check the published rules before sending; `BifrostTable` checks inline
   edits by default; a custom form calls `validateRow(rules, row, mode)` with `usePolicy(table).rules`.
   A client boundary outside these that cannot apply the rules is a BifrostQL gap, not app code.
6. **Build the data layer whole and first.** All tables, views, functions, jobs and metadata in one pass,
   with tests that sign in as each role and check reads and writes per table and sensitive column.
   Planning cuts work by layer (data layer, components, generic screens, bespoke screens), not by user
   story.
7. **Generate the UI that repeats.** Data grids are `BifrostTable` (from `@bifrostql/react`) themed with
   the app's design tokens (`ThemeTokens`, `table-theme.ts`): about 100 lines of JSX per grid, mostly
   column and action settings. Forms and detail screens are generic components over `_dbSchema` and the
   hooks, configured per table. Hand-write only screens that are really different.

## Reviewing work on an app

A finding is a blocker when the change adds API code, works around a BifrostQL gap in the app, hand-writes
a screen a generic one would serve, or enforces in SQL triggers an authorization rule that belongs in
policy metadata (it should be listed as a gap instead).
