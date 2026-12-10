---
title: "Sample Database Schemas for GraphQL Testing"
description: "Eight ready-made SQLite sample schemas ship with the BifrostQL desktop app: blog, CRM, ecommerce, classroom, project tracker, membership, org model and IoT."
---

Eight ready-made database schemas ship inside the BifrostQL desktop app. Each one
creates a populated SQLite database in a few seconds, so you can see generated
queries, joins, and mutations against a realistic shape before pointing BifrostQL
at a database of your own. Use them as reference designs: the CRM schema models
polymorphic notes, and the org model models multi-tenancy.

All eight schemas ship as SQLite DDL and run with `PRAGMA foreign_keys = ON`.

## The schemas

| Schema | Tables | What it models |
|---|---|---|
| `blog` | 6 | Authors, posts, categories, comments, and many-to-many tags |
| `classroom` | 6 | Instructors, courses, students, enrollments, assignments, submissions |
| `crm` | 7 | Sales pipeline: companies, contacts, deals, stages, activities, polymorphic notes, invoices with declared SQL types |
| `ecommerce` | 8 | Categories, products, customers, addresses, orders, order items, reviews, search-to-purchase conversions |
| `project-tracker` | 8 | Workspaces, projects, sections, tasks, labels, multi-assignee assignments |
| `org-model` | 7 | Multi-tenant foundation: tenants, roles, permissions, users, memberships, invitations, audit log |
| `membership-manager` | 16 | Club and association management on the org model: households, members, plans, dues invoices and payments, events, RSVPs, attendance |
| `sqlite-advanced` | 9 + 1 view | IoT sensor telemetry, BLOB attachments, a `GENERATED ALWAYS` column on a `STRICT` table, and a summary view |

`org-model` is the foundation `membership-manager` builds on. Read it first if
you are designing a multi-tenant application; the same shape is documented in the
[multi-tenant organization data model](/BifrostQL/guides/org-model/) guide.

`sqlite-advanced` exists to exercise the schema reader. It carries a
`GENERATED ALWAYS` column on a `STRICT` table (`sensor_readings`), a
`CREATE VIEW` (`sensor_reading_stats`), and an `attachments` table with PNG and
PDF `BLOB` rows, so it is the fastest way to see how BifrostQL surfaces all three.

Once a schema is active, its tables and foreign-key relationships appear directly
on `/graphql` and `/graphiql`. For example, against the `blog` schema you can
query published posts with their author, comments, and many-to-many tags in one
request:

```graphql
{
  posts(limit: 5, filter: { status: { _eq: "published" } }) {
    total
    data {
      post_id
      title
      authors {
        name
      }
      comments(limit: 3) {
        data {
          author_name
          content
        }
      }
      tags {
        data {
          name
        }
      }
    }
  }
}
```

## Seed data

Seed data is separate from the DDL, and how much you get depends on the schema:

| Schema | `sample` seed | `full` seed |
|---|---|---|
| `blog` | yes | yes |
| `classroom` | yes | yes |
| `crm` | yes | yes |
| `ecommerce` | yes | yes |
| `project-tracker` | yes | yes |
| `membership-manager` | yes | — |
| `org-model` | yes | — |
| `sqlite-advanced` | yes | yes |

`sample` seeds load 29 rows for `org-model` and 140–305 rows across tables for
the other seven — enough to read a grid and follow a join. `full` seeds load 2,800–5,305 rows for the five application schemas, with
1,000–2,000 rows in the largest table, and 1,640 rows for `sqlite-advanced`
(1,560 of them sensor readings), which is what you want when testing paging,
grouping, aggregates, or chart cardinality.

A schema with no seed for the size you asked for installs the DDL and says so.
It does not fail.

All eight SQLite DDL files (`<schema>.sql`) and their seed scripts
(`<schema>-seed-<size>.sql`) live under `src/BifrostQL.UI/Schemas/` in the
repository, so you can also load them into a standalone SQLite database outside
the desktop app.

### PostgreSQL variants

`org-model` and `membership-manager` also ship PostgreSQL scripts in
`src/BifrostQL.UI/Schemas/`: `org-model-postgres-seed-sample.sql` and
`membership-manager-postgres-seed-sample.sql`. These are self-contained — DDL and
data in one file — so you run them against a Postgres database yourself with
`psql`, then point BifrostQL at it as an ordinary connection:

```bash
psql "$DATABASE_URL" -f src/BifrostQL.UI/Schemas/org-model-postgres-seed-sample.sql
psql "$DATABASE_URL" -f src/BifrostQL.UI/Schemas/membership-manager-postgres-seed-sample.sql
```

