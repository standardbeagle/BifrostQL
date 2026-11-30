---
title: "SqlExprBuilder: Portable SQL Expressions in C#"
description: "Build parameterized column expressions once with SqlExprBuilder and lower them to correct SQL on SQL Server, PostgreSQL, MySQL, and SQLite."
---

BifrostQL represents a column-level SQL expression — the kind a computed column or a custom
projection needs — as an immutable `SqlExpr` tree. The tree holds no dialect knowledge and emits no
SQL. Each shipped dialect lowers the same tree into its own parameterized SQL, so you describe an
expression once and it renders on SQL Server, PostgreSQL, MySQL, and SQLite.

This guide is for module authors. The builder, the nodes, and the lowering entry point are public
and reachable from an external assembly with no `InternalsVisibleTo` grant from `BifrostQL.Core`.

## The node set

`SqlExpr` is a closed hierarchy of immutable records. The full set:

| Node | Meaning |
|------|---------|
| `SqlExpr.Col` | A reference to a table column, validated against the table's real columns. |
| `SqlExpr.Param` | An explicitly bound parameter value with an optional provider DB type. |
| `SqlExpr.Lit` | A literal value — lowers to a bound parameter, never interpolated text. |
| `SqlExpr.Fn` | A function call over the closed allow-list (`UPPER`/`LOWER`/`LEN`/`BYTE_LEN`/`ABS`/`ROUND`/`COALESCE`). |
| `SqlExpr.Case` | `CASE operand WHEN … THEN … [ELSE …] END`, with `SqlExpr.CaseBranch` per WHEN/THEN. |
| `SqlExpr.Cast` | A CAST to a portable `SqlExprType` (`Text` / `Int`); the storage type is chosen per dialect. |
| `SqlExpr.Concat` | String concatenation, rendered with each dialect's own concat form. |
| `SqlExpr.DateAdd` | Adds a signed amount of a `DateUnit` to a temporal source. |
| `SqlExpr.DateDiff` | The whole-unit difference `end - start` between two temporal expressions. |
| `SqlExpr.DatePart` | Extracts a single `DateUnit` field (year, month, …) from a temporal source as an integer. |
| `SqlExpr.JsonGet` | Extracts a scalar from a JSON source at a validated `JsonPath`. |

`DateUnit` is a closed enum (`Year`/`Month`/`Day`/`Hour`/`Minute`/`Second`); `SqlExprType` is a
closed enum (`Text`/`Int`). Neither a unit nor a cast target can reach the SQL text as free-form
input — each dialect maps them to its own keyword.

## The fluent builder

`SqlExprBuilder` is the public entry point. Bind it to the `IDbTable` your expression targets with
`SqlExprBuilder.For(table)`, then build:

```csharp
using BifrostQL.Core.QueryModel;

var b = SqlExprBuilder.For(table);

// UPPER(customerName) — column referenced by its GraphQL name
Expr label = b.Col("customerName").Upper();

// CASE UPPER(customerName) WHEN 'VIP' THEN 'STAR:' || customerName
//   ELSE CAST(ROUND(total, 2) AS <text>) END
Expr expr = b.Case(b.Col("customerName").Upper())
    .When(b.Lit("VIP"), b.Concat(b.Lit("STAR:"), b.Col("customerName")))
    .Else(b.Col("total").Round(b.Lit(2)).Cast(SqlExprType.Text))
    .End();
```

`SqlExprBuilder` members:

| Method | Returns | Notes |
|--------|---------|-------|
| `SqlExprBuilder.For(IDbTable table)` | `SqlExprBuilder` | Binds the builder to the table schema. |
| `Col(string name)` | `Expr` | Resolves by GraphQL name first, then DB column name. |
| `Lit(object? value)` | `Expr` | Binds as a SQL parameter during lowering. |
| `Param(object? value, string? dbType = null)` | `Expr` | Explicitly bound parameter with optional provider DB type. |
| `Fn(string name, params Expr[] args)` | `Expr` | Exact case-sensitive allow-list lookup and arity check. |
| `Upper(Expr value)` / `Lower(Expr value)` / `Len(Expr value)` / `Abs(Expr value)` | `Expr` | Fluent shortcuts for single-argument allow-list functions. |
| `Round(Expr value, Expr digits)` | `Expr` | Portable two-argument `ROUND`. |
| `Coalesce(params Expr[] values)` | `Expr` | Requires at least two arguments. |
| `Concat(params Expr[] parts)` | `Expr` | Requires at least two parts. |
| `Cast(Expr value, SqlExprType targetType)` | `Expr` | Portable `CAST` to `Text` or `Int`. |
| `Case(Expr operand)` | `CaseBuilder` | Call `.When(when, then)` at least once, optional `.Else(value)`, then `.End()`. |
| `DateAdd(Expr source, DateUnit unit, Expr amount)` | `Expr` | Adds a signed `amount` of `unit` to `source`. |
| `DateDiff(DateUnit unit, Expr start, Expr end)` | `Expr` | Whole-unit difference `end - start`. |
| `DatePart(DateUnit unit, Expr source)` | `Expr` | Extracts `unit` from `source` as an integer. |
| `JsonGet(Expr source, params string[] path)` | `Expr` | Extracts a scalar along validated identifier segments. |

