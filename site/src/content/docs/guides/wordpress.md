---
title: "WordPress GraphQL API with BifrostQL (MySQL)"
description: "Expose a WordPress MySQL database as a GraphQL API with BifrostQL: auto-detected wp_ prefix, ten synthetic foreign keys, _meta EAV flattening, and examples."
---

BifrostQL auto-detects WordPress databases and configures the GraphQL API to match WordPress's data model. BifrostQL adds the ten foreign keys WordPress does not declare, so joins work without extra metadata.

## Quick start

In a custom ASP.NET Core host, install `BifrostQL.Server` and the `BifrostQL.MySql` dialect package (backed by `MySqlConnector`, supporting both MySQL and MariaDB), then register the MySQL factory before building the host:

```bash
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.MySql
```

```csharp
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Server;

DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
```

If you run `BifrostQL.Host` (`dotnet run --project src/BifrostQL.Host --framework net10.0`) or the CLI (`bifrost serve`), all four dialect factories are already registered. See [Connect a Database](/BifrostQL/getting-started/connect-a-database/) for full host setup.

Point BifrostQL at your WordPress database in `appsettings.json`, and set `Provider` explicitly:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=wordpress;Uid=wp_user;Pwd=xxx;"
  },
  "BifrostQL": {
    "Provider": "mysql",
    "DisableAuth": true
  }
}
```

Always set `Provider` (`mysql` or `mariadb`, which both map to `BifrostQL.MySql`) for a WordPress database. When the key is absent, BifrostQL infers the provider from the connection string, and that inference is narrow for MySQL: it matches on `Uid=`, on `Pwd=` without `User Id=`, on any `Port=` key, or on `Server=` plus `SslMode=` without `Initial Catalog=` or `Host=`. A conventional string like `Server=localhost;Database=wordpress;User Id=wp;Password=xxx;` is inferred as SQL Server, and you get T-SQL generated against MySQL.

`DisableAuth` defaults to `false`, which requires a `JwtSettings` section at startup; set `"DisableAuth": true` only for a local first run, and configure authentication before exposing the endpoint.

Start the server (`dotnet run` for your host, `dotnet run --project src/BifrostQL.Host --framework net10.0`, or `bifrost serve --config appsettings.json`). By default, the GraphQL endpoint is `/graphql` and the GraphiQL playground is `/` (`bifrost serve` serves GraphiQL at `http://127.0.0.1:5000/graphiql`, and `BifrostQL.Host` sets `Playground` to `/edit`).

### Verify detection applied

Run a query that uses a synthetic foreign key and `_meta` flattening:

```graphql
{
  wp_posts(limit: 1) {
    data {
      iD
      post_title
      _meta
      wp_users {
        display_name
      }
    }
  }
}
```

You can also inspect `_dbSchema(graphQlName: "wp_posts")` to confirm the injected `singleJoins` and `multiJoins` report `relationshipKind: "foreign-key"` (every caller who may read the table sees the `title` pair in `metadata`; the `eav-*` pairs are on `wp_postmeta`). In host code, `model.GetMetadataValue("detected-app")` returns `"wordpress"` and `model.GetMetadataValue("detection-confidence")` returns a score between `0.6` and `1.0`.

## What auto-detection does

### Prefix detection

BifrostQL identifies the WordPress prefix by scanning for `{prefix}users`, `{prefix}posts`, and `{prefix}options`. The standard prefix is `wp_`, and any custom underscore-terminated prefix is detected the same way — for example, if your installation uses `mysite_`, BifrostQL finds `mysite_users`, `mysite_posts`, and `mysite_options` and applies the rules with `mysite_` as the prefix. A prefix whose group name (the prefix without its trailing `_`) collides with an existing database schema name is skipped.

### Foreign key injection

WordPress doesn't declare foreign keys in its DDL. BifrostQL injects the following ten relationships:

