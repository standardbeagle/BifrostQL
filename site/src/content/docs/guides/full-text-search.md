---
title: "Cross-Database Full-Text Search (_search) in BifrostQL"
description: "Enable BifrostQL _search full-text filtering across SQL Server, PostgreSQL GIN, MySQL FULLTEXT, and SQLite FTS5 with parameterized queries and tenant scoping."
---

BifrostQL exposes cross-dialect full-text search through a single table-scoped filter
operator, `_search`. You declare which columns are searchable with one metadata key; the
operator then appears on that table's GraphQL filter input and lowers to the native
full-text predicate of whichever database backs the profile (SQL Server, PostgreSQL,
MySQL, or SQLite). The query terms are always bound as SQL parameters, and the search
predicate composes as an AND with tenant, policy, and soft-delete scoping — a search can
never return a row the caller could not otherwise see.

## Declaring searchable columns

Mark a table searchable in `BifrostQL:Metadata` in `appsettings.json` with the table-level
`search` metadata key — a comma-separated list of the string columns the operator matches
against:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.articles { search: title,body; search-language: english }"
    ]
  }
}
```

| Key | Scope | Format | Default | Behaviour |
|---|---|---|---|---|
| `search` | Table (`schema.table`) | Comma-separated database column names (for example, `title,body`) | None (table is not searchable) | Opts the table into `_search` and names the columns searched. |
| `search-language` | Table (`schema.table`) | PostgreSQL `regconfig` name (for example, `english`, `simple`, `german`) | None (PostgreSQL server default) | Written into the SQL as the constant `'<name>'::regconfig`. Ignored by SQL Server, MySQL, and SQLite. |

Model load checks these rules and fails with a `ModelConfigValidationException` on a violation:

- Every named column must exist on the table and have an accepted string type:
  `char`, `character`, `character varying`, `citext`, `clob`, `longtext`, `mediumtext`,
  `nchar`, `ntext`, `nvarchar`, `text`, `tinytext`, or `varchar`. Numeric, date, and other
  non-string columns are rejected.
- Duplicate column names in `search` are rejected (matched case-insensitively) rather than
  deduplicated, and a `search` value that names no columns (such as `","`) is rejected.
- A miscased or unknown metadata key (`Search`, `serach`) fails model load with a
  `ModelConfigValidationException`.
- `search-language` is optional. Model load rejects a value that is not an unquoted
  identifier, optionally schema-qualified (`english` and `pg_catalog.simple` are accepted;
  `"English"` or `eng lish` are not). Whether the configuration exists is not checked, so
  on PostgreSQL an unknown configuration name fails at query time with a database error
  (`DATABASE_ERROR`). SQL Server, MySQL, and SQLite ignore `search-language`.

Once declared, the table's filter input gains a `_search: String` argument:

```graphql
query {
  articles(filter: { _search: "quick brown \"lazy dog\"" }) {
    data { id title }
  }
}
```

Sample response:

```json
{
  "data": {
    "articles": {
      "data": [
        { "id": 14, "title": "Quick brown fox and the lazy dog" }
      ]
    }
  }
}
```

Combine `_search` with column filters, `sort`, and paging (`limit`, `offset`, `total`) on
the same query:

```graphql
query {
  articles(
    filter: { _search: "quick brown", status: { _eq: "published" } }
    sort: [created_at_desc]
    limit: 20
    offset: 0
  ) {
    total
    data { id title created_at }
  }
}
```

Sample response:

```json
{
  "data": {
    "articles": {
      "total": 2,
      "data": [
        { "id": 14, "title": "Quick brown fox notes", "created_at": "2026-11-18T10:30:00Z" },
        { "id": 7, "title": "Brown optics quick guide", "created_at": "2026-11-12T08:15:00Z" }
      ]
    }
  }
}
```

`_search` is table-scoped (it spans several columns), unlike the per-column operators
(`_eq`, `_contains`, …). It appears only on searchable tables and never on a per-column
`FilterType…Input`.

## Query semantics (the same on every engine)

The four databases' native full-text query languages disagree about how a multi-word
query is interpreted. BifrostQL pins one semantic and lowers to it explicitly on every
engine, so identical input produces the same logical result set regardless of backend:

- **Terms** are separated by whitespace.
- **Multiple terms are ANDed** — a row matches only when every term matches at least one
  searchable column. (`quick brown` ⇒ must contain "quick" and "brown".) Conjunctive
  "narrow as I type" is the intuitive default, and widening it later would be
  non-breaking whereas narrowing it would not.
- **A double-quoted run is a contiguous phrase** — `"lazy dog"` matches those words
  adjacent, in order. Whitespace inside the quotes is literal. An unbalanced trailing
  quote is treated as closing a phrase at the end of the query string.
- **Matching is case-insensitive.**
- **Empty or whitespace-only `_search`** adds no predicate (the query is unfiltered by
  search), rather than matching everything or nothing by accident.

Example: `_search: "quick brown \"lazy dog\""` matches rows where some searchable column
contains "quick", and some contains "brown", and some contains the exact phrase
"lazy dog".

### Relevance ranking is out of scope

`_search` filters rows and exposes no relevance score. Relevance-ranked ordering is not
supported yet; compose `_search` with an explicit `sort:` argument (for example,
`sort: [created_at_desc]`) and page with `limit` and `offset`.

## Security: `_search` is always scoped

Tenant, authorization policy, and soft-delete filters are always ANDed with `_search`,
never ORed or replaced. When a query runs, the tenant filter (`tenant-filter`),
authorization policy (`policy-*`), and soft-delete filter (`soft-delete`) each contribute
a predicate that is ANDed with the query's own filter (see
[priority ordering](/BifrostQL/guides/modules/#priority-bands)). BifrostQL wraps the
multi-column search predicate in parentheses so it can never bind more loosely than the
scoping predicates it is ANDed with:

```sql
-- correct (what BifrostQL emits): the search predicate is wrapped
WHERE tenant_id = @t AND (deleted_at IS NULL) AND ( <full-text predicate> )
```

Search columns come only from the validated `search` metadata, so no client-supplied
identifier ever reaches the SQL predicate. Every query term is bound as a SQL parameter
and never concatenated into SQL. Because each engine's full-text query grammar
(PostgreSQL `tsquery`, SQLite FTS5 `MATCH`, SQL Server `CONTAINS`, and MySQL boolean-mode
`AGAINST`) is injectable even as text, BifrostQL neutralizes every term value by binding
it as a quoted phrase (neutralizing operators and wildcards such as `*`) or passing it
through `plainto_tsquery` / `phraseto_tsquery`.

## Per-database index prerequisite (required)

`_search` lowers to each engine's native full-text facility, and every engine expects a
full-text index on the searchable columns. BifrostQL does not create these indexes;
create them once per searchable table before enabling search. Without the index, SQL
Server, MySQL, and SQLite queries fail with a database error (or, for an unpopulated
SQLite FTS5 table, match nothing), while PostgreSQL falls back to a sequential scan.

### SQL Server — full-text catalog + index

```sql
CREATE FULLTEXT CATALOG ftCatalog AS DEFAULT;
CREATE FULLTEXT INDEX ON dbo.articles (title, body)
    KEY INDEX PK_articles ON ftCatalog;