Each `Expr` also offers chaining methods: `.Upper()`, `.Lower()`, `.Len()`, `.Abs()`,
`.Round(digits)`, `.Coalesce(…)`, `.Concat(…)`, `.Cast(type)`, `.DateAdd(unit, amount)`,
`.DatePart(unit)`, and `.JsonGet(…path)`. `BYTE_LEN` has no fluent shortcut on `SqlExprBuilder` or
`Expr`; call it with `b.Fn("BYTE_LEN", value)`. The underlying tree is on `Expr.Node`, and `Expr`
implicitly converts to `SqlExpr`, so you can pass a built expression straight into anything that
takes a node.

### Eager, build-time validation

The builder validates each call at construction and throws `SqlExprBuildException` naming the
offending symbol:

```csharp
b.Col("no_such_column");                              // throws: names "no_such_column" and the table
b.Fn("BOGUS_FN", b.Col("customerName"));              // throws: names "BOGUS_FN"
b.Fn("UPPER", b.Col("customerName"), b.Lit(1));       // throws: "SQL function 'UPPER' expects exactly 1 argument(s)..."
```

- **Columns** resolve through the same authority the query path uses: GraphQL name first, then DB
  name (matching `ComputedColumnDefinition.ResolveDependencyColumn`). The resolved DB column name is
  stored in the node, so a tree built once lowers on every dialect without re-resolution.
- **Functions** are checked against `SqlExprFunctions` — the closed name + arity allow-list. Function
  names are case-sensitive (`SqlExprFunctions.IsKnown` uses exact `StringComparer.Ordinal` matching).
  Use `SqlExprFunctions.Names`, `SqlExprFunctions.IsKnown`, and `SqlExprFunctions.ValidateCall` to
  inspect it. `ROUND` requires the two-argument `(value, digits)` form and `COALESCE` requires at
  least two arguments, so a tree built once stays valid on all four dialects.

### JSON paths are validated too

`JsonGet` takes a `JsonPath` of identifier segments. Each segment must be a simple identifier
(`[A-Za-z_][A-Za-z0-9_]*`); an empty path or any segment containing quotes, brackets, dots, `$`, or
whitespace throws `BifrostExecutionError` (from `BifrostQL.Core.Resolvers`, distinct from
`SqlExprBuildException`) at construction, so client text can never inject SQL or JSON-path syntax:

```csharp
b.JsonGet(b.Col("payload"), "customer", "id");   // ok  -> $.customer.id
b.JsonGet(b.Col("payload"), "id'); DROP TABLE");  // throws BifrostExecutionError at construction
```

## Per-dialect support matrix

Every node lowers to each engine's native form. `Col`, `Param`, `Lit`, `Case`, and every
allow-listed `Fn` are supported everywhere; the rows below show where the spelling differs or a
node is unsupported.

| Node / case | SQL Server | PostgreSQL | MySQL | SQLite |
|-------------|-----------|-----------|-------|--------|
| `Fn("LEN", …)` | `LEN` | `LENGTH` | `LENGTH` | `LENGTH` |
| `Fn("BYTE_LEN", …)` (byte length of a binary value) | `DATALENGTH` | `LENGTH` | `LENGTH` | `LENGTH` |
| `Concat` | `a + b` | `a \|\| b` | `CONCAT(a, b)` | `a \|\| b` |
| `Cast(Text)` | `NVARCHAR(MAX)` | `TEXT` | `CHAR` | `TEXT` |
| `Cast(Int)` | `INT` | `INTEGER` | `SIGNED` | `INTEGER` |
| `DateAdd` | `DATEADD` | interval arithmetic (`INTERVAL`) | `DATE_ADD` | `datetime()` |
| `DatePart` | `DATEPART` | `EXTRACT` | `EXTRACT` | `strftime` (cast to integer) |
| `DateDiff` day/hour/minute/second | `DATEDIFF` | `FLOOR(EXTRACT(EPOCH …)/n)` | `TIMESTAMPDIFF` | `CAST(julianday-delta AS INTEGER)` |
| `DateDiff` **month / year** | supported | **NotSupported** | supported | **NotSupported** |
| `JsonGet` | `JSON_VALUE` | `->>` (jsonb) | `JSON_UNQUOTE(JSON_EXTRACT(…))` | `json_extract` |

