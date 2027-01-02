---
title: "WordPress and Drupal Schema Auto-Detection"
description: "BifrostQL detects WordPress and Drupal schemas at model load, adding missing foreign keys, default visibility rules, and WordPress _meta fields."
---

WordPress and Drupal databases leave out the SQL foreign keys their tables rely on, and they mix internal tables with your content. At model load (when the host reads the schema), BifrostQL recognizes both layouts, wires up their joins, hides internal tables, and flattens WordPress key-value tables into `_meta` fields. For any other application, BifrostQL uses the foreign keys your database has and matching column names, and you add a rule only for what's missing.

## See detection in action

Suppose the [Quickstart](/BifrostQL/getting-started/) shop runs a WordPress blog on standard `wp_` tables. With no metadata rules added, one GraphQL request returns published posts, their authors, and their flattened post meta:

```graphql
{
  wp_posts(
    filter: {
      and: [
        { post_status: { _eq: "publish" } }
        { post_type: { _eq: "post" } }
      ]
    }
    sort: [post_date_desc]
  ) {
    total
    data {
      iD
      post_title
      post_date
      _meta
      wp_users {
        display_name
      }
    }
  }
}
```

The response below shows two of the four matching posts:

```json
{
  "data": {
    "wp_posts": {
      "total": 4,
      "data": [
        {
          "iD": "4",
          "post_title": "Headlamp batteries in the cold",
          "post_date": "2026-12-18T08:00:00",
          "_meta": {
            "gear_featured": "Headlamp"
          },
          "wp_users": {
            "display_name": "Tom Okafor"
          }
        },
        {
          "iD": "1",
          "post_title": "Packing for a first overnight hike",
          "post_date": "2026-09-04T08:00:00",
          "_meta": {
            "_edit_last": "1",
            "_thumbnail_id": "7",
            "trail_difficulty": "easy",
            "trail_km": "8.5"
          },
          "wp_users": {
            "display_name": "Maya Lindqvist"
          }
        }
      ]
    }
  }
}
```

Here `iD` is `wp_posts.ID`, `wp_users` resolves through a synthetic foreign key (a join BifrostQL adds when SQL declares none), and `_meta` flattens Entity-Attribute-Value (EAV) rows from `wp_postmeta` into one JSON object. Connect your own WordPress database with the [WordPress Database Guide](/BifrostQL/guides/wordpress/).

## How detection works

At model load, BifrostQL checks your table names against its WordPress and Drupal detectors before splitting published tables from hidden ones, and any key you set in `BifrostQL:Metadata` wins over the detector. A match adds six sets of rules:

- **Prefix groups** (`wp_`, `mysite_`) scope name-based joins (links inferred from matching column names; see [Automatic Table Joins](/BifrostQL/guides/joins/)) to tables sharing that prefix.
- **Synthetic foreign keys** add joins the application relies on when SQL has no constraint.
- **Visibility rules** (`visibility: hidden`) keep internal tables out of the schema.
- **Display titles** (`title`) give core tables readable names, which the desktop app and the embedded editor show.
- **EAV metadata** (`eav-parent`, `eav-fk`, `eav-key`, `eav-value`) flattens WordPress meta tables into `_meta` JSON fields on their parent tables.
- **Column metadata**: WordPress stores some options as PHP-serialized text; BifrostQL labels that column and returns the text as it is stored. `wp_posts.guid` gets `display-format: image`, so the editor opens an uploaded picture from its address.

If you hide a meta table such as `wp_postmeta`, the `_meta` field disappears from its parent (`wp_posts`).

## Account data is hidden by default

Password hashes, activation keys, and session tables shouldn't land in a GraphQL API by accident. In versions after NuGet `0.4.1326`, BifrostQL hides them by default: `wp_users.user_pass`, `wp_users.user_activation_key`, `wp_signups.activation_key`, and `wp_usermeta` for WordPress, plus `users_field_data.pass` and `sessions` for Drupal. These rules match by table ending and column names, so they apply even when detection finds no match; `auto-detect-app: disabled` turns these rules off. If you're on an older package, update or hide those columns and tables with your own `visibility: hidden` rules.

Because `wp_usermeta` starts hidden, `wp_users` has no `_meta` field unless you publish it. Restrict who can read `wp_usermeta` before exposing it: your own `visibility` rule wins, and `policy-actions` limits access by role (see [Authorization](/BifrostQL/guides/authorization/)):

```json
{
  "BifrostQL": {
    "Metadata": [
      "*.wp_usermeta { visibility: visible; policy-actions: read[support]; }"
    ]
  }
}
```

