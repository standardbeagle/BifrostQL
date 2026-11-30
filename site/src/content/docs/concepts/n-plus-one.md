---
title: "Solving the GraphQL N+1 Query Problem in .NET"
description: "Learn how BifrostQL eliminates GraphQL N+1 queries without DataLoader by compiling nested selections into one SQL statement per table in a single round-trip."
---

The N+1 query problem is the most common performance issue in GraphQL APIs. BifrostQL compiles each request into one SQL statement per table and executes them in a single round-trip, without DataLoader wiring.

## What is the N+1 problem?

When a GraphQL resolver fetches a list and then resolves a related field for each item, the database sees 1 query for the list plus N queries for the related rows.

```graphql
{
  orders(limit: 50) {
    data {
      orderId
      customers {
        name
      }
    }
  }
}
```

A naive resolver executes:

1. `SELECT * FROM orders LIMIT 50` — 1 query
2. `SELECT * FROM customers WHERE customerId = @id` — repeated 50 times

That's **51 database round-trips** for a single GraphQL request. Add another joined table and it doubles. Nest three levels deep and it compounds further.

Each round-trip adds connection overhead, query parsing, and execution plan generation on top of network latency. Under load, N+1 patterns exhaust connection pools and saturate database CPU.

## How most tools address it

### DataLoader (batching and caching)

The standard approach, introduced by Facebook. DataLoader collects all keys requested during a single tick of the event loop, then issues one batched query per relationship depth.

```
Tick 1: SELECT * FROM orders LIMIT 50               → 1 query
Tick 2: SELECT * FROM customers WHERE id IN (...)    → 1 query (batched)
```

This reduces 51 queries to 2. But each nesting level adds another tick and another round-trip. A four-level deep query still makes four separate database calls. And every resolver that touches a database needs a DataLoader wired up — it's manual work that scales with your schema.

### Query compilation (GraphQL-to-SQL)

Tools like Hasura and PostGraphile take the opposite approach. They inspect the full GraphQL AST and compile it into a single SQL query with JOINs before any execution happens.

This eliminates N+1 entirely for supported databases, but ties you to a specific database engine and a specific query strategy. Complex queries can produce deeply nested SQL JOINs that the query planner struggles to optimize.

### ORM-level solutions

ORMs like Prisma offer eager loading (`include()`) and relation load strategies. Entity Framework has `.Include()`. These help but depend on the developer choosing the right loading strategy for each query path, and they don't integrate with GraphQL resolvers automatically.

## How BifrostQL solves it

BifrostQL uses a query-per-table approach with single round-trip execution. Like DataLoader, it issues one SQL statement per table; like query compilers, it plans the whole request before running anything.

### Step 1: Parse the full query tree

Before executing anything, BifrostQL parses the entire GraphQL request into a `GqlObjectQuery` tree structure. This gives it visibility into every table, join, filter, and sort across the entire request.

### Step 2: Generate one SQL statement per table

For each table referenced in the query, BifrostQL generates a single parameterized SQL statement. Join queries use correlated subqueries to scope child rows to their parents:

```sql
-- Query 1: Parent table
SELECT [orderId], [customerId] FROM [dbo].[orders]
  WHERE ... ORDER BY [orderId] asc OFFSET 0 ROWS FETCH NEXT 50 ROWS ONLY;

-- Query 2: Count
SELECT COUNT(*) FROM [dbo].[orders] WHERE ...;

-- Query 3: Joined table (customers scoped to the paged parent window)
SELECT [a].[JoinId] [src_id], [b].[name] AS [name]
  FROM (
    SELECT DISTINCT [JoinId]
    FROM (
      SELECT [customerId] AS [JoinId] FROM [dbo].[orders]
      WHERE ... ORDER BY [orderId] asc OFFSET 0 ROWS FETCH NEXT 50 ROWS ONLY
    ) [p]
  ) [a]
  INNER JOIN [dbo].[customers] [b] ON [a].[JoinId] = [b].[customerId];
```

The inner subquery applies the same filter, `ORDER BY` (with primary-key tie-break), `OFFSET`, and `FETCH NEXT` window as the parent query before `SELECT DISTINCT` deduplicates the join keys, so the joined statement fetches only the customers referenced by the paged parent rows.

### Step 3: Execute all statements in one round-trip

