---
title: "WordPress and Drupal Schema Auto-Detection"
description: "BifrostQL detects WordPress and Drupal databases at startup and applies a tuned configuration: missing foreign keys, hidden internal tables, EAV meta fields."
---

BifrostQL recognizes WordPress and Drupal database schemas at startup and applies pre-built configurations automatically. When you connect to a WordPress database, BifrostQL detects the `wp_` prefix, injects foreign key relationships, tags internal tables with `visibility: hidden` metadata, and enables meta flattening.

## How detection works

During model load, BifrostQL runs its built-in detectors against the database's table names and schemas. Each detector defines a set of required signature tables (for example, `{prefix}users`, `{prefix}posts`, and `{prefix}options` for WordPress) and checks whether all of them exist in the database. Detection reads every table, including ones you hide with `visibility: hidden`, so hiding a signature table does not turn detection off.

When a match is found, the detector provides:

1. Table prefix groups (for example, `wp_` or `mysite_`) that scope name-based auto-linking.
2. Synthetic foreign keys for relationships the application relies on without declaring DDL constraints.
3. Table visibility metadata (`visibility: hidden`) for internal or infrastructure tables. These tables are left out of the GraphQL schema. To publish one, set a `visibility` of your own on it in `BifrostQL:Metadata` (for example `visibility: visible`).
4. Display labels (`label`) for core tables.
5. EAV table metadata (`eav-parent`, `eav-fk`, `eav-key`, `eav-value`) for automatic `_meta` key-value flattening.
6. Column metadata, such as `type: php_serialized` on WordPress meta and option value columns.

The detected configuration is applied before the model splits published tables from hidden ones, so the first request sees the injected foreign keys, table and column metadata, and EAV fields. A key you set in `BifrostQL:Metadata` always wins over the same key from a detector.

### Schema name collisions

A detector skips any prefix or application whose group name collides with an existing database schema (case-insensitive):

- `WordPressDetector` forms a prefix's group name by stripping its trailing `_` (so `wp_` becomes `wp`). If a database schema with that name already exists, that prefix is skipped; if every candidate prefix collides, detection returns no match.
- `DrupalDetector` uses the group name `drupal`. If a `drupal` schema already exists in the database, Drupal detection is skipped.

## Confidence-based detection

Each detector returns a confidence score from 0.0 to 1.0 based on how well the database matches the expected schema:

| Score | Confidence Level | Description |
|-------|-----------------|-------------|
| 0.0-0.49 | Insufficient | Result discarded, not a match |
| 0.50-0.69 | Moderate | Basic signature tables found |
| 0.70-0.89 | High | Signature and supporting tables found |
| 0.90-1.0 | Very High | Signature and most or all supporting tables found |

BifrostQL runs all enabled detectors and selects the result with the highest confidence above the minimum threshold (default: 0.5).

| Detector | Base score (signature tables only) | Supporting table bonus | Maximum score |
|----------|------------------------------------|------------------------|---------------|
| `wordpress` | `0.60` | Up to `+0.35` across 8 supporting tables (`postmeta`, `usermeta`, `comments`, `commentmeta`, `terms`, `termmeta`, `term_taxonomy`, `term_relationships`), averaged across detected prefixes, plus `+0.05` when more than one prefix matches | `0.95` single-site; `1.0` multisite |
| `drupal` | `0.65` | Up to `+0.30` across 25 supporting tables | `0.95` |

## Prefix-aware linking

Most applications use a consistent table prefix. WordPress uses `wp_` by default, but supports custom prefixes. Multisite WordPress installations use multiple prefixes (`wp_`, `wp_2_`, `wp_3_`).

BifrostQL detects these prefixes and scopes auto-linking within prefix groups:

- `wp_users` and `wp_usermeta.user_id` are linked because both belong to the `wp_` group
- `wp_2_posts` and `wp_2_postmeta.post_id` are linked within the `wp_2_` group
- Cross-group auto-links are suppressed to avoid false matches