```

`_search` emits `CONTAINS(([articles].[title], [articles].[body]), @p)` per term, ANDed,
with each term bound as a double-quoted phrase. Requires the SQL Server Full-Text Search
feature to be installed.

### PostgreSQL — GIN index on the tsvector

```sql
CREATE INDEX articles_fts_idx ON articles
    USING GIN (to_tsvector('english', coalesce(title,'') || ' ' || coalesce(body,'')));
```

When `search-language` is set, `_search` wraps every searchable column in `coalesce` so a
`NULL` column does not null out the document vector, and emits:

```sql
(to_tsvector('english'::regconfig, coalesce("articles"."title", '') || ' ' || coalesce("articles"."body", ''))) @@ plainto_tsquery('english'::regconfig, @p0)
```

Quoted phrases use `phraseto_tsquery` instead of `plainto_tsquery`, and multiple terms are
ANDed.

With `search-language` set, the configuration is a constant in the SQL text, so the
planner matches this expression to the index above when the index uses the same
configuration and the same columns in the same order as `search`. With `search-language`
omitted, BifrostQL emits the one-argument
`to_tsvector(coalesce("articles"."title", '') || ' ' || coalesce("articles"."body", ''))`
and `plainto_tsquery(@p)` / `phraseto_tsquery(@p)` forms. Those depend on
`default_text_search_config` and cannot use an expression index, so set `search-language`
on any PostgreSQL table you search.

### MySQL / MariaDB — FULLTEXT index

```sql
ALTER TABLE articles ADD FULLTEXT INDEX articles_fts (title, body);
```

`_search` emits ``MATCH(`articles`.`title`, `articles`.`body`) AGAINST(@p IN BOOLEAN MODE)``
per term, ANDed. Boolean mode is used so the pinned multi-term AND semantic holds
regardless of MySQL's natural-language relevance scoring. The FULLTEXT index must cover
exactly the searchable columns.

### SQLite — FTS5 external-content virtual table

SQLite full-text lives in a separate FTS5 virtual table. BifrostQL targets an
external-content index named `<table>_fts` whose `rowid` maps to the base table's integer
primary key. Set `content_rowid` to the name of the base table's own integer primary key
column (`Id` in the example below):

```sql
CREATE VIRTUAL TABLE articles_fts USING fts5(
    title, body, content='articles', content_rowid='Id'
);