All generated SQL statements are concatenated and sent to the database as a single command:

```csharp
// Simplified from SqlExecutionManager.LoadDataInScopeAsync
command.CommandText = string.Join(";\r\n", sqlStatements);
await using var reader = await command.ExecuteReaderAsync(cancellationToken);
do
{
    while (await reader.ReadAsync(cancellationToken))
    {
        // Read rows for the current result set
    }
} while (await reader.NextResultAsync(cancellationToken));
```

The database returns multiple result sets from one `ExecuteReaderAsync` call across all four supported providers (SQL Server, PostgreSQL, MySQL, and SQLite). BifrostQL reads each result set sequentially with `NextResultAsync` and maps it back to the corresponding table in the query tree.

### Step 4: Assemble the response in memory

The `ReaderEnum` class stitches result sets together, matching child rows to parent rows using the `src_id` column generated in the join query. The final GraphQL response is assembled without any additional database calls.

### Paged nested collections

One-to-many and many-to-many nested collections return the same paged wrapper (`data`, `total`, `offset`, `limit`) as root table fields. A plain `LIMIT` or `FETCH NEXT` on a joined table would apply globally across all parent rows, allowing one parent's child rows to crowd out another's. Instead, `ISqlDialect.ConnectedPaging` wraps the joined query with SQL:2003 window functions — `ROW_NUMBER() OVER (PARTITION BY ... ORDER BY ...)` and `COUNT(*) OVER (PARTITION BY ...)` — partitioned by the parent join key, then filters the outer `SELECT` to each parent's requested row window. All four supported dialects share this implementation, so every parent receives its own page and per-parent `total` within the same single statement.

## What this means in practice

For the query at the top of this page, BifrostQL generates **3 SQL statements** (parent rows from `orders`, the root count query, and joined rows from `customers`) in **1 database round-trip**. Every root table field runs as a paged query and includes a count statement (on SQL Server, unfiltered counts read `sys.partitions` with a `COUNT(*)` fallback).

| Nesting depth | Tables queried | Naive resolvers | DataLoader | BifrostQL |
|--------------|---------------|----------------|------------|-----------|
| 1 level | orders → customers | 1 + N | 2 round-trips | 1 round-trip |
| 2 levels | orders → customers → addresses | 1 + N + N² | 3 round-trips | 1 round-trip |
| 3 levels | orders → customers → addresses → cities | 1 + N + N² + N³ | 4 round-trips | 1 round-trip |

The number of SQL statements scales with the number of **tables** in the query, not the number of **rows**. And all statements execute in a single round-trip regardless of depth.

### Row ceilings and depth limits

Every client-reachable read window passes through `GqlObjectQuery.ResolveRowWindow`:

- Omitting `limit` defaults to **100 rows**.
- Passing `limit: -1` or any value above the ceiling clamps to the model's `max-query-rows` metadata setting (default **10,000**). `limit: 0` returns no rows.
- The resolved window applies to the root query, the restricted join-id subquery, per-parent paged collections (per parent), and flat collections (globally).

To prevent deeply nested or wide selections from amplifying SQL work, `BifrostQL:MaxQueryDepth` caps selection nesting at **20** by default (`0` or negative values fall back to `20`, not unlimited), and `BifrostQL:MaxQueryComplexity` (off by default) enforces a GraphQL.NET complexity ceiling when set to a positive integer.

### Inspecting the generated SQL

To verify the batched SQL sent for each request, enable `LogSql` and lower `SlowQueryThresholdMs` to `0` in `appsettings.json`:

```json
{
  "BifrostQL": {
    "Logging": {
      "LogSql": true,
      "SlowQueryThresholdMs": 0
    }
  }
}
```

With these settings, `QueryLoggingObserver` logs the semicolon-joined `CommandText` batch at `Warning` level on `QueryPhase.AfterExecute`. Restore `LogSql` to `false` (the default) or `SlowQueryThresholdMs` to `1000` outside debugging. You can also register a custom `IQueryObserver` with `AddQueryObserver<T>()` and read `context.Sql` during `QueryPhase.AfterExecute`.

## Comparison with other GraphQL tools