Foreign keys declared in the database still cross prefix boundaries. For WordPress multisite, `WordPressDetector` only detects a prefix when all three signature tables (`{prefix}users`, `{prefix}posts`, and `{prefix}options`) exist under that prefix, and it only injects synthetic foreign keys when both the child and parent tables belong to that same prefix. It does not inject cross-prefix links such as `wp_2_posts.post_author` to `wp_users.ID`.

## Configuration

App-schema settings are model-level metadata rules placed in the `BifrostQL:Metadata` array in `appsettings.json` with the `:root` selector (see [Metadata rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax)).

### Global toggle

Detection is enabled by default. Only `disabled` (case-insensitive) turns it off; any other value or omitting the key leaves detection enabled:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { auto-detect-app: disabled; }"
    ]
  }
}
```

Setting `auto-detect-app: disabled` also overrides `app-schema`. With detection disabled, BifrostQL leaves all tables visible with standard prefix-group detection (prefixes ending in `_` shared by three or more tables) and name-based auto-linking, with no injected foreign keys, hidden-table markers, labels, or EAV flattening.

If a non-WordPress or non-Drupal database triggers a false positive because it contains all three signature tables of a built-in detector, add `":root { auto-detect-app: disabled; }"` to `BifrostQL:Metadata` and reload the model.

### Restrict to a specific detector

To run only one built-in detector (`wordpress` or `drupal`) and skip the others, set `app-schema`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { app-schema: wordpress; }"
    ]
  }
}
```

Setting `app-schema` does not bypass the detection scan. The named detector still inspects the database's tables and must find its signature tables with a confidence score of at least `0.5`; otherwise nothing is applied. An unrecognized name (such as `none`) matches no detector and applies nothing. When `auto-detect-app: disabled` is also set, `auto-detect-app` takes precedence and no detector runs.

### Manual prefix groups