| Source column | Target table | Target column |
|--------------|-------------|--------------|
| `wp_posts.post_author` | `wp_users` | `ID` |
| `wp_posts.post_parent` | `wp_posts` | `ID` |
| `wp_postmeta.post_id` | `wp_posts` | `ID` |
| `wp_usermeta.user_id` | `wp_users` | `ID` |
| `wp_comments.comment_post_ID` | `wp_posts` | `ID` |
| `wp_comments.user_id` | `wp_users` | `ID` |
| `wp_commentmeta.comment_id` | `wp_comments` | `comment_ID` |
| `wp_termmeta.term_id` | `wp_terms` | `term_id` |
| `wp_term_taxonomy.term_id` | `wp_terms` | `term_id` |
| `wp_term_relationships.term_taxonomy_id` | `wp_term_taxonomy` | `term_taxonomy_id` |

Each injected foreign key becomes a nested relationship field, such as `wp_posts { wp_users { display_name } }`.

### Action Scheduler tables

`WordPressDetector` attaches `visibility: hidden` table metadata to four Action Scheduler tables by exact prefixed name: `wp_actionscheduler_actions`, `wp_actionscheduler_claims`, `wp_actionscheduler_groups`, and `wp_actionscheduler_logs`. Matching is exact rather than wildcard, so a plugin table named `wp_actionscheduler_something_else` is not tagged.

Those four tables are left out of the generated GraphQL schema, exactly as if each carried a `visibility: hidden` rule. To publish one anyway, give it a `visibility` of your own; a value you set wins over the detector's:

```json
{
  "BifrostQL": {
    "Metadata": [
      "wordpress.wp_actionscheduler_actions { visibility: visible; }"
    ]
  }
}
```

Replace `wordpress` with your MySQL database name (or use `*` to match any schema). Other plugin tables, including WooCommerce `wc_*` tables, are exposed as ordinary GraphQL tables with any declared database foreign keys and standard name-based linking within the prefix group; `WordPressDetector` does not add synthetic foreign keys, titles, or EAV rules for them.

### Friendly table names

The twelve core tables receive a human-readable `title`, which the desktop app and the embedded editor show:

| Table | Title |
|-------|-------|
| `wp_posts` | Posts |
| `wp_postmeta` | Post Meta |
| `wp_users` | Users |
| `wp_usermeta` | User Meta |
| `wp_comments` | Comments |
| `wp_commentmeta` | Comment Meta |
| `wp_options` | Options |
| `wp_terms` | Terms |
| `wp_termmeta` | Term Meta |
| `wp_term_taxonomy` | Term Taxonomy |
| `wp_term_relationships` | Term Relationships |
| `wp_links` | Links |

Columns get no name of their own: column names appear as they are (subject to the naming rule below). `wp_posts.guid` gets `display-format: image`, so the editor opens an uploaded picture from its address.

### Column naming: `ID` becomes `iD`

GraphQL field names for columns pass through a sanitizer that lowercases the first character. `post_title` survives unchanged, but the WordPress `ID` column becomes `iD` in every query and response. Querying `ID` returns an error: `Cannot query field 'ID' on type 'wp_posts'. Did you mean 'iD'?` Table names such as `wp_posts` start lowercase already and are unaffected.

## Multiple prefixes and multisite

`WordPressDetector` detects multiple prefixes in the same database when each prefix has all three signature tables (`{prefix}users`, `{prefix}posts`, and `{prefix}options`) — for example, multiple standalone WordPress installations sharing one database. Each detected prefix becomes its own prefix group, and its ten synthetic foreign keys, labels, and EAV rules are scoped strictly within that prefix.

In a standard WordPress multisite network, secondary sites (`wp_2_`, `wp_3_`) share `wp_users` and do not create `wp_2_users`. Because `users` is required for detection, `WordPressDetector` detects only the primary `wp_` prefix. Secondary-site prefixes still form standard prefix groups when three or more tables share the prefix, scoping name-based auto-linking inside each site (so `wp_2_` tables do not auto-link to `wp_3_` tables).

