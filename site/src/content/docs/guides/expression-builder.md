---
title: "SqlExprBuilder: Portable SQL Expressions in C#"
description: "Write parameterized column expressions once with SqlExprBuilder and lower them to SQL on SQL Server, PostgreSQL, MySQL, and SQLite."
---

Suppose you're writing a C# extension for BifrostQL, like a custom projection or computed-column provider, and you need a column expression that runs on SQL Server, PostgreSQL, MySQL, and SQLite. Writing raw SQL strings forces you to branch per database engine and keep parameter binding right by hand. `SqlExprBuilder` solves that by building an immutable `SqlExpr` tree in C# with no dialect syntax. Each shipped dialect (one database engine's SQL translator) then lowers that tree into its own parameterized SQL.

You only need this page when you're building expressions in C# for programmatic queries, custom resolvers, or custom dialects. If you want a read-only calculated field on a table's GraphQL type, declare it in metadata with `computed-expr` ([Expression computed columns](/BifrostQL/concepts/computed-columns-and-validation/#expression-computed-columns)), or register a C# provider with `computed-plugin` ([Provider computed columns](/BifrostQL/concepts/computed-columns-and-validation/#provider-computed-columns)). The builder, node records, and lowering entry point are public in the `BifrostQL.Core` NuGet package, so external assemblies can reference `BifrostQL.Core` directly; a host that references `BifrostQL.Server` already has it.

## Build and lower an order label

To follow this walkthrough, you need an ASP.NET Core app serving the [Quickstart](/BifrostQL/getting-started/)'s `shop` database through BifrostQL (`AddBifrostQL` registers `IQueryIntentExecutor` for you). Save the helper class below in `OrderLabelExpression.cs`.

For this example, you'll build an `orderLabel` column on `dbo.orders` that formats each row like `OPEN #1` or `SHIPPED #2` using `COALESCE(UPPER(status), 'UNKNOWN') || ' #' || CAST(id AS <text>)`, where `<text>` stands for each engine's own text type. Bind `SqlExprBuilder.For` to the table's `IDbTable` (BifrostQL's schema description of a database table) and write the expression once with no per-dialect branching. The endpoint below calls `Build` to create a fresh tree for each request:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

public static class OrderLabelExpression
{
    // Written once, dialect-agnostic. Renders on all four engines.
    public static SqlExpr Build(IDbTable orders)
    {
        var b = SqlExprBuilder.For(orders);

        return b.Coalesce(b.Col("status").Upper(), b.Lit("UNKNOWN"))
            .Concat(b.Lit(" #"), b.Col("id").Cast(SqlExprType.Text));
    }
}
```

`SqlExprBuilder` checks column names as soon as `Build` runs (see [Checks before any SQL runs](#checks-before-any-sql-runs) for how `Col` resolves names). If `status` or `id` doesn't exist on `orders`, `Col` throws `SqlExprBuildException` naming the missing column and the table.

### Project the expression in an endpoint

To run that expression against live rows through BifrostQL's tenant isolation, soft-delete, and policy pipeline, inject `IQueryIntentExecutor` (the service that executes programmatic queries through that pipeline). Add these `using` directives at the top of `Program.cs`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
```

Then add this endpoint to `Program.cs` between `builder.Build()` and `app.Run()`, reading the caller's `UserContext` (their tenant, user, and role claims) from `await http.GetBifrostUserContextAsync()`:

```csharp
app.MapGet("/order-labels", async (HttpContext http, IQueryIntentExecutor queryIntentExecutor) =>
{
    IDictionary<string, object?> userContext = await http.GetBifrostUserContextAsync();
    IDbModel model = await queryIntentExecutor.GetModelAsync();
    IDbTable ordersTable = model.GetTableFromDbName("dbo", "orders");

    var orderLabel = new ComputedColumnDefinition(
        Name: "orderLabel",
        GraphQlType: "String",
        Kind: ComputedColumnKind.Expression,
        ExpressionOrProvider: "",
        Dependencies: Array.Empty<string>())
    {
        Expression = OrderLabelExpression.Build(ordersTable),
    };

    var query = new GqlObjectQuery
    {
        DbTable = ordersTable,
        SchemaName = ordersTable.TableSchema,
        TableName = ordersTable.DbName,
        GraphQlName = ordersTable.GraphQlName,
        ScalarColumns =
        {
            new GqlObjectColumn("id"),
            new GqlObjectColumn(orderLabel, "orderLabel"),
        },
    };

    QueryIntentResult result = await queryIntentExecutor.ExecuteAsync(new QueryIntent
    {
        Query = query,
        UserContext = userContext,
    });

    return Results.Json(result.Rows);
});
```

A few details shape that setup:

- `dbo` is SQL Server's default schema, while `public` is PostgreSQL's. `GetTableFromDbName` throws when the table isn't there; `TryGetTableFromDbName` doesn't.
- `ComputedColumnDefinition` requires all five constructor arguments. `Expression` is set in the object initializer because it's an optional property that only `ComputedColumnKind.Expression` uses, while `ExpressionOrProvider` (which names a C# provider for `ComputedColumnKind.Provider`) stays empty.
- `Dependencies` stays empty (`Array.Empty<string>()`) because BifrostQL reads the columns out of `Expression` itself. Any column the caller isn't allowed to read or sees masked under your [authorization policies](/BifrostQL/guides/authorization/) gets the same treatment inside an expression; only provider-backed computed columns rely on `Dependencies`.
- On `GqlObjectQuery`, `DbTable`, `SchemaName`, `TableName`, and `GraphQlName` identify which table to query, and `ScalarColumns` lists which columns to select. The second argument to `new GqlObjectColumn(orderLabel, "orderLabel")` names the key in each row dictionary on `result.Rows` (giving each row `"id"` and `"orderLabel"`), and `result.Sql` holds the parameterized SQL that ran.

Open `/order-labels`. Against `shop` on SQL Server, `result.Sql` holds this parameterized SQL:

```sql
SELECT
  [id] [id],
  COALESCE(UPPER([status]), @p0) + @p1 + CAST([id] AS NVARCHAR(MAX)) [orderLabel]
FROM [dbo].[orders]
ORDER BY [id] asc
OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY
```

Because `query` sets no explicit limit, BifrostQL applies its default 100-row window. The Quickstart's five seed rows in `dbo.orders` come back as:

```json
[
  { "id": 1, "orderLabel": "OPEN #1" },
  { "id": 2, "orderLabel": "SHIPPED #2" },
  { "id": 3, "orderLabel": "SHIPPED #3" },
  { "id": 4, "orderLabel": "OPEN #4" },
  { "id": 5, "orderLabel": "OPEN #5" }
]
```

### What each engine gets

The `/order-labels` endpoint lowers your expression for you and doesn't need the snippet below. In code that already holds an `ISqlDialect` and an `IDbTable`, such as a hook or a computed-column provider (see [Getting `ISqlDialect` and `IDbTable` in extension code](#getting-isqldialect-and-idbtable-in-extension-code) for every entry point), you can lower a tree directly through `ISqlDialect.LowerExpression` with an empty `SqlParameterCollection` (from `BifrostQL.Core.QueryModel`):

```csharp
var parameters = new SqlParameterCollection();
SqlExpr expression = OrderLabelExpression.Build(table);
string sql = dialect.LowerExpression(expression, table, parameters);
```

Lowering into that empty `SqlParameterCollection` binds `@p0 = "UNKNOWN"` and `@p1 = " #"` and produces each engine's native SQL. Every sample on this page starts with an empty `SqlParameterCollection`, so parameter numbers start at `@p0`. When you lower several expressions into one collection, the numbers keep counting up.

| Dialect | Generated SQL fragment |
|---------|------------------------|
| SQL Server | `COALESCE(UPPER([status]), @p0) + @p1 + CAST([id] AS NVARCHAR(MAX))` |
| PostgreSQL | `COALESCE(UPPER("status"), @p0) \|\| @p1 \|\| CAST("id" AS TEXT)` |
| MySQL | ``CONCAT(COALESCE(UPPER(`status`), @p0), @p1, CAST(`id` AS CHAR))`` |
| SQLite | `COALESCE(UPPER("status"), @p0) \|\| @p1 \|\| CAST("id" AS TEXT)` |

## Chaining expressions

Builder methods return an `Expr` wrapper that lets you chain calls like `.Upper()`, `.Round(...)`, and `.Cast(...)`. The underlying tree sits on `Expr.Node`, and `Expr` converts implicitly to `SqlExpr`, so you can pass a built `Expr` straight into any method that expects `SqlExpr`.

For a table with a text `customerName` column and a `DECIMAL`/`NUMERIC` or floating-point `total` column, you can save a chained `Expr` and pass it into a `CASE` expression that combines string concatenation, rounding, and a portable cast. On PostgreSQL, two-argument `ROUND` works on `real` and `double precision` columns as well as `numeric`, recognizing a float column directly and inside `ABS`, `ROUND`, and `COALESCE` (over anything else that produces a float, such as a `CASE`, PostgreSQL still refuses it):

```csharp
using BifrostQL.Core.QueryModel;

var b = SqlExprBuilder.For(table);

Expr label = b.Col("customerName").Upper();

// CASE UPPER(customerName) WHEN 'VIP' THEN 'STAR:' || customerName
//   ELSE CAST(ROUND(total, 2) AS <text>) END
Expr expr = b.Case(label)
    .When(b.Lit("VIP"), b.Concat(b.Lit("STAR:"), b.Col("customerName")))
    .Else(b.Col("total").Round(b.Lit(2)).Cast(SqlExprType.Text))
    .End();
```

On SQL Server, `expr` lowers to `CASE UPPER([customerName]) WHEN @p0 THEN @p1 + [customerName] ELSE CAST(ROUND([total], @p2) AS NVARCHAR(MAX)) END` with `@p0 = "VIP"`, `@p1 = "STAR:"`, and `@p2 = 2`. PostgreSQL and SQLite render `||` and `AS TEXT`, while MySQL renders `CONCAT(...)` and `AS CHAR`. On PostgreSQL, two-argument `ROUND` also casts the digit count to an integer: `ROUND("total", CAST(@p2 AS integer))` for `numeric`, or `CAST(ROUND(CAST("total" AS numeric), CAST(@p2 AS integer)) AS double precision)` for `real` and `double precision` (casting the value to `numeric` and the result back to `double precision`).

## Dates and JSON

Temporal expressions follow the same builder pattern using `DateUnit` values. For a table with date or timestamp columns `placed` and `shipped`:

```csharp
Expr dueDate = b.DateAdd(b.Col("placed"), DateUnit.Day, b.Lit(3));
Expr placedYear = b.DatePart(DateUnit.Year, b.Col("placed"));
Expr daysBetween = b.DateDiff(DateUnit.Day, b.Col("placed"), b.Col("shipped"));
```

`DateAdd` binds `@p0 = 3`, while `DatePart` and `DateDiff` bind no parameters. Both operands of `DateDiff` must be dates or timestamps: date and timestamp columns work on all four engines, whereas PostgreSQL refuses to subtract two text values. `DatePart` returns a whole number on all four engines; on PostgreSQL, seconds are rounded down.

| Dialect | `DateAdd` | `DatePart` | `DateDiff` (day) |
|---------|-----------|------------|------------------|
| SQL Server | `DATEADD(day, @p0, [placed])` | `DATEPART(year, [placed])` | `DATEDIFF(day, [placed], [shipped])` |
| PostgreSQL | `("placed" + (@p0 * INTERVAL '1 day'))` | `EXTRACT(YEAR FROM "placed")` | `FLOOR(EXTRACT(EPOCH FROM ("shipped" - ("placed" + INTERVAL '0'))) / 86400)` |
| MySQL | ``DATE_ADD(`placed`, INTERVAL @p0 DAY)`` | ``EXTRACT(YEAR FROM `placed`)`` | ``TIMESTAMPDIFF(DAY, `placed`, `shipped`)`` |
| SQLite | `datetime("placed", @p0 \|\| ' days')` | `CAST(strftime('%Y', "placed") AS INTEGER)` | `CAST((julianday("shipped") - julianday("placed")) * 1 AS INTEGER)` |

### Extracting JSON fields

`JsonGet` accepts identifier segments that build a validated `JsonPath`. Every segment must match `[A-Za-z_][A-Za-z0-9_]*`. An empty path or any segment that doesn't match that pattern throws `BifrostExecutionError` at construction, so client text can't inject SQL or JSON-path syntax. `BifrostExecutionError` lives in `BifrostQL.Core.Resolvers` and is separate from `SqlExprBuildException`:

```csharp
b.JsonGet(b.Col("payload"), "customer", "id");    // valid -> $.customer.id
b.JsonGet(b.Col("payload"), "id'); DROP TABLE");  // throws BifrostExecutionError at construction
```

For PostgreSQL's column-type requirement, see [`JsonGet` on PostgreSQL](#jsonget-on-postgresql-requires-a-json-or-jsonb-column).

## Checks before any SQL runs

`SqlExprBuilder` validates column names, function names, argument counts, and JSON path segments as you build the tree, so those errors fail at construction. Type or schema mismatches that the database enforces, such as [PostgreSQL's `JsonGet` column-type check](#jsonget-on-postgresql-requires-a-json-or-jsonb-column), fail when the query runs.

- **Column lookup**: `Col` resolves names through the same path queries use, checking the column's GraphQL name first and its database column name second. The node stores the resolved database column name, so the tree lowers on every dialect without re-resolving, even when a database column name contains spaces.
- **Bound values**: `Lit` and `Param` always lower to bound SQL parameters (`@p0`, `@p1`, and so on). Literal values never interpolate into SQL text.
- **Closed function allow-list**: `Fn` checks function names and argument counts against `SqlExprFunctions` when you build the tree (see [`SqlExpr` nodes and builder methods](#sqlexpr-nodes-and-builder-methods) for the allowed names and argument rules). Name matching is exact and case-sensitive, so `b.Fn("upper", ...)` throws. Use `SqlExprFunctions.Names`, `SqlExprFunctions.IsKnown`, and `SqlExprFunctions.ValidateCall` to inspect the allow-list in code.
- **Closed enums**: `DateUnit` (`Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`) and `SqlExprType` (`Text`, `Int`) are closed enums. Each dialect maps them to its own keywords, so no free-form unit or cast type reaches SQL text.

`computed-expr` metadata uses the same function list, matched without regard to case. When a rule uses an unknown function, the wrong number of arguments, or an unclosed string, BifrostQL refuses it as the model loads. The web host still starts and logs the problem, and that endpoint answers every request with HTTP 200 and `"The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem."` See [Invalid metadata rules](/BifrostQL/concepts/computed-columns-and-validation/#invalid-metadata-rules) for how to diagnose a rejected rule.

In C#, bad column names, unknown functions, wrong casing, and wrong argument counts throw `SqlExprBuildException` naming the offending symbol:

```csharp
b.Col("no_such_column");                              // throws SqlExprBuildException naming the column and table
b.Fn("BOGUS_FN", b.Col("customerName"));              // throws: "Unknown SQL function 'BOGUS_FN'. Allowed functions: ..."
b.Fn("UPPER", b.Col("customerName"), b.Lit(1));       // throws: "SQL function 'UPPER' expects exactly 1 argument(s) but was called with 2."
```

## Engine differences and limits

When a dialect can't lower a node or unit, it throws `SqlExprLoweringNotSupportedException`, naming the node and the dialect. Because it inherits from `BifrostExecutionError`, BifrostQL reports it like any other execution error, and you can still catch it on its own.

### `DateDiff` counts differently across engines

`DateDiff` maps to each database's native date difference function, and their rules differ across engines:

- **SQL Server** (`DATEDIFF`) counts crossed calendar boundaries. `DATEDIFF(year, '2020-12-31', '2021-01-01')` returns `1` even though only one day elapsed.
- **MySQL** (`TIMESTAMPDIFF`) counts whole elapsed units. The same two dates return `0` because a full year hasn't elapsed.
- **PostgreSQL** and **SQLite** compute day, hour, minute, and second differences from an epoch or Julian-day delta. Calendar month and year lengths vary, so whole-month and whole-year differences can't be computed accurately from a delta. Both dialects throw `SqlExprLoweringNotSupportedException` for `DateUnit.Month` and `DateUnit.Year` by design. Because `SqlExprBuilder` has no addition or subtraction operators, select the `DatePart` values as separate columns and calculate month or year differences in C#.

Because SQL Server counts crossed boundaries while the other engines count elapsed units, read both timestamps and do the rounding in C# whenever you need equal answers across every engine.

### Negative `DateDiff` intervals round differently

`DateDiff` returns a signed result, so swapping `start` and `end` changes its meaning. When `end` is earlier than `start`, PostgreSQL and SQLite round fractional negative values in opposite directions:

- **PostgreSQL** wraps the delta in `FLOOR(...)`, rounding toward negative infinity. A `-1.5` day interval evaluates to `-2`.
- **SQLite** wraps the delta in `CAST(... AS INTEGER)`, truncating toward zero. The same `-1.5` day interval evaluates to `-1` (matching MySQL's `TIMESTAMPDIFF`).

Applying `ABS` won't hide that difference, since `-2` becomes `2` on PostgreSQL while `-1` becomes `1` on SQLite. Putting the earlier date first as `start` only settles the rounding of negative gaps; SQL Server still counts crossed calendar boundaries, so read both timestamps into C# if you need identical answers or consistent signs across every engine.

### `JsonGet` on PostgreSQL requires a `json` or `jsonb` column

PostgreSQL lowers `JsonGet` with `->` for each intermediate segment and `->>` for the final segment, turning `b.JsonGet(b.Col("payload"), "customer", "id")` into `(("payload" -> 'customer') ->> 'id')`. Those operators only work on `json` or `jsonb` values. On a plain `text` column, the first step already fails when the query runs, and PostgreSQL never coerces the value silently. Declare the column as `json` or `jsonb` on PostgreSQL. SQL Server (`JSON_VALUE`), MySQL (`JSON_UNQUOTE(JSON_EXTRACT(...))`), and SQLite (`json_extract`) extract from their own JSON or text storage.

## Lowering directly and adding a custom dialect

The full lowering signature is `ISqlDialect.LowerExpression(SqlExpr, IDbTable, SqlParameterCollection, string? tableAlias = null)`. Pass `tableAlias` when the fragment lands in a joined query so every column is written with the alias prefix (for example, `[o].[status]` on SQL Server or `"o"."status"` on PostgreSQL and SQLite) and can't collide with columns from joined tables.

### Getting `ISqlDialect` and `IDbTable` in extension code

BifrostQL hands you the active table and dialect in each extension point:

- Inside an `IComputedColumnProvider`, `context.Table` holds the table and `context.ConnFactory?.Dialect` holds the dialect.
- Inside an `IMutationTransformer`, `table` and `context.Model.GetTableFromDbName(schema, dbName)` provide tables, and `context.Dialect` holds the dialect.
- Inside a custom `ResolverBase`, `var bifrost = new BifrostContextAdapter(context);` exposes `bifrost.Model` and `bifrost.ConnFactory.Dialect`.
- In programmatic reads via `IQueryIntentExecutor`, `await executor.GetModelAsync()` returns the endpoint's `IDbModel`.

### Extending `SqlDialectBase`

To support another database engine, derive from `SqlDialectBase` and register it with BifrostQL as described in [Cross-Database SQL Dialect Support](/BifrostQL/reference/dialects/). `LowerExpression` switches over the closed `SqlExpr` node set, binds every value as a parameter, and validates identifiers:

- `MapFunctionName`, `RenderCastType`, and `LowerConcat` have ANSI-style defaults, so override them only where your engine differs.
- `LowerDateAdd`, `LowerDateDiff`, `LowerDatePart`, and `LowerJsonGet` are abstract. Lower every operand through the `lowerOperand` callback so aliases and parameters stay intact, and throw `SqlExprLoweringNotSupportedException` when your engine can't express a unit.

## Reference

### `SqlExpr` nodes and builder methods

`SqlExpr` is a closed hierarchy of immutable records. Bind a builder with `SqlExprBuilder.For(IDbTable table)`; every builder method below returns `Expr` except `Case`, which returns `CaseBuilder`.

| Node | Builder method | Purpose and limits |
|------|----------------|--------------------|
| `SqlExpr.Col` | `Col(string name)` | `Col` references a table column (see [column lookup rules](#checks-before-any-sql-runs)). |
| `SqlExpr.Lit` | `Lit(object? value)` | `Lit` binds a literal value as a SQL parameter and never interpolates it. |
| `SqlExpr.Param` | `Param(object? value, string? dbType = null)` | `Param` binds an explicit parameter with an optional `System.Data.DbType` member name, spelled exactly (for example, `b.Param(DateTime.UtcNow, "DateTime2")`). |
| `SqlExpr.Fn` | `Fn(string name, params Expr[] args)` | `Fn` calls a case-sensitive allow-listed function: `UPPER`, `LOWER`, `LEN`, `BYTE_LEN`, or `ABS` (1 argument each), `ROUND` (1 or 2 arguments), or `COALESCE` (at least 2 arguments). Calling `ROUND(x)` with one argument rounds to a whole number. |
| `SqlExpr.Fn` (shortcuts) | `Upper`, `Lower`, `Len`, `Abs`, `Round(v, d)`, `Coalesce(...)` | These typed shortcuts call the matching allow-listed functions. `Round(v, d)` takes two arguments, so use `Fn("ROUND", v)` for one-argument rounding. |
| `SqlExpr.Concat` | `Concat(params Expr[] parts)` | `Concat` joins at least two strings with the engine's native concatenation syntax. |
| `SqlExpr.Cast` | `Cast(Expr value, SqlExprType targetType)` | `Cast` converts a value to `SqlExprType.Text` or `SqlExprType.Int`. |
| `SqlExpr.Case` (`CaseBranch`) | `Case(Expr operand)` | `Case` requires at least one `.When(when, then)`, takes an optional `.Else(value)`, and finishes with `.End()`. |
| `SqlExpr.DateAdd` | `DateAdd(Expr source, DateUnit unit, Expr amount)` | `DateAdd` adds a signed `DateUnit` offset to a date or timestamp expression. |
| `SqlExpr.DateDiff` | `DateDiff(DateUnit unit, Expr start, Expr end)` | `DateDiff` computes a signed `DateUnit` difference from `start` to `end`; engine rules vary ([`DateDiff` differences](#datediff-counts-differently-across-engines)). |
| `SqlExpr.DatePart` | `DatePart(DateUnit unit, Expr source)` | `DatePart` extracts a `DateUnit` field from a date or timestamp as a whole number on all four engines. |
| `SqlExpr.JsonGet` | `JsonGet(Expr source, params string[] path)` | `JsonGet` extracts a scalar along validated `JsonPath` identifier segments. |

Each `Expr` also offers chaining methods: `.Upper()`, `.Lower()`, `.Len()`, `.Abs()`, `.Round(digits)`, `.Coalesce(...)`, `.Concat(...)`, `.Cast(type)`, `.DateAdd(unit, amount)`, `.DatePart(unit)`, and `.JsonGet(...path)`.

### Per-dialect lowering matrix

`Col`, `Param`, `Lit`, `Case`, and every allow-listed `Fn` lower on all four engines. The rows below show where SQL spelling differs or where an engine throws `SqlExprLoweringNotSupportedException`.

`LEN` counts characters on all four engines, though SQL Server's `LEN` leaves out trailing spaces. `BYTE_LEN` is for binary values and has no fluent shortcut on `SqlExprBuilder` or `Expr`, so call it with `b.Fn("BYTE_LEN", value)`. On text values, `BYTE_LEN` differs per engine because PostgreSQL's and SQLite's `LENGTH` count characters there.

| Node / case | SQL Server | PostgreSQL | MySQL | SQLite |
|-------------|------------|------------|-------|--------|
| `Fn("LEN", ...)` (character count) | `LEN` | `LENGTH` | `CHAR_LENGTH` | `LENGTH` |
| `Fn("BYTE_LEN", ...)` (binary byte length) | `DATALENGTH` | `LENGTH` | `LENGTH` | `LENGTH` |
| `Fn("ROUND", x)` (whole number) | `ROUND(x, 0)` | `ROUND(x)` | `ROUND(x)` | `ROUND(x)` |
| `Fn("ROUND", x, d)` / `Round(x, d)` | `ROUND(x, d)` | `ROUND(x, CAST(d AS integer))`; for `real`/`double precision`: `CAST(ROUND(CAST(x AS numeric), CAST(d AS integer)) AS double precision)` | `ROUND(x, d)` | `ROUND(x, d)` |
| `Concat` | `a + b` | `a \|\| b` | `CONCAT(a, b)` | `a \|\| b` |
| `Cast(Text)` | `NVARCHAR(MAX)` | `TEXT` | `CHAR` | `TEXT` |
| `Cast(Int)` | `INT` | `INTEGER` | `SIGNED` | `INTEGER` |
| `DateAdd` | `DATEADD` | `INTERVAL` arithmetic | `DATE_ADD` | `datetime()` |
| `DatePart` | `DATEPART` | `EXTRACT` | `EXTRACT` | `CAST(strftime(...) AS INTEGER)` |
| `DateDiff` day / hour / minute / second | `DATEDIFF` | `FLOOR(EXTRACT(EPOCH ...)/n)` | `TIMESTAMPDIFF` | `CAST(julianday-delta AS INTEGER)` |
| `DateDiff` month / year | `DATEDIFF` | [**NotSupported**](#datediff-counts-differently-across-engines) | `TIMESTAMPDIFF` | [**NotSupported**](#datediff-counts-differently-across-engines) |
| `JsonGet` | `JSON_VALUE` | `->` per step, `->>` at leaf ([column type](#jsonget-on-postgresql-requires-a-json-or-jsonb-column)) | `JSON_UNQUOTE(JSON_EXTRACT(...))` | `json_extract` |

## Related

- [Computed Columns and Server Validation](/BifrostQL/concepts/computed-columns-and-validation/): Declare `computed-expr` metadata or provider-backed computed columns when you want a GraphQL field on a table.
- [Cross-Database SQL Dialect Support](/BifrostQL/reference/dialects/): Compare SQL Server, PostgreSQL, MySQL, and SQLite behavior across BifrostQL.
- [BifrostQL Modules: Tenancy, Soft Delete & Audit Columns](/BifrostQL/guides/modules/): See how built-in modules enforce tenancy, soft delete, and audit rules in the pipeline.
- [Extending the Pipeline with C# Hooks](/BifrostQL/guides/extensibility/): Register computed-column providers, mutation transformers, and custom resolvers.
