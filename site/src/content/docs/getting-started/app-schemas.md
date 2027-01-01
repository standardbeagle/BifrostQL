---
title: "Sample Database Schemas for GraphQL Testing"
description: "Create populated SQLite sample databases in the BifrostQL desktop app across eight schemas, from a blog and CRM to IoT telemetry and multi-tenant orgs."
---

Suppose you need to test nested joins, soft deletes, or multi-tenant tables without building a test database by hand. The BifrostQL desktop app builds disposable SQLite databases from eight populated schemas and serves each one over GraphQL. Soft delete is switched on by a profile, and tenant isolation is not set up in the samples. If you already have a database ready, skip the samples and follow [Connect a database](/BifrostQL/getting-started/connect-a-database/).

To run the samples, you need `bifrostui` built from the repository using the [desktop database explorer](/BifrostQL/guides/desktop-app/) guide.

## Included schemas

Row counts in the table below are total seeded rows across all tables in each created SQLite database.

| Schema | Tables | `sample` rows | `full` rows | What it models |
|---|---|---|---|---|
| `blog` | 6 | 200 | 2,828 | Authors publish posts with categories, comments, and many-to-many tags. |
| `classroom` | 6 | 258 | 4,090 | Instructors run courses with students, enrollments, assignments, and submissions. |
| `crm` | 7 | 205 | 3,115 | A sales pipeline tracks companies, contacts, deals, stages, activities, notes shared across multiple tables, and invoices. |
| `ecommerce` | 8 | 305 | 5,305 | A storefront tracks categories, products, customers, addresses, orders, order items, reviews, and search-to-purchase conversions. |
| `project-tracker` | 8 | 169 | 2,800 | Workspaces organize projects, sections, tasks, labels, and multi-assignee assignments. |
| `org-model` | 7 | 29 | None | A multi-tenant table layout defines tenants, roles, permissions, users, memberships, invitations, and an audit log; tenant isolation is not configured in the sample. |
| `membership-manager` | 16 | 244 | None | Club and association tables extend `org-model` with households, members, plans, dues invoices and payments, events, RSVPs, and attendance. |
| `sqlite-advanced` | 9 + 1 view | 140 | 1,640 | IoT sensor telemetry combines a `GENERATED ALWAYS` column on a `STRICT` table (a SQLite table that checks column types), a summary view, and `BLOB` attachments. |

Every schema includes a `sample` dataset sized for browsing tables and following joins. Six schemas also include a `full` dataset for testing paging, grouping, or aggregates, with their largest tables holding 1,000 to 2,000 rows (1,560 sensor readings in `sqlite-advanced`). `org-model` and `membership-manager` only ship `sample`, so the desktop app's Quick Start screen disables `full` for both.

## Create and query a sample database

`bifrostui` is the BifrostQL desktop app binary, built from source using the [desktop database explorer](/BifrostQL/guides/desktop-app/) guide. Opening `bifrostui` normally launches the desktop window, where the Quick Start screen offers these schemas. To drive it from a terminal instead, pass `--headless` so it runs the local HTTP and GraphQL server without opening the window (use the built binary's path if `bifrostui` isn't on your `PATH`):

```bash
bifrostui --headless
```

It listens on port `5000` by default and prints `BifrostQL server started at http://localhost:5000`; `--port` overrides the port. If you omit `--port` while port `5000` is busy, `bifrostui` picks a free port and prints two lines:

```text
Port 5000 is in use; started on port <n> instead.
BifrostQL server started at http://localhost:<n>
```

Use that port in the requests below if `bifrostui` didn't bind `5000`.

### Create the `blog` database

Call `POST /api/database/create-quickstart` to create the `blog` database with the `sample` dataset:

```bash
curl -N -X POST http://localhost:5000/api/database/create-quickstart \
  -H 'Content-Type: application/json' \
  -d '{"schema":"blog","dataSize":"sample"}'
```