Here `read[support]` limits reads to the `support` role; plain `read` without brackets lets every caller read it.

## Scoring, prefixes, and collisions

Each detector checks for its [signature tables](#supported-applications) and scores the database from `0.0` to `1.0`. Every enabled detector runs; the highest score at or above `0.5` wins:

| Detector | Base score (signature tables) | Supporting table bonus | Max score |
|----------|-------------------------------|------------------------|-----------|
| `wordpress` | `0.60` | Up to `+0.35` across 8 supporting tables (the average over all prefixes found), plus `+0.05` for multiple prefixes | `0.95` single-site; `1.0` multisite |
| `drupal` | `0.65` | Up to `+0.30` across 25 supporting tables | `0.95` |

WordPress detection handles custom prefixes (`mysite_`) and multisite networks (`wp_`, `wp_2_`). Tables match the longest prefix first, so a site's own tables link within the site while authors link to the network's shared `wp_users` table. The same rule holds whenever one prefix sits inside another.

Detection skips a WordPress prefix whose group name (the prefix minus its trailing `_`, so `wp_` becomes `wp`) matches an existing database schema, and skips Drupal if a `drupal` schema exists.

## Configuration

Add app-schema rules to `BifrostQL:Metadata` in `appsettings.json` on the `:root` selector (see [Metadata rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax)).

### Check whether detection ran

A match writes two read-only string keys: `detected-app` (`wordpress` or `drupal`) and `detection-confidence` (the winning score). Read them in host code with `model.GetMetadataValue("detected-app")` and `model.GetMetadataValue("detection-confidence")`, or call `AppSchemaDetectionService.Default.DetectAll(tables, dbMetadata, existingSchemas)` for every enabled detector's score.

If `detected-app` is missing, check for one of these causes:

- Detection is off (`auto-detect-app: disabled`).
- `app-schema` names another application or `none`.
- A [signature table](#supported-applications) is missing or renamed (WordPress: the three must share a prefix, except the `users` table a network shares).
- A database schema has the same name as the prefix group.

Over GraphQL, `_dbSchema` (see [_dbSchema Reference](/BifrostQL/reference/db-schema/)) doesn't show `detected-app` itself, but it shows its effect: the added joins appear with `relationshipKind: "foreign-key"`, every caller who may read a table can read its `title` pair, and callers who hold the role named by `policy-admin-role` can also read the `metadata` pairs (`eav-parent`, `eav-fk`, `eav-key`, `eav-value`, `type`, `format`).

### Turn detection off

If another database shares a detector's signature tables and triggers a false positive, turn detection off. Detection is on by default; only `disabled` (any case) turns it off, overriding `app-schema`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { auto-detect-app: disabled; }"
    ]
  }
}
```

With detection off, you get no synthetic foreign keys, titles, or `_meta` fields: querying `{ wp_posts { data { _meta } } }` returns "Cannot query field '_meta' on type 'wp_posts'." Name-based joins stay active, and your own metadata rules still apply.

**Warning:** `auto-detect-app: disabled` turns off the default hidden account-data rules too, and the internal tables detection hid come back into the API (WordPress Action Scheduler tables, and Drupal `cache_*`, `queue`, `watchdog`, and `semaphore` tables). On a WordPress or Drupal database, write your own `visibility: hidden` rules for those columns and tables.

### Restrict to one detector

If a database holds tables from both apps and you want only one detector, set `app-schema` to `wordpress` or `drupal`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { app-schema: wordpress; }"
    ]
  }
}
```

That detector still checks its signature tables and must score at least `0.5`. Any other value, including `app-schema: none`, runs neither detector while keeping the default hidden account-data rules.

### Manual prefix groups

