---
title: "Full-Text Search (_search) in BifrostQL"
description: "Add table-level full-text search with BifrostQL's _search filter across PostgreSQL, SQL Server, MySQL, and SQLite."
---

Suppose your database stores articles or product descriptions and users need keyword and phrase search across several text columns. List those columns in `search` metadata, and BifrostQL adds a table-level `_search` filter backed by your database's full-text search. For per-column filters like `_eq` or `_contains`, see [Queries](/BifrostQL/guides/queries/).

BifrostQL doesn't create full-text indexes. SQL Server, MySQL, and SQLite need an index before the first search; PostgreSQL answers without one and is slow on a large table. If you already have a table, jump to [PostgreSQL](#postgresql), [SQL Server](#sql-server), [MySQL](#mysql), or [SQLite](#sqlite) for its index and metadata rule, then restart the host.

## Try it on PostgreSQL

This walkthrough runs on PostgreSQL and adds an `articles` table to the `shop` database from the [Quickstart](/BifrostQL/getting-started/), which has no long text columns. For SQL Server, MySQL, or SQLite, use a table of your own (the `CREATE TABLE` below is PostgreSQL's and uses `serial`), and apply the index and metadata rule in [Index setup by database](#index-setup-by-database) with your schema name (`dbo.articles` on SQL Server) and no `search-language`.

Create `articles` with a GIN index (an inverted index over document word vectors) on `title` and `body`; `tenant_id` and `deleted_at` are for the tenant example further down:

```sql
CREATE TABLE articles (
  id serial PRIMARY KEY,
  title text,
  body text,
  status text,
  tenant_id int,
  deleted_at timestamp,
  created_at timestamp
);

INSERT INTO articles (title, body, status, tenant_id, created_at) VALUES
  ('Quick brown fox', 'The lazy dog sleeps', 'published', 1, '2026-11-18'),
  ('Brown optics', 'A quick guide to the dog that is lazy', 'published', 1, '2026-11-12'),
  ('QUICK notes', NULL, 'draft', 2, '2026-11-01'),
  ('Running shoes', 'brown leather', 'published', 1, '2026-10-01');

CREATE INDEX articles_fts_idx ON articles
  USING GIN (to_tsvector('english', coalesce(title, '') || ' ' || coalesce(body, '')));
```

Add the table rule to `BifrostQL:Metadata` in `appsettings.json` and restart the host:

```json
{
  "BifrostQL": {
    "Metadata": [
      "public.articles { search: title,body; search-language: english }"
    ]
  }
}
```

After the restart, `articles` has a `_search: String` field on its table filter input. You can pair it with column filters, `sort`, `limit`, `offset`, and `total` in one query:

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

Both published rows containing `quick` and `brown` return, newest first:

```json
{
  "data": {
    "articles": {
      "total": 2,
      "data": [
        { "id": 1, "title": "Quick brown fox", "created_at": "2026-11-18T00:00:00" },
        { "id": 2, "title": "Brown optics", "created_at": "2026-11-12T00:00:00" }
      ]
    }
  }
}
```

Wrap words in double quotes when they need to appear adjacent and in order. Searching `"lazy dog"` matches only article 1 (`The lazy dog sleeps`), while unquoted `lazy dog` matches articles 1 and 2 because article 2 contains `the dog that is lazy`:

```graphql
query {
  articles(filter: { _search: "\"lazy dog\"" }) {
    data { id title }
  }
}
```

```json
{
  "data": {
    "articles": {
      "data": [
        { "id": 1, "title": "Quick brown fox" }
      ]
    }
  }
}
```

### If a query fails

- **Invalid metadata:** When model load rejects a `search` or `search-language` rule, the host stays up, logs the error, and answers every request with `"The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem."` Fix the rule and restart (see [Model load validation](#model-load-validation)).
- **Unknown field:** `In field '_search': Unknown field.` means the table has no `search` metadata, or `_search` is inside a per-column filter instead of the top-level `filter` object.
- **Database error (`DATABASE_ERROR`):** `extensions.code: "DATABASE_ERROR"` with `"A database error occurred while processing the request."` means the database rejected the query. Usual causes are a missing full-text index on SQL Server or MySQL, a MySQL `FULLTEXT` index whose columns don't match `search`, a missing `<table>_fts` table on SQLite, or an unknown `search-language` on PostgreSQL. Check the server log for the database error and see [Index setup by database](#index-setup-by-database).

## How `_search` matches rows

BifrostQL keeps quoted words together as a phrase and splits everything else at spaces. Every term is joined with `AND` and has to match somewhere in the row's searchable columns, and your database decides what a match is; on PostgreSQL and MySQL, a stopword (a very common word such as `the`) beside another term is ignored. Separate terms can match in different columns; a quoted phrase matches adjacent words in order within one column, including on PostgreSQL. Letter case is ignored on all four engines. An empty or whitespace-only `_search` adds no filter, even on SQL Server without an index.

Search operators and wildcards have no effect: `quick OR nothing` finds nothing in the sample rows because `nothing` isn't there, `brown -quick` doesn't exclude `quick`, and there is no prefix search (`qu*` and `quic` return no rows). The schema has no relevance score, so pass `sort`, `limit`, and `offset`.

| Engine | Stemming, stopwords, and short words |
|---|---|
| PostgreSQL | `english` stems words (`run` matches `Running shoes`). Stopwords alone find nothing. |
| MySQL | MySQL doesn't stem (`run` returns nothing for `Running shoes`) and skips words under 3 letters by default. Stopwords alone find nothing; BifrostQL knows only InnoDB's built-in stopword list, so a word on a list of your own can empty the result. |
| SQL Server | Any stopword empties the result; stemming and short words are decided by the index's language and stoplist. |
| SQLite | Decided by the FTS5 tokenizer. |

## Scoping and safety

Tenant filters (`tenant-filter`), soft-delete filters (`soft-delete`), and row-scope policies (`policy-row-scope`) always compose with `_search` using `AND`, because every read filter comes from the same filter chain. For example, add `tenant-filter: tenant_id; soft-delete: deleted_at` to `articles` and `:root { tenant-context-key: tenant }` to your metadata. With a `tenant` claim of `1` in the caller's token, soft-deleted rows stay hidden, and in the sample rows only tenant 2's `QUICK notes` is hidden, even with `or: [{ _search: "quick" }, { id: { _gt: 0 } }]`. See [Authorization Policies](/BifrostQL/guides/authorization/) for row-scope policies.

Searchable column names come only from validated `search` metadata, and every search term binds as a SQL parameter.

## Index setup by database

### PostgreSQL

Create a GIN index over the `to_tsvector(...)` expression matching your `search` columns and `search-language`:

```sql
CREATE INDEX articles_fts_idx ON articles
  USING GIN (to_tsvector('english', coalesce(title, '') || ' ' || coalesce(body, '')));
```

With `search-language: english`, BifrostQL puts all terms into one condition over the concatenated columns, using `plainto_tsquery` for single terms and `phraseto_tsquery` for quoted phrases:

```sql
to_tsvector('english'::regconfig, coalesce("title", '') || ' ' || coalesce("body", ''))
  @@ (plainto_tsquery('english'::regconfig, @p0) && phraseto_tsquery('english'::regconfig, @p1))
```

A quoted phrase adds a second condition checking each column alone, so a phrase can't match from the end of `title` into `body`.

Three parts of the index's `to_tsvector(...)` expression have to match so the index can be used: the `regconfig` (PostgreSQL's text-search configuration for tokenizing and stemming), the columns in the same order, and `coalesce` around each column so a `NULL` doesn't empty the vector. Without `search-language`, BifrostQL emits `to_tsvector(text)` and `plainto_tsquery(@p)` with the server default; PostgreSQL doesn't allow an index on that form, so an index on `to_tsvector('english', ...)` won't be used.

Add `"public.articles { search: title,body; search-language: english }"` to `BifrostQL:Metadata` and restart the host.

### SQL Server

SQL Server needs the Full-Text Search feature, a full-text catalog, and a full-text index. `KEY INDEX` takes the name of a unique index on one column that can't be null, such as the primary key's (`PK_articles` below):

```sql
CREATE FULLTEXT CATALOG ftCatalog AS DEFAULT;
CREATE FULLTEXT INDEX ON dbo.articles (title, body)
    KEY INDEX PK_articles ON ftCatalog;
```

`_search` emits `CONTAINS(([articles].[title], [articles].[body]), @p)` per term. Without the index, queries fail ([If a query fails](#if-a-query-fails)) and the server log records:

> `Cannot use a CONTAINS or FREETEXT predicate on table or indexed view 'dbo.articles' because it is not full-text indexed.`

Add `"dbo.articles { search: title,body }"` to `BifrostQL:Metadata` and restart the host.

### MySQL

Add a `FULLTEXT` index covering the exact columns in `search`:

```sql
ALTER TABLE articles ADD FULLTEXT INDEX articles_fts (title, body);
```

`_search` emits ``MATCH(`articles`.`title`, `articles`.`body`) AGAINST(@p IN BOOLEAN MODE)`` per term. A missing index or a column mismatch (such as `search: title` with an index on `title, body`) fails the query ([If a query fails](#if-a-query-fails)).

Add `"*.articles { search: title,body }"` (`*` stands for any schema) to `BifrostQL:Metadata` and restart the host.

### SQLite

SQLite uses an FTS5 (SQLite's full-text search extension) external-content virtual table named `<table>_fts`, mapped by `rowid` to the base table's single integer primary key (`content_rowid`):

```sql
CREATE VIRTUAL TABLE articles_fts USING fts5(
    title, body, content='articles', content_rowid='id'
);

-- populate after creation or bulk loads:
INSERT INTO articles_fts(articles_fts) VALUES('rebuild');
```

An FTS5 index created over existing rows is empty until `rebuild` (it matches nothing and raises no error). Keep it in sync across writes with three triggers:

```sql
CREATE TRIGGER articles_ai AFTER INSERT ON articles BEGIN
    INSERT INTO articles_fts(rowid, title, body)
    VALUES (new.id, new.title, new.body);
END;

CREATE TRIGGER articles_ad AFTER DELETE ON articles BEGIN
    INSERT INTO articles_fts(articles_fts, rowid, title, body)
    VALUES ('delete', old.id, old.title, old.body);
END;

CREATE TRIGGER articles_au AFTER UPDATE ON articles BEGIN
    INSERT INTO articles_fts(articles_fts, rowid, title, body)
    VALUES ('delete', old.id, old.title, old.body);
    INSERT INTO articles_fts(rowid, title, body)
    VALUES (new.id, new.title, new.body);
END;
```

`_search` emits `"articles"."id" IN (SELECT "rowid" FROM "articles_fts" WHERE "articles_fts" MATCH @p)` per term. Because `rowid` maps to one integer key, the base table needs a single-column `INTEGER PRIMARY KEY`; BifrostQL checks this at query time rather than at model load and fails composite or missing primary keys with:

> `SQLite full-text search (_search) on table '<table>' requires a single-column primary key: the FTS5 external-content index correlates rows by a single integer rowid, so a composite or missing primary key is unsupported. Use a single INTEGER PRIMARY KEY, or remove the 'search' metadata from this table.`

Without `articles_fts`, queries fail ([If a query fails](#if-a-query-fails)).

Add `"*.articles { search: title,body }"` to `BifrostQL:Metadata` and restart the host.

## Where `_search` works

`_search` is a field on the table's filter input for read queries: list queries, `<table>Aggregate`, nested collections, and inside `or` filters. Updates and deletes work by key and don't take `_search`.

Filtering a table through `_search` on a linked table isn't supported. For example, filtering `comments` through its linked `articles` table with `comments(filter: { articles: { _search: "..." } })` fails at execution time with:

> `Relationship filter on 'comments' via link 'articles' has an unsupported shape (filter type 'Search') and cannot be rendered.`

## Reference

### Metadata keys

| Key | Scope | Format | Default | Behavior |
|---|---|---|---|---|
| `search` | Table (`schema.table`) | Comma-separated column names (for example, `title,body`) | None (not searchable) | BifrostQL adds `_search` to the table's filter input and searches these columns. |
| `search-language` | Table (`schema.table`) | PostgreSQL `regconfig` name (for example, `english`, `simple`, `german`) | None (server default) | BifrostQL writes `'<name>'::regconfig` into PostgreSQL SQL; SQL Server, MySQL, and SQLite ignore it. |

### Model load validation

Model load validates `search` and `search-language` and logs a `ModelConfigValidationException` on any violation:

- Every column named in `search` must exist on the table and have an accepted string type: `bpchar`, `char`, `character`, `character varying`, `citext`, `clob`, `longtext`, `mediumtext`, `national char(acter) (varying)`, `native character`, `nchar`, `nchar varying`, `nclob`, `ntext`, `nvarchar`, `sysname`, `text`, `tinytext`, or `varchar`. Non-string columns such as `int` are rejected.
- Duplicate column names (matched case-insensitively) and empty lists such as `","` fail validation.
- Miscased or unknown keys (`Search`, `serach`) fail validation. Prefix custom metadata keys with `x-`, such as `x-serach`.
- `search-language` must be an unquoted identifier, optionally schema-qualified (`english` and `pg_catalog.simple` pass; `eng lish` fails). Model load doesn't check whether the configuration exists on PostgreSQL, so an unknown name fails at query time ([If a query fails](#if-a-query-fails); see [Error codes](/BifrostQL/reference/graphql-api/#error-codes)).

## Related

- [GraphQL Filtering, Sorting, and Paging](/BifrostQL/guides/queries/): column operators, `or` filters, sorting, and paging alongside `_search`, or single-column filtering without a full-text index.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#full-text-search): every allowed metadata key and its scope.
- [Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax): `appsettings.json` settings and metadata rule syntax.
- [Authorization Policies](/BifrostQL/guides/authorization/): row-scope and column access rules over searchable tables.
- [Module System](/BifrostQL/guides/modules/): `tenant-filter` and `soft-delete` rules on your tables.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/): tenant isolation schema patterns for a shared database.