The endpoint returns server-sent events (`text/event-stream`, status lines streamed over one HTTP response) until a final `Complete!` event arrives with `connectionString` and `"provider":"sqlite"`. Once `Complete!` arrives, the `blog` database is active and ready to query.

If `curl` refuses to connect, `bifrostui` isn't running or it bound a different port. Check the terminal where you launched it and use the URL it printed.

### Run a nested query

Send the GraphQL query below as a `POST` request to `http://localhost:5000/graphql` with a JSON `{"query": "..."}` body (GraphiQL, the browser query page, is also served at `http://localhost:5000/graphiql`). It fetches published posts with each post's author, up to three comments, and many-to-many tags:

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

Send it with `curl`:

```bash
curl -X POST http://localhost:5000/graphql \
  -H 'Content-Type: application/json' \
  -d '{"query":"{ posts(limit: 5, filter: { status: { _eq: \"published\" } }) { total data { post_id title authors { name } comments(limit: 3) { data { author_name content } } tags { data { name } } } } }"}'
```

Collections (`posts`, `comments`, `tags`) come back under `data`, while a to-one relationship like `authors` comes back as a single object. In the `sample` dataset, `total` is `45` published posts while `limit: 5` returns five posts and `comments(limit: 3)` returns up to three comments per post. The JSON answer below is cut to one post and one comment:

```json
{
  "data": {
    "posts": {
      "total": 45,
      "data": [
        {
          "post_id": 1,
          "title": "Getting Started with GraphQL in .NET",
          "authors": {
            "name": "Sarah Chen"
          },
          "comments": {
            "data": [
              {
                "author_name": "Alex Turner",
                "content": "Great introduction! ..."
              }
            ]
          },
          "tags": {
            "data": [
              {
                "name": "dotnet"
              },
              {
                "name": "graphql"
              }
            ]
          }
        }
      ]
    }
  }
}
```

## Database files

Each quickstart writes a fresh SQLite file in your OS temp directory named `bifrost-<schema>-<yyyyMMdd-HHmmss>.db`, using a UTC timestamp. Treat it as disposable: copy it elsewhere if you want to keep it, or delete the file when you're done.

Each quickstart runs `PRAGMA foreign_keys = ON` before executing the DDL (table-creation SQL) and seed scripts so foreign-key checks stay enabled. The schema and seed scripts also live under `src/BifrostQL.UI/Schemas/` in the repository if you want to load them into a standalone SQLite database outside the desktop app.

## Bundled profile (`crm`)

A profile is a JSON file of schema metadata rules (settings that change how raw tables appear in GraphQL without altering the database). Only `crm` ships a bundled profile (`crm.bifrost.json`), and the app opens `crm` on **Database (raw)** so you can inspect the raw tables first.

Add `?profile=showcase` to a `/graphql` request, or pick **Showcase (config-driven)** in the desktop window's profile picker, to enable the `showcase` profile. On the `sample` dataset, querying `/graphql?profile=showcase` drops `deals` `total` from `33` to `30`. The profile turns on the `soft-delete` module (a built-in rule that hides rows marked deleted) for `deals`, and three deals are marked deleted. On `companies`, `created_at` and `updated_at` disappear from the schema, and the polymorphic `notes` join (notes that attach to more than one parent table) appears.