They are not reachable from the desktop app's Quick Start.

## Creating one

The schemas live inside the desktop app as embedded resources. Build it to get a
`bifrostui` binary — see the [desktop database explorer](/BifrostQL/guides/desktop-app/)
guide — or run `./dev-ui.sh` from a repository checkout.

Open the app without a connection string and the Quick Start screen offers a
card for every schema above. Pick one, pick `sample` or `full`, and the app
writes a fresh SQLite file to your OS temp directory named
`bifrost-<schema>-<yyyyMMdd-HHmmss>.db` (UTC timestamp), applies the DDL,
applies the seed, and binds that database as the active connection. Choosing
`full` for a schema without a full seed installs the DDL only. Because the file
lives in the temp directory, treat it as disposable: copy it elsewhere if you
want to keep it, or delete the file directly when you are done.

The cards call `POST /api/database/create-quickstart`, which you can also call
yourself:

```bash
curl -N -X POST http://localhost:5000/api/database/create-quickstart \
  -H 'Content-Type: application/json' \
  -d '{"schema":"membership-manager","dataSize":"sample"}'
```

Request body fields:

- `schema` (required): one of `blog`, `classroom`, `crm`, `ecommerce`,
  `membership-manager`, `org-model`, `project-tracker`, or `sqlite-advanced`.
- `dataSize` (optional, default `"sample"`): `"sample"` or `"full"`.

Invalid values return `400 Bad Request` with a JSON error body:

```json
{"error":"Invalid schema. Must be one of: blog, classroom, crm, ecommerce, membership-manager, org-model, project-tracker, sqlite-advanced"}
```

```json
{"error":"Invalid dataSize. Must be one of: sample, full"}
```

`bifrostui` and `./dev-ui.sh` default to port `5000` (override with `--port`).
When you start `bifrostui` without `--port` and port `5000` is in use, it picks
a free port and prints `BifrostQL server started at http://localhost:<port>` on
stdout; use that port in your requests.

The response streams progress as `text/event-stream` server-sent events. Before
sending the final `Complete!` event, the server activates the new SQLite file as
its current connection and loads any bundled profile:

```text
data: {"stage":"Creating database","percent":10,"message":"Creating SQLite database: bifrost-membership-manager-20260415-120000.db"}
data: {"stage":"Loading schema","percent":20,"message":"Reading membership-manager schema definition"}
data: {"stage":"Creating tables","percent":30,"message":"Executing DDL script"}
data: {"stage":"Schema created","percent":70,"message":"Created the membership-manager schema"}
data: {"stage":"Loading seed data","percent":75,"message":"Loading sample dataset"}
data: {"stage":"Data loaded","percent":95,"message":"Loaded the sample dataset"}
data: {"stage":"Complete!","percent":100,"message":"Quickstart database created successfully","connectionString":"Data Source=/tmp/bifrost-membership-manager-20260415-120000.db","provider":"sqlite"}
```

Once `Complete!` arrives, the schema is ready to query immediately at
`http://localhost:<port>/graphql` or in the playground at
`http://localhost:<port>/graphiql`.

## Profiles

A schema may ship a profile document that configures BifrostQL beyond the DDL.
`crm` does: `crm.bifrost.json` declares a `showcase` profile carrying schema
metadata rules — the polymorphic mapping for notes, `soft-delete: deleted_at` on
deals, and hidden timestamp columns — plus the `polymorphic` and `soft-delete`
modules. The profile is registered when the database is created. The app opens
on the **Database (raw)** profile; pick **Showcase (config-driven)** in the
profile picker, or add `?profile=showcase` to a `/graphql` request, to see soft
delete and polymorphic notes working. To make a profile of your own for any
database, use the desktop app's
[Metadata pane](/BifrostQL/guides/desktop-app/#metadata-pane).

The rules in that profile are ordinary schema metadata, which any BifrostQL
host can declare for its own database. See
[cross-cutting modules and transformers](/BifrostQL/guides/modules/) for what else
you can declare the same way.

## Next steps

- [Connect a database](/BifrostQL/getting-started/connect-a-database/) — point BifrostQL at your own
- [Automatic table joins](/BifrostQL/guides/joins/) — the relationships these schemas exercise
- [Headless CRUD admin](/BifrostQL/guides/workbench/) — browse any of these in the data workbench
- [Multi-tenant organization data model](/BifrostQL/guides/org-model/) — the pattern behind `org-model`