| Tool | Platform | N+1 Strategy | Setup required | DB round-trips | Trade-offs |
|------|----------|-------------|----------------|---------------|------------|
| **DataLoader** | Any (JS, .NET, etc.) | Batch keys per resolver tick | One DataLoader per relationship | 1 per nesting level | Manual wiring; still multiple round-trips for deep queries |
| **Hasura** | Haskell / Docker | Compile full GraphQL AST to single SQL with JOINs | Zero (schema-driven) | 1 | PostgreSQL-centric; complex queries produce deeply nested JOINs |
| **PostGraphile** | Node.js | Look-ahead (V4) / Grafast planning (V5) | Zero (schema-driven) | 1 | PostgreSQL-only; planning engine changed between V4 and V5 |
| **Join Monster** | Node.js | Schema annotations generate SQL JOINs from AST | Medium — annotate every type | 1-2 | JS-only; large JOINs risk memory issues; community-maintained |
| **Prisma** | Node.js | Internal DataLoader + optional join strategy | Low-Medium — use `include()` | 1-2 | Tied to Prisma ORM |
| **Hot Chocolate** | .NET | DataLoader + Projections | Medium — register DataLoaders | 1 per nesting level | DataLoaders and projections don't fully integrate ([#6191](https://github.com/ChilliCream/graphql-platform/issues/6191)) |
| **BifrostQL** | .NET | Query-per-table, single round-trip batch | **Zero** — reads DB schema | **1** | SQL Server, PostgreSQL, MySQL, SQLite; .NET ecosystem |

### BifrostQL vs DataLoader

DataLoader is the standard N+1 solution, but it requires explicit setup. Every relationship needs a DataLoader registered, keys defined, and batch functions written. Miss one and you're back to N+1. DataLoader also can't eliminate the multiple-round-trip cost of deeply nested queries — each level of nesting is a separate database call.

BifrostQL requires no DataLoader layer at all. The query tree is analyzed upfront, and all SQL is generated and executed before any resolver runs.

### BifrostQL vs Hasura / PostGraphile

Hasura and PostGraphile take a similar philosophy — compile GraphQL to SQL from the database schema. The key differences:

- **Database support**: Hasura and PostGraphile are PostgreSQL-first. BifrostQL supports SQL Server, PostgreSQL, MySQL, and SQLite.
- **Query strategy**: Hasura compiles to a single SQL statement with nested JOINs. BifrostQL generates separate statements per table (avoiding deeply nested JOINs that can confuse query planners) but sends them all in one round-trip.
- **Platform**: Hasura is a standalone Docker service. PostGraphile is Node.js. BifrostQL is a .NET library that embeds into your ASP.NET Core app.

### BifrostQL vs Hot Chocolate

Hot Chocolate is the most popular GraphQL library in .NET. It provides DataLoader support through GreenDonut and projections through IQueryable. But:

- DataLoaders must be manually registered for each relationship
- Projections and DataLoaders don't fully integrate — you often end up choosing one or the other
- Each nesting level is still a separate database round-trip

BifrostQL reads foreign keys from your database schema and batches every joined table without per-relationship DataLoader registration.

## When query-per-table is the right approach

BifrostQL's strategy works best when:

- **You need zero-config GraphQL** from an existing database
- **Your queries join 2-5 tables** at moderate depth — the common case for application APIs
- **You want predictable database load** — the number of SQL statements is determined by schema structure, not data volume
- **You're in the .NET ecosystem** and want a library, not a separate service

Each joined table adds one SQL statement to the batch, so statement count grows linearly with the number of tables selected. Use `BifrostQL:MaxQueryDepth` (default `20`) and `BifrostQL:MaxQueryComplexity` to bound deeply nested or wide requests before SQL is generated.

## Related

- [Automatic Table Joins](/BifrostQL/guides/joins/) — foreign-key, explicit, composite-key, and many-to-many joins
- [Filtering, Sorting, and Paging](/BifrostQL/guides/queries/) — `limit`, `offset`, `sort`, and `filter` syntax
- [Configuration Reference](/BifrostQL/reference/configuration/) — `MaxQueryDepth`, `MaxQueryComplexity`, and `max-query-rows`
- [GraphQL API Limits](/BifrostQL/reference/graphql-api/#limits) — default windows, row ceilings, and batch caps
- [SQL Dialects](/BifrostQL/reference/dialects/) — dialect behavior across SQL Server, PostgreSQL, MySQL, and SQLite
- [Installation & Setup](/BifrostQL/getting-started/) — connect a database and run your first nested query