For custom applications that aren't auto-detected, you can define prefix groups manually:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { prefix-groups: myapp_=myapp, v2_=v2; }"
    ]
  }
}
```

This tells BifrostQL to scope auto-linking so that `myapp_users` and `myapp_orders` link to each other, but not to `v2_users`. A trailing `_` is appended automatically if omitted. Manual groups take precedence over detected groups: app detection only appends prefixes not already listed.

Model load checks every entry: one that is not `prefix=group`, or whose prefix matches no table, fails startup with the offending entry.

### Inspecting detection results

After detection runs and matches, model build writes two read-only keys into `IDbModel.Metadata`:

- `detected-app`: matched detector name (`wordpress` or `drupal`)
- `detection-confidence`: confidence score from `0.5` to `1.0`

Nothing in BifrostQL reads these keys back, so setting them manually has no effect. Use `app-schema` to restrict detection to a specific detector.

In host code, read `model.GetMetadataValue("detected-app")` and `model.GetMetadataValue("detection-confidence")` on the loaded `IDbModel`. To inspect scores from every enabled detector (including matches below `0.5`), call `AppSchemaDetectionService.Default.DetectAll(tables, dbMetadata, existingSchemas)`.

Over GraphQL, model-level `:root` metadata is not exposed on a root field, but `_dbSchema` (see [_dbSchema Reference](/BifrostQL/reference/db-schema/)) shows the applied effects: injected relationships appear in `singleJoins` and `multiJoins` with `relationshipKind: "foreign-key"`, and admin callers can read table-level `metadata` pairs such as `label`, `visibility`, and `eav-parent`.

## Supported applications

| Application | App name | Signature tables | Features |
|-------------|----------|------------------|----------|
| WordPress | `wordpress` | `{prefix}users`, `{prefix}posts`, `{prefix}options` | 10 synthetic FKs, 4 hidden Action Scheduler tables, 12 table labels, 4 EAV meta pairs |
| Drupal | `drupal` | `node`, `node_field_data`, `users_field_data` | 12 synthetic FKs, hidden cache and runtime tables, 12 table labels |

### WordPress configuration

For each detected prefix (for example, `wp_`), `WordPressDetector` applies the following when the referenced tables exist under that prefix:

- Synthetic foreign keys (10): `posts.post_author` -> `users.ID`, `posts.post_parent` -> `posts.ID`, `postmeta.post_id` -> `posts.ID`, `usermeta.user_id` -> `users.ID`, `comments.comment_post_ID` -> `posts.ID`, `comments.user_id` -> `users.ID`, `commentmeta.comment_id` -> `comments.comment_ID`, `termmeta.term_id` -> `terms.term_id`, `term_taxonomy.term_id` -> `terms.term_id`, and `term_relationships.term_taxonomy_id` -> `term_taxonomy.term_taxonomy_id`.
- Hidden tables (4 exact prefixed names marked `visibility: hidden`): `{prefix}actionscheduler_actions`, `{prefix}actionscheduler_claims`, `{prefix}actionscheduler_groups`, and `{prefix}actionscheduler_logs`.
- EAV meta pairs (4, each using `meta_key` and `meta_value`): `{prefix}postmeta` -> `{prefix}posts` (`post_id`), `{prefix}usermeta` -> `{prefix}users` (`user_id`), `{prefix}termmeta` -> `{prefix}terms` (`term_id`), and `{prefix}commentmeta` -> `{prefix}comments` (`comment_id`).
- Table labels (12): `posts`, `postmeta`, `users`, `usermeta`, `comments`, `commentmeta`, `options`, `terms`, `termmeta`, `term_taxonomy`, `term_relationships`, and `links`.

- Column metadata `type: php_serialized` and `format: php` on `meta_value` in `{prefix}postmeta`, `{prefix}usermeta`, `{prefix}termmeta` and `{prefix}commentmeta`, and on `{prefix}options.option_value`.

PHP serialized strings in WordPress options and meta values are returned as stored; BifrostQL does not deserialize them server-side. See the [WordPress Database Guide](/BifrostQL/guides/wordpress/) for query examples.

### Drupal configuration

`DrupalDetector` matches unprefixed tables (case-insensitive) and applies the following when the referenced tables exist:

- Synthetic foreign keys (12): `node_field_data.uid` -> `users_field_data.uid`, `node_field_data.vid` -> `node_revision.vid`, `node_revision.nid` -> `node.nid`, `node_field_revision.nid` -> `node.nid`, `node_field_revision.vid` -> `node_revision.vid`, `taxonomy_term_field_data.vid` -> `taxonomy_vocabulary.vid`, `taxonomy_term_hierarchy.tid` -> `taxonomy_term_field_data.tid`, `taxonomy_index.nid` -> `node_field_data.nid`, `taxonomy_index.tid` -> `taxonomy_term_field_data.tid`, `comment_field_data.entity_id` -> `node_field_data.nid`, `comment_field_data.uid` -> `users_field_data.uid`, and `comment_entity_statistics.entity_id` -> `node_field_data.nid`.
- Hidden tables (case-insensitive prefix match, marked `visibility: hidden`): any table starting with `cache_`, `semaphore`, `queue`, `sessions`, or `watchdog`.
- Table labels (12): `node`, `node_field_data`, `node_access`, `node_revision`, `node_field_revision`, `users`, `users_field_data`, `taxonomy_term_field_data`, `taxonomy_term_hierarchy`, `taxonomy_index`, `comment_field_data`, and `comment_entity_statistics`.

## Custom applications

Built-in auto-detection supports only WordPress and Drupal. Model load calls the static `AppSchemaDetectionService.Default` instance, which holds `WordPressDetector` and `DrupalDetector` with no host registration seam for custom `IAppSchemaDetector` implementations.

For custom applications, configure `prefix-groups` on `:root` together with explicit table and column metadata rules (`visibility: hidden`, `label`, `many-to-many`, and `eav-*`) in `BifrostQL:Metadata`. See the [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) for every accepted key.

## See also

- [WordPress Database Guide](/BifrostQL/guides/wordpress/): working with WordPress databases
- [EAV Tables as a GraphQL JSON _meta Field](/BifrostQL/concepts/eav-meta/): how `eav-*` metadata flattens meta tables into `_meta`
- [Automatic Table Joins](/BifrostQL/guides/joins/): foreign-key, name-based, and explicit join configuration
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): every accepted model, table, and column metadata key
- [Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax): `BifrostQL:Metadata` rule syntax