Automatic prefix grouping kicks in when three or more tables share a prefix. For smaller groups, such as `myapp_orders` and `myapp_users`, declare `prefix-groups` so they link by name:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { prefix-groups: myapp_=myapp; }"
    ]
  }
}
```

Separate multiple `prefix=group` entries with commas; BifrostQL appends a trailing `_` if omitted, and manual groups win over detected ones. Every prefix must match at least one table, or requests fail: the server starts and listens, and every request returns "The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem." Check the log for `entries must have the form 'prefix=group'` or `prefix '<p>' matches no table`.

### Custom applications

Built-in detection covers WordPress and Drupal only, and you can't register a custom `IAppSchemaDetector`. For other schemas, combine `:root` `prefix-groups` with table and column rules (`visibility: hidden`, `title`, `eav-*`) in `BifrostQL:Metadata`.

## Supported applications

| Application | `app-schema` | Signature tables |
|-------------|--------------|------------------|
| WordPress | `wordpress` | `{prefix}posts`, `{prefix}options`, `{prefix}users` (shared by a network) |
| Drupal | `drupal` | `node`, `node_field_data`, `users_field_data` |

### WordPress

For each detected prefix (`wp_`, `wp_2_`), these rules apply when the referenced tables exist.

**Synthetic foreign keys (10)**

| Column | Target |
|--------|--------|
| `posts.post_author` | `users.ID` |
| `posts.post_parent` | `posts.ID` |
| `postmeta.post_id` | `posts.ID` |
| `usermeta.user_id` | `users.ID` |
| `comments.comment_post_ID` | `posts.ID` |
| `comments.user_id` | `users.ID` |
| `commentmeta.comment_id` | `comments.comment_ID` |
| `termmeta.term_id` | `terms.term_id` |
| `term_taxonomy.term_id` | `terms.term_id` |
| `term_relationships.term_taxonomy_id` | `term_taxonomy.term_taxonomy_id` |

**EAV `_meta` pairs (4)**

| Meta table | Parent table | Foreign key | Key / value columns |
|------------|--------------|-------------|---------------------|
| `postmeta` | `posts` | `post_id` | `meta_key` / `meta_value` |
| `usermeta` (hidden by default) | `users` | `user_id` | `meta_key` / `meta_value` |
| `termmeta` | `terms` | `term_id` | `meta_key` / `meta_value` |
| `commentmeta` | `comments` | `comment_id` | `meta_key` / `meta_value` |

- **Hidden Action Scheduler tables (4)**: `{prefix}actionscheduler_actions`, `{prefix}actionscheduler_claims`, `{prefix}actionscheduler_groups`, and `{prefix}actionscheduler_logs` (the background-job tables of WooCommerce and other plugins) get `visibility: hidden`.
- **Table titles (12)**: `posts`, `postmeta`, `users`, `usermeta`, `comments`, `commentmeta`, `options`, `terms`, `termmeta`, `term_taxonomy`, `term_relationships`, and `links` receive a display `title`.
- **Serialized options**: `{prefix}options.option_value` carries `type: php_serialized` and `format: php`.

### Drupal

When the referenced tables exist, Drupal detection adds these rules:

**Synthetic foreign keys (12)**

| Column | Target |
|--------|--------|
| `node_field_data.uid` | `users_field_data.uid` |
| `node_field_data.vid` | `node_revision.vid` |
| `node_revision.nid` | `node.nid` |
| `node_field_revision.nid` | `node.nid` |
| `node_field_revision.vid` | `node_revision.vid` |
| `taxonomy_term_field_data.vid` | `taxonomy_vocabulary.vid` |
| `taxonomy_term_hierarchy.tid` | `taxonomy_term_field_data.tid` |
| `taxonomy_index.nid` | `node_field_data.nid` |
| `taxonomy_index.tid` | `taxonomy_term_field_data.tid` |
| `comment_field_data.entity_id` | `node_field_data.nid` |
| `comment_field_data.uid` | `users_field_data.uid` |
| `comment_entity_statistics.entity_id` | `node_field_data.nid` |

- **Hidden table prefixes (5)**: Any table starting with `cache_`, `semaphore`, `queue`, `sessions`, or `watchdog` gets `visibility: hidden`. Prefix matching hides `queue_of_my_own`, while `cachetags` stays visible because it has no underscore after `cache`.
- **Table titles (12)**: `node`, `node_field_data`, `node_access`, `node_revision`, `node_field_revision`, `users`, `users_field_data`, `taxonomy_term_field_data`, `taxonomy_term_hierarchy`, `taxonomy_index`, `comment_field_data`, and `comment_entity_statistics` receive a display `title`.

## Related

- [WordPress Database Guide](/BifrostQL/guides/wordpress/): connecting a WordPress database, querying posts, and locking down exposed tables.
- [EAV Tables as a GraphQL JSON _meta Field](/BifrostQL/concepts/eav-meta/): flattening your own key-value tables into `_meta` fields.
- [Automatic Table Joins](/BifrostQL/guides/joins/): configuring foreign-key, name-based, and manual joins.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): the full list of model, table, and column metadata keys.
- [Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax): selector and rule syntax for `BifrostQL:Metadata`.
- [_dbSchema Reference](/BifrostQL/reference/db-schema/): inspecting the joins and metadata BifrostQL loads.