A dialect that cannot lower a node throws `SqlExprLoweringNotSupportedException`, which names the
node and the dialect. It derives from `BifrostExecutionError`, so it travels the normal error
channel while still being catchable as a distinct not-supported condition.

### DateDiff: cross-engine semantics differ

`DateDiff` does not mean the same arithmetic on every engine, so choose the unit deliberately:

- **SQL Server** (`DATEDIFF`) counts **boundary crossings** — `DATEDIFF(year, '2020-12-31',
  '2021-01-01')` is `1` even though only one day elapsed.
- **MySQL** (`TIMESTAMPDIFF`) counts **whole elapsed units** — the same two dates give `0` years
  because a full year has not elapsed.
- **PostgreSQL** and **SQLite** compute day/hour/minute/second from an epoch / Julian-day delta.
  Whole **month** and **year** differences cannot be counted exactly from such a delta (calendar
  boundaries vary), so they throw `SqlExprLoweringNotSupportedException` by design. Use
  `DatePart`-based arithmetic instead when you need month/year deltas on those engines.

### DateDiff: FLOOR vs truncation on negative intervals

For a **negative** difference (`end` earlier than `start`) the two epoch/Julian engines round
differently:

- **PostgreSQL** wraps the delta in `FLOOR(…)`, which rounds toward **negative infinity** — a
  partial negative day becomes the *more negative* whole number.
- **SQLite** wraps it in `CAST(… AS INTEGER)`, which **truncates toward zero** — the same partial
  negative day becomes the *less negative* whole number.

So a sub-unit negative interval can differ by one between PostgreSQL and SQLite. If a signed
difference feeds downstream comparisons, normalize with `ABS` or compare against an inclusive bound
rather than relying on identical rounding across engines.

### JsonGet on PostgreSQL requires a jsonb-typed source

PostgreSQL lowers `JsonGet` with the `->>` operator, which addresses **json / jsonb** values. Point
it at a column whose type is `json` or `jsonb` (declare the column type accordingly). Applied to a
plain `text` column, PostgreSQL raises an *operator does not exist* type error at execution — the
value is never silently coerced. The other engines extract from their own JSON/text representation
via `JSON_VALUE` (SQL Server), `JSON_UNQUOTE(JSON_EXTRACT(…))` (MySQL), and `json_extract` (SQLite).

## Lowering and the third-party dialect extension point

You lower a tree through the dialect's public entry point:

```csharp
var parameters = new SqlParameterCollection();
string sql = dialect.LowerExpression(expr, table, parameters);
// `sql` is a parameterized fragment; every Lit/Param value is bound into `parameters`.
```

`SqlParameterCollection` lives in namespace `BifrostQL.Core.QueryModel` (defined in
`BifrostQL.Abstractions` and type-forwarded from `BifrostQL.Core`). In module and host code, obtain
the active `ISqlDialect` and `IDbTable` from the context already in scope:

- Inside an `IComputedColumnProvider`: `context.Table` and `context.ConnFactory?.Dialect`.
- Inside an `IMutationTransformer`: `table`, `context.Model.GetTableFromDbName(schema, dbName)`, and `context.Dialect`.
- Inside a custom `ResolverBase`: `var bifrost = new BifrostContextAdapter(context);` exposes `bifrost.Model` and `bifrost.ConnFactory.Dialect`.
- In programmatic reads via `IQueryIntentExecutor`: `await executor.GetModelAsync()` returns the endpoint's `IDbModel`.

Call `ISqlDialect.LowerExpression(SqlExpr, IDbTable, SqlParameterCollection, string? tableAlias = null)`
to render a tree. To add a dialect, derive from `SqlDialectBase` and override the hooks below.
`SqlDialectBase` implements `LowerExpression` as an exhaustive switch over the closed node set,
binding every value node as a parameter and validating every identifier:

- `MapFunctionName`, `RenderCastType`, `LowerConcat` — the ANSI-ish defaults are correct for most
  engines, so override only where yours differs (as SQL Server and MySQL do).
- `LowerDateAdd`, `LowerDateDiff`, `LowerDatePart`, and `LowerJsonGet` are abstract because the four
  engines share no spelling for date or JSON functions, so every dialect must supply its own. A
  dialect that cannot express a requested unit throws `SqlExprLoweringNotSupportedException`. Each
  hook receives the node and a `lowerOperand` callback; lower every operand through it, so column
  references keep the table alias and values stay bound as parameters.

Pass `tableAlias` when the fragment lands in a query that joins other tables: every column is then
written `"alias"."column"`, so a name the joined tables share cannot be ambiguous.

Any new dialect-specific hook declared `abstract` on `SqlDialectBase` must be implemented by every
derived dialect at compile time, and the default arm in `LowerExpression` throws
`BifrostExecutionError` for any unrecognized node type.

## Worked module example

A module that projects an order-status label as a computed expression column. It builds the tree
once against the table and hands it to the lowering machinery — no per-dialect branching in the
module:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

public static class OrderLabelExpression
{
    // Built once, dialect-agnostic. Renders correctly on all four engines.
    public static SqlExpr Build(IDbTable orders)
    {
        var b = SqlExprBuilder.For(orders);

        // COALESCE(UPPER(status), 'UNKNOWN') || ' #' || CAST(id AS <text>)
        return b.Coalesce(b.Col("status").Upper(), b.Lit("UNKNOWN"))
            .Concat(b.Lit(" #"), b.Col("id").Cast(SqlExprType.Text));
    }
}

// Lowering it (e.g. inside a resolver or a computed-column renderer):
var parameters = new SqlParameterCollection();
string fragment = dialect.LowerExpression(OrderLabelExpression.Build(ordersTable), ordersTable, parameters);
```

Lowering `OrderLabelExpression.Build(ordersTable)` with a fresh `SqlParameterCollection` binds two
parameters — `@p0 = "UNKNOWN"` and `@p1 = " #"` in `parameters.Parameters` — and produces:

| Dialect | Lowered SQL fragment |
|---------|----------------------|
| SQL Server | `COALESCE(UPPER([status]), @p0) + @p1 + CAST([id] AS NVARCHAR(MAX))` |
| PostgreSQL | `COALESCE(UPPER("status"), @p0) \|\| @p1 \|\| CAST("id" AS TEXT)` |
| MySQL | ``CONCAT(COALESCE(UPPER(`status`), @p0), @p1, CAST(`id` AS CHAR))`` |
| SQLite | `COALESCE(UPPER("status"), @p0) \|\| @p1 \|\| CAST("id" AS TEXT)` |

If `status` or `id` is not a real column, `SqlExprBuilder` throws `SqlExprBuildException` naming the
column the moment `Build` runs.

### Projecting the expression in a query

To run a `SqlExprBuilder` tree through BifrostQL's query pipeline (with tenant isolation,
soft-delete, and policy guards applied), wrap it in a `ComputedColumnDefinition` with
`ComputedColumnKind.Expression` and project it on a `GqlObjectQuery` via `IQueryIntentExecutor`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

IDbModel model = await queryIntentExecutor.GetModelAsync();
IDbTable ordersTable = model.GetTableFromDbName("dbo", "orders");

var orderLabel = new ComputedColumnDefinition(
    Name: "orderLabel",
    GraphQlType: "String",
    Kind: ComputedColumnKind.Expression,
    ExpressionOrProvider: "",
    Dependencies: new[] { "status", "id" })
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
```

List every column the tree reads in `Dependencies`. The column read guards and masks check the declared dependencies, not the expression tree, so a column left out is not checked against `policy-read-deny`.

To expose a declarative expression column directly on a table's generated GraphQL type (for
expressions that only need columns, literals, `||`, and the allow-listed functions), declare it with
`computed-expr` table metadata; see [Expression computed
columns](/BifrostQL/concepts/computed-columns-and-validation/#expression-computed-columns).

## Related

- [Computed Columns and Server Validation](/BifrostQL/concepts/computed-columns-and-validation/)
- [Cross-Database SQL Dialect Support](/BifrostQL/reference/dialects/)
- [BifrostQL Modules: Tenancy, Soft Delete & Audit Columns](/BifrostQL/guides/modules/)
- [Extending the Pipeline with C# Hooks](/BifrostQL/guides/extensibility/)