`WordPressDetector` only injects a synthetic foreign key when both the child and parent tables exist under the same detected prefix, so it does not create cross-prefix joins such as `wp_2_posts.post_author` to `wp_users.ID`. Foreign keys declared in the database DDL still cross prefix boundaries.

## EAV meta flattening

WordPress stores extensible data in four Entity-Attribute-Value (EAV) meta tables. `WordPressDetector` injects `eav-parent`, `eav-fk`, `eav-key`, and `eav-value` metadata for each pair when both tables exist under the detected prefix:

| Meta table | Parent table (`eav-parent`) | FK column (`eav-fk`) | Key column (`eav-key`) | Value column (`eav-value`) |
|------------|-----------------------------|----------------------|------------------------|----------------------------|
| `wp_postmeta` | `wp_posts` | `post_id` | `meta_key` | `meta_value` |
| `wp_usermeta` | `wp_users` | `user_id` | `meta_key` | `meta_value` |
| `wp_termmeta` | `wp_terms` | `term_id` | `meta_key` | `meta_value` |
| `wp_commentmeta` | `wp_comments` | `comment_id` | `meta_key` | `meta_value` |

BifrostQL flattens these into a `_meta` field on the parent type. Instead of querying a separate meta table and pivoting the results yourself, you get a JSON object with all meta keys as properties:

```graphql
{
  wp_posts(limit: 5) {
    data {
      iD
      post_title
      _meta
    }
  }
}
```

Returns:

```json
{
  "data": {
    "wp_posts": {
      "data": [
        {
          "iD": 1,
          "post_title": "Hello world!",
          "_meta": {
            "_edit_last": "1",
            "_thumbnail_id": "42",
            "custom_field": "custom value"
          }
        }
      ]
    }
  }
}
```

The `_meta` field is available on posts, users, comments, and terms.

## PHP serialized values are returned as stored

WordPress stores structured data using PHP's `serialize()` format in meta values and options. BifrostQL returns these values as stored, without deserialization:

```graphql
{
  wp_options(filter: { option_name: { _eq: "active_plugins" } }) {
    data {
      option_name
      option_value
    }
  }
}
```

Returns the raw serialized string:

```json
{
  "data": {
    "wp_options": {
      "data": [
        {
          "option_name": "active_plugins",
          "option_value": "a:2:{i:0;s:19:\"akismet/akismet.php\";i:1;s:33:\"classic-editor/classic-editor.php\";}"
        }
      ]
    }
  }
}
```

Plan to decode these client-side. BifrostQL does not decode PHP serialized values server-side; the GraphQL field stays a `String`. The detector does mark the columns that usually hold serialized PHP (`meta_value` on `wp_postmeta`, `wp_usermeta`, `wp_termmeta` and `wp_commentmeta`, and `wp_options.option_value`) with `type: php_serialized` and `format: php` column metadata, which an admin caller sees in `_dbSchema`. A `type` or `format` you set on one of those columns wins over the detector's.

## Example queries

### Posts with author

```graphql
{
  wp_posts(filter: { post_status: { _eq: "publish" } }, limit: 10) {
    data {
      iD
      post_title
      post_date
      wp_users {
        display_name
        user_email
      }
    }
  }
}
```

Example response:

```json
{
  "data": {
    "wp_posts": {
      "data": [
        {
          "iD": 1,
          "post_title": "Hello world!",
          "post_date": "2026-01-15T12:00:00",
          "wp_users": {
            "display_name": "admin",
            "user_email": "admin@example.com"
          }
        }
      ]
    }
  }
}
```

### Posts with meta rows

```graphql
{
  wp_posts(filter: { post_type: { _eq: "post" } }, limit: 5) {
    data {
      iD
      post_title
      _meta
      wp_postmeta(filter: { meta_key: { _eq: "_thumbnail_id" } }) {
        data {
          meta_key
          meta_value
        }
      }
    }
  }
}
```

### Term taxonomy with terms