-- keep it in sync (triggers), or rebuild after bulk load:
INSERT INTO articles_fts(articles_fts) VALUES('rebuild');
```

In production, keep `articles_fts` synchronized with three triggers on the base table (replace
`Id` with your table's integer primary key column):

```sql
CREATE TRIGGER articles_ai AFTER INSERT ON articles BEGIN
    INSERT INTO articles_fts(rowid, title, body)
    VALUES (new.Id, new.title, new.body);
END;

CREATE TRIGGER articles_ad AFTER DELETE ON articles BEGIN
    INSERT INTO articles_fts(articles_fts, rowid, title, body)
    VALUES ('delete', old.Id, old.title, old.body);
END;

CREATE TRIGGER articles_au AFTER UPDATE ON articles BEGIN
    INSERT INTO articles_fts(articles_fts, rowid, title, body)
    VALUES ('delete', old.Id, old.title, old.body);
    INSERT INTO articles_fts(rowid, title, body)
    VALUES (new.Id, new.title, new.body);
END;
```

`_search` emits `"articles"."Id" IN (SELECT "rowid" FROM "articles_fts" WHERE "articles_fts" MATCH @p)`
per term, ANDed. Because FTS5 external content correlates on a single integer rowid, the
base table must have a single-column integer primary key. Unlike the column validation
rules checked at model load, this primary-key check runs at query time inside the SQLite
dialect and throws:

> `SQLite full-text search (_search) on table '<table>' requires a single-column primary key: the FTS5 external-content index correlates rows by a single integer rowid, so a composite or missing primary key is unsupported. Use a single INTEGER PRIMARY KEY, or remove the 'search' metadata from this table.`

The `rebuild` statement above is convenient for bulk loads and tests; the triggers keep
the index current across normal inserts, updates, and deletes.

## Behaviour and limits

- **Read-side only:** `_search` appears on table filter inputs (`TableFilter<table>Input`),
  which cover list queries, `<table>Aggregate`, `<table>Pivot`, and nested collection
  fields. It does not affect mutations.
- **`and` / `or` combiners and relationship filters:** `_search` composes freely inside
  table-level `and` and `or` filter lists and on nested to-many or many-to-many
  collection fields (`filter:` on a child collection). Filtering a table through a
  relationship sub-filter on a linked searchable table (for example,
  `comments(filter: { articles: { _search: "..." } })`) is not supported and fails at execution time
  with an unsupported relationship-filter shape error.
- **Missing index errors:** When a table declares `search` without the required database
  index or FTS5 virtual table, the database error reaches GraphQL clients as
  `extensions.code: "DATABASE_ERROR"` with the generic message
  `"A database error occurred while processing the request."` (see
  [Error codes](/BifrostQL/reference/graphql-api/#error-codes)). The underlying driver
  error is logged on the server; set `BIFROST_EXPOSE_DB_ERRORS=true` only for local
  debugging.

## See also

- [GraphQL Filtering, Sorting, and Paging](/BifrostQL/guides/queries/) — column filter operators, `and`/`or` combiners, `sort`, and pagination.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#full-text-search) — full allow-list of metadata keys and scopes.
- [Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax) — `appsettings.json` structure and metadata rule syntax.
- [Authorization Policies](/BifrostQL/guides/authorization/) — row and column authorization policies that compose with `_search`.
- [Module System](/BifrostQL/guides/modules/) — tenant isolation, soft delete, and filter priority ordering.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) — multi-tenant scoping patterns.
