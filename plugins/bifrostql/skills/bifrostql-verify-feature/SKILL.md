---
name: bifrostql-verify-feature
description: "Verify whether BifrostQL supports a feature, option, metadata key, filter operator or error code, and in which version, without reading BifrostQL's source. Use when: checking a BifrostQL capability before planning or speccing work, confirming a metadata key or host option exists and where it applies, deciding if a behaviour shipped in the package version a project uses, or resolving a disagreement between a guide and observed behaviour."
---

# Verify a BifrostQL feature

Answer "does BifrostQL do X, and how exactly?" from sources that are checked against the code, in
this order. Stop at the first one that settles it, and cite it in your answer.

## 1. The project's own running schema (strongest)

For anything about the GraphQL contract, the project's live schema is the answer for *that*
database, because BifrostQL generates the schema from the database plus its metadata.

- `bifrost schema --config bifrostql.json` (or `--connection-string "…"`) prints the SDL the host
  would serve, metadata rules included. Install the CLI with `dotnet tool install -g BifrostQL.Tool`.
  Add `--json` for `{success, tableCount, sdl}`.
- On a running endpoint, standard GraphQL introspection gives the same, and the root field
  `_dbSchema` describes tables and columns as the calling identity sees them (it is filtered by the
  caller's grants, so two identities can get different answers).
- `bifrost config-validate --config bifrostql.json` checks metadata rules with the same validator
  model load uses. An unknown or mistyped key is an error, not a warning.

## 2. The generated reference pages (checked in CI)

These pages are regenerated from the code and a test fails when they drift, so treat them as
authoritative for the version they were built from:

| Question | Page |
|---|---|
| Fields per table, filter operators, paging, limits, `extensions.code` values | [GraphQL API Contract](https://dev.standardbeagle.com/BifrostQL/reference/graphql-api/) |
| What the full SDL looks like for a small database | [Sample Generated Schema](https://dev.standardbeagle.com/BifrostQL/reference/graphql-sample-schema/) |
| Does metadata key K exist, at which scope (model / table / column) | [Metadata Key Reference](https://dev.standardbeagle.com/BifrostQL/reference/metadata-keys/) |
| Host registration methods, options classes, defaults | [Host Options Reference](https://dev.standardbeagle.com/BifrostQL/reference/host-options/) |

## 3. Guides and concepts (hand-written)

Guides explain behaviour and intent but are not regenerated. When a guide and a generated page
disagree, the generated page wins; say so in your answer.

## 4. Which version has it

The site tracks `main`. Check the [Changelog](https://dev.standardbeagle.com/BifrostQL/reference/changelog/):

- Entries under **Unreleased** are not on NuGet yet.
- Each released section is headed by its git tag and names its NuGet build. NuGet versions are
  `0.5.<CI run number>` from `v0.5.0` on and `0.4.<CI run number>` before, so the NuGet
  number does not match the tag (tag `v0.4.28` is NuGet `0.4.740`). Map the project's `BifrostQL.*` package version to a tag with the **Versions** table.
- Upgrading across several builds means reading every section in between: breaking and
  behaviour-change steps accumulate.

## Reporting

State the answer, the source you used (live schema, generated page, guide, changelog section),
and the version boundary if it matters. If none of the sources settles it, say that plainly and
name what would (for example, running `bifrost schema` against the project's database) rather
than inferring from source code.