```graphql
{
  wp_term_relationships(limit: 10) {
    data {
      object_id
      wp_term_taxonomy {
        taxonomy
        wp_terms {
          name
          slug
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
    "wp_term_relationships": {
      "data": [
        {
          "object_id": 1,
          "wp_term_taxonomy": {
            "taxonomy": "category",
            "wp_terms": {
              "name": "Uncategorized",
              "slug": "uncategorized"
            }
          }
        }
      ]
    }
  }
}
```

### Users with meta

```graphql
{
  wp_users(limit: 10) {
    data {
      iD
      user_login
      display_name
      _meta
    }
  }
}
```

## Securing the API

By default, BifrostQL exposes every non-hidden table and column and generates mutations for every table. On a WordPress database, that includes sensitive fields such as `wp_users.user_pass`, `wp_users.user_activation_key`, session tokens in `wp_usermeta`, and plugin credentials or salts in `wp_options`. In addition, GraphQL mutations write directly to MySQL and bypass WordPress hooks, validation, and object caches.

Before exposing a WordPress GraphQL endpoint:

1. Connect with a read-only MySQL user (`SELECT`-only grants) when clients only need reads.
2. Keep authentication enabled (`DisableAuth: false`; see [Authentication](/BifrostQL/guides/authentication/)).
3. Deny tables by default and allow only the tables and columns your clients need in `BifrostQL:Metadata` (in MySQL, the schema segment of a selector is the database name):

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { policy-default: deny; }",
      "wordpress.wp_posts, wordpress.wp_postmeta, wordpress.wp_terms, wordpress.wp_term_taxonomy, wordpress.wp_term_relationships { policy-actions: read; }",
      "wordpress.wp_users { policy-actions: read; policy-read-deny: user_pass, user_activation_key, user_email; }",
      "wordpress.wp_users.user_pass, wordpress.wp_users.user_activation_key { visibility: hidden; }",
      "wordpress.wp_usermeta { visibility: hidden; }"
    ]
  }
}
```

`visibility: hidden` removes the listed tables and columns from the GraphQL schema entirely, while `policy-actions: read` blocks `create`, `update`, and `delete` at the policy layer. `wp_options` has no rule, so `policy-default: deny` denies every action on it. Hiding `wp_options`, `wp_users` or `wp_posts` does not stop BifrostQL detecting WordPress: detection reads hidden tables too. A hidden table gets no synthetic foreign keys or `_meta` field of its own, because it is not in the schema. Hiding or denying `wp_usermeta` also prevents `_meta` from resolving on `wp_users`. See [Authorization Policies](/BifrostQL/guides/authorization/) for role-scoped rules and column masking.

## Manual override

App-schema settings are `:root` metadata rules placed in the `BifrostQL:Metadata` array of `appsettings.json`.

### Restrict detection to WordPress

To run only `WordPressDetector` and skip other built-in detectors (such as `DrupalDetector`), set `app-schema: wordpress`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { app-schema: wordpress; }"
    ]
  }
}
```

`app-schema: wordpress` does not bypass table scanning: `WordPressDetector` still requires `{prefix}users`, `{prefix}posts`, and `{prefix}options` to exist under a single prefix with a confidence score of at least `0.5`. If those signature tables are missing or renamed, nothing is applied.

### Disable detection entirely

To use standard BifrostQL behavior without WordPress-specific configuration (this also overrides `app-schema`):

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { auto-detect-app: disabled; }"
    ]
  }
}
```

## See also

- [Application Schema Detection](/BifrostQL/concepts/app-schema-detection/) — How auto-detection, confidence scoring, and prefix groups work
- [EAV & the `_meta` Field](/BifrostQL/concepts/eav-meta/) — How `eav-*` metadata flattens meta tables into `_meta` and `_metaTruncated`
- [Authorization Policies](/BifrostQL/guides/authorization/) — Table actions, row scoping, and column read/write restrictions
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — Every accepted model, table, and column metadata key
- [Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax) — `BifrostQL:Metadata` rule syntax