To create a profile in the desktop app, use the [Metadata pane](/BifrostQL/guides/desktop-app/#metadata-pane), and see [cross-cutting modules and transformers](/BifrostQL/guides/modules/) for the other rules available.

## Multi-tenant schema (`org-model`)

`org-model` ships no bundled profile, so neither the SQLite quickstart nor the PostgreSQL script enforces tenant isolation. The PostgreSQL script's header comments only recommend metadata rules to add to your own host configuration. Read the [multi-tenant organization data model](/BifrostQL/guides/org-model/) guide if you're designing a multi-tenant application around this table layout.

## PostgreSQL variants

`org-model` and `membership-manager` also ship self-contained PostgreSQL scripts in `src/BifrostQL.UI/Schemas/` that bundle DDL and sample rows together. Because the desktop app's Quick Start only creates SQLite files, load each script into its own fresh PostgreSQL database with `psql`.

Run these commands from the repository root with `ORG_MODEL_DATABASE_URL` and `MEMBERSHIP_DATABASE_URL` set to two separate fresh PostgreSQL databases (or pass the connection URLs directly).

Load `org-model`:

```bash
psql "$ORG_MODEL_DATABASE_URL" -f src/BifrostQL.UI/Schemas/org-model-postgres-seed-sample.sql
```

Load `membership-manager` (which includes the `org-model` tables) into a separate fresh database:

```bash
psql "$MEMBERSHIP_DATABASE_URL" -f src/BifrostQL.UI/Schemas/membership-manager-postgres-seed-sample.sql
```

Follow [Connect a database](/BifrostQL/getting-started/connect-a-database/) to point BifrostQL at either database; every table from the script you loaded appears in GraphQL.

## SQLite features (`sqlite-advanced`)

`sqlite-advanced` exercises BifrostQL's SQLite schema reader with three features you can query in GraphQL: a `GENERATED ALWAYS` column on a `STRICT` table (`sensor_readings`), the `sensor_reading_stats` view (a `CREATE VIEW` with 13 rows on `sample`), and an `attachments` table with `BLOB` rows.

## Quick Start API reference

`POST /api/database/create-quickstart` accepts a JSON body with these fields:

| Field | Required | Default | Allowed values |
|---|---|---|---|
| `schema` | Yes | None | `blog`, `classroom`, `crm`, `ecommerce`, `membership-manager`, `org-model`, `project-tracker`, `sqlite-advanced` |
| `dataSize` | No | `"sample"` | `"sample"`, or `"full"` (not available for `org-model` or `membership-manager`) |

Events arrive separated by a blank line. Here is a Linux stream from creating `membership-manager` with the `sample` dataset (the `connectionString` path uses your OS temp directory, and the names and times will differ in yours):

```text
data: {"stage":"Creating database","percent":10,"message":"Creating SQLite database: bifrost-membership-manager-20260415-120000.db"}

data: {"stage":"Loading schema","percent":20,"message":"Reading membership-manager schema definition"}

data: {"stage":"Creating tables","percent":30,"message":"Executing DDL script"}

data: {"stage":"Schema created","percent":70,"message":"Created the membership-manager schema"}

data: {"stage":"Loading seed data","percent":75,"message":"Loading sample dataset"}

data: {"stage":"Data loaded","percent":95,"message":"Loaded the sample dataset"}

data: {"stage":"Complete!","percent":100,"message":"Quickstart database created successfully","connectionString":"Data Source=/tmp/bifrost-membership-manager-20260415-120000.db","provider":"sqlite"}
```

Invalid values return `400 Bad Request` with one of these JSON error bodies:

```json
{"error":"Invalid schema. Must be one of: blog, classroom, crm, ecommerce, membership-manager, org-model, project-tracker, sqlite-advanced"}
```

```json
{"error":"Invalid dataSize. Must be one of: sample, full"}
```

```json
{"error":"The org-model quickstart has no full dataset. Choose: sample."}
```

Requesting `"full"` for `membership-manager` returns that third error with `membership-manager` in place of `org-model`.

## Related

- [Connect a database](/BifrostQL/getting-started/connect-a-database/): Point BifrostQL at your own database once you're done experimenting with the samples.
- [Automatic table joins](/BifrostQL/guides/joins/): Learn how BifrostQL turns the foreign keys in these schemas into nested GraphQL fields.
- [Data workbench](/BifrostQL/guides/workbench/): Open any of these sample databases in the desktop app's table grid, forms, and reports.
- [Multi-tenant organization data model](/BifrostQL/guides/org-model/): Walk through the `org-model` tables and the tenant-isolation rules to add in a real host.
