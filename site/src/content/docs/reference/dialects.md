---
title: "SQL Dialect Support: SQL Server, PostgreSQL, MySQL, SQLite"
description: "Compare SQL Server, PostgreSQL, MySQL, and SQLite in BifrostQL: packages, quoting, pagination, row locks, type mapping, and custom providers."
---

BifrostQL supports SQL Server, PostgreSQL, MySQL/MariaDB, and SQLite by isolating database-specific SQL syntax behind `ISqlDialect`, paired with `ISchemaReader` and `ITypeMapper` on `IDbConnFactory`.

## Supported databases

| Database | Package | Provider keys (case-insensitive) | Underlying driver | Status |
|----------|---------|----------------------------------|-------------------|--------|
| SQL Server | `BifrostQL.SqlServer` | `sqlserver`, `mssql` | `Microsoft.Data.SqlClient` | Production |
| PostgreSQL | `BifrostQL.Ngsql` | `postgresql`, `postgres`, `npgsql`, `pgsql` | `Npgsql` | Production |
| MySQL / MariaDB | `BifrostQL.MySql` | `mysql`, `mariadb` | `MySqlConnector` | Production |
| SQLite | `BifrostQL.Sqlite` | `sqlite` | `Microsoft.Data.Sqlite` | Experimental |

MySQL and MariaDB share the `BifrostQL.MySql` package (`MySqlDialect`, `MySqlSchemaReader`, and `MySqlTypeMapper`).

SQLite is marked Experimental. It differs from the server databases in these ways: `LockRowAsync` is unsupported (`ROW_LOCK_UNSUPPORTED`), batches always take the per-row path rather than a set-based bulk fast path, `_search` requires a single-column integer primary key backed by an external-content FTS5 virtual table, and column types follow SQLite's dynamic type affinity rather than strict engine types.

## Installing a dialect

Add the dialect package alongside the core server package:

```bash
# SQL Server
dotnet add package BifrostQL.SqlServer

# PostgreSQL
dotnet add package BifrostQL.Ngsql

# MySQL
dotnet add package BifrostQL.MySql

# SQLite
dotnet add package BifrostQL.Sqlite
```

Dialect packages do not register themselves. In custom ASP.NET Core hosts (outside `BifrostQL.Host`, which registers all four), call `DbConnFactoryResolver.Register` once at startup for each installed dialect before building the host. Skipping registration throws `InvalidOperationException` (`No factory registered for provider '<Provider>'.`) during schema loading:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
```

Set `BifrostQL:Provider` in configuration, or omit it to let `DbConnFactoryResolver.DetectProvider` infer the provider from the connection string keys:

```json
{
  "BifrostQL": {
    "Provider": "postgres"
  }
}
```

Example connection strings per database (see [Configuration Reference](/BifrostQL/reference/configuration/#connection-string-formats) for details and TLS notes):

| Database | Example connection string | Auto-detection notes |
|----------|---------------------------|----------------------|
| SQL Server | `Server=localhost;Database=mydb;User Id=sa;Password=xxx` | Detected from `Server=`, `Data Source=`, `Initial Catalog=`, `Integrated Security=`, `Trusted_Connection=`, `TrustServerCertificate=`, or `User Id=`. |
| PostgreSQL | `Host=localhost;Port=5432;Database=mydb;Username=postgres;Password=xxx` | Detected from `Host=` (without `Data Source=`) or `Username=`. |
| MySQL / MariaDB | `Server=localhost;Port=3306;Database=mydb;Uid=root;Pwd=xxx` | Detected from `Uid=`, `Pwd=` (without `User Id=`), a `Port=` key, or `SslMode=` + `Server=` (without `Initial Catalog=` or `Host=`). Set `BifrostQL:Provider` explicitly for a string with none of these, such as `Server=…;User=…;Password=…` without `Port=`. |
| SQLite | `Data Source=mydb.db` | Detected from `Filename=`, `Data Source=:memory:`, `.db`/`.sqlite`/`.sqlite3` extensions, or `Mode=` with `Data Source=`/`Filename=`. `SqliteDbConnFactory` defaults `Foreign Keys=True` unless overridden in the connection string. |

If `BifrostQL:Provider` is omitted and no detection rule matches, `DetectProvider` throws an `ArgumentException` rather than guessing.

## Dialect differences

### Feature support matrix

| Feature | SQL Server | PostgreSQL | MySQL / MariaDB | SQLite |
|---------|------------|------------|-----------------|--------|
| Bulk batch fast path | Yes (`SqlServerBulkBatchExecutor`) | Yes (`PostgresBulkBatchExecutor`); per-row insert runs also batch into multi-row `INSERT … RETURNING` (up to 65,535 parameters) | Yes (`MySqlBulkBatchExecutor`) | No (per-row loop only) |
| Row locks (`LockRowAsync`) | `WITH (UPDLOCK)` | `FOR UPDATE` | `FOR UPDATE` | Unsupported (`ROW_LOCK_UNSUPPORTED`) |
| Full-text `_search` | `CONTAINS((cols), @p)` (requires full-text catalog + index) | `to_tsvector(...) @@ plainto_tsquery` / `phraseto_tsquery` (supports `search-language`) | `MATCH(cols) AGAINST(@p IN BOOLEAN MODE)` (requires `FULLTEXT` index) | FTS5 `<table>_fts` `MATCH` (requires single-column `INTEGER PRIMARY KEY`) |
| Change history trail | Yes | Yes | Yes | Yes |
| Read-only `_rawQuery` guard | Lexical check + ScriptDom (`TSql160Parser`) single `SELECT` (no `INTO`), rolled-back transaction | Lexical check + `SET TRANSACTION READ ONLY`, rolled-back transaction | Lexical check + `START TRANSACTION READ ONLY`, rolled-back transaction | Lexical check + `PRAGMA query_only = ON` + deferred rolled-back transaction |
| JSON columns & `SqlExpr.JsonGet` | `json` → `JSON`; `JSON_VALUE` | `json`, `jsonb` → `JSON`; `->` / `->>` | `json` → `JSON`; `JSON_UNQUOTE(JSON_EXTRACT(...))` | `json` → `JSON`; `json_extract` |
| Last inserted identity | `SCOPE_IDENTITY()` | `RETURNING "<pk>" AS ID` (single-column PK), fallback `lastval()` | `LAST_INSERT_ID()` | `RETURNING rowid AS ID` / `last_insert_rowid()` |
| Unfiltered `COUNT(*)` fast path | `sys.partitions` lookup with `COUNT(*)` fallback | `SELECT COUNT(*)` | `SELECT COUNT(*)` | `SELECT COUNT(*)` |

### Identifier quoting

| Database | Style | Example |
|----------|-------|---------|
| SQL Server | Brackets | `[orders].[orderId]` |
| PostgreSQL | Double quotes | `"orders"."orderId"` |
| MySQL | Backticks | `` `orders`.`orderId` `` |
| SQLite | Double quotes | `"orders"."orderId"` |

### String concatenation

Used for `LIKE` patterns (`_contains`, `_starts_with`, `_ends_with`) and `SqlExpr.Concat`:

| Database | Operator / function | `_contains` pattern example |
|----------|---------------------|-----------------------------|
| SQL Server | `+` | `'%' + @p0 + '%'` |
| PostgreSQL | `\|\|` | `'%' \|\| @p0 \|\| '%'` |
| MySQL | `CONCAT(...)` | `CONCAT('%', @p0, '%')` |
| SQLite | `\|\|` | `'%' \|\| @p0 \|\| '%'` |

### Case-insensitive matching

`_icontains`, `_istarts_with` and `_iends_with` use the same escaped pattern as their case-sensitive forms:

| Database | `_icontains` predicate | Notes |
|----------|------------------------|-------|
| SQL Server | `LOWER(col) LIKE LOWER('%' + @p0 + '%') ESCAPE '\'` | Ignores case on `_CS_` collations too. |
| PostgreSQL | `col ILIKE '%' \|\| @p0 \|\| '%' ESCAPE '\'` | Folds case under the database locale. |
| MySQL | ``LOWER(col) LIKE LOWER(CONCAT('%', @p0, '%')) ESCAPE '\\'`` | Ignores case on `_bin` collations too. |
| SQLite | `LOWER(col) LIKE LOWER('%' \|\| @p0 \|\| '%') ESCAPE '\'` | `LOWER()` folds ASCII letters only. |

### Pagination

| Database | Emitted syntax (example: limit 100, offset 20) |
|----------|------------------------------------------------|
| SQL Server | `OFFSET 20 ROWS FETCH NEXT 100 ROWS ONLY` |
| PostgreSQL | `LIMIT 100 OFFSET 20` |
| MySQL | `LIMIT 100 OFFSET 20` |
| SQLite | `LIMIT 100 OFFSET 20` |

Limit and offset are emitted as integer literals from the resolved row window (default `100` when `limit` is omitted), not as bound parameters. On `LIMIT`/`OFFSET` dialects, `OFFSET` is omitted when the offset is `0`.

SQL Server requires an `ORDER BY` clause for `OFFSET`/`FETCH` pagination. BifrostQL appends the table's primary key ascending as a tie-break for paged queries; on keyless SQL Server tables (such as views) with no explicit sort, `SqlServerDialect.Pagination` falls back to `ORDER BY (SELECT NULL)`.

### Upsert strategy

Upsert is dialect-agnostic and does not emit native single-statement upsert SQL (`MERGE`, `ON CONFLICT DO UPDATE`, `ON DUPLICATE KEY UPDATE`, or `INSERT OR REPLACE`). `DbTableMutateResolver` probes row existence by primary key (`SELECT 1`) and dispatches to the ordinary `UPDATE` or `INSERT` path so tenant isolation, policy row scope, soft-delete guards, audit columns, and state-machine checks apply identically on both branches across all four databases. Under concurrent writes, the database's primary-key or unique constraint remains the arbiter. See [Mutations: Upsert](/BifrostQL/guides/mutations/#upsert).

### Row locks

[`LockRowAsync`](/BifrostQL/guides/server-operations/#serializing-on-a-row) in a server operation:

| Database | Form |
|----------|------|
| SQL Server | `WITH (UPDLOCK)` |
| PostgreSQL | `FOR UPDATE` (the login needs `UPDATE` on the table) |
| MySQL | `FOR UPDATE` |
| SQLite | None. Refused with `ROW_LOCK_UNSUPPORTED`, as is a custom dialect that declares neither `UpdateLockClause` nor `UpdateLockTableHint`. |

### Dead pooled connections

How a [write finds out](/BifrostQL/guides/mutations/#a-dead-pooled-connection) that its pooled
connection is dead before its work starts:

| Database | First round trip | Taken as dead |
|----------|------------------|---------------|
| SQL Server | The driver's own begin | An error of severity 20 or more, which ends the session, or the driver closed the connection. SqlClient also checks a pooled connection when it opens it, and usually replaces a dead one itself. |
| PostgreSQL | `SHOW transaction_isolation`, because Npgsql sends `BEGIN` only with the first command | SQLSTATE class `08`, `57P01` to `57P03`, a socket error, or the driver closed the connection |
| MySQL | The driver's own begin | The driver closed the connection. MySqlConnector also resets a pooled connection when it opens it (`ConnectionReset`, on by default), and then replaces a dead one itself. |
| SQLite | None: there is no server | Never |

A large batch stages its rows before its transaction begins. Where the table names the driver's own begin, such a batch
runs `SELECT 1` first instead.

Before the second attempt BifrostQL clears the driver's pool (`IDbConnFactory.ClearPool`), because
the pool's other idle connections are usually dead too. Connections in use are not cut off.

A driver that reports an error without one of these signs is not trusted to mean a dead connection,
and the write fails with that error.

### Reading keys on PostgreSQL

Primary keys, foreign keys and unique constraints come from `pg_constraint`, not `information_schema`, whose
constraint views only show the table owner. A login that holds `SELECT` and DML but does not own
the schema gets the same model as the owner, including composite key order.

- A key is listed only when the login has a privilege on every column in it. A partial column
  grant that leaves out a key column leaves the table with no key, so keyed writes through that
  login do not work.
- Unique indexes are also read, from `pg_index`, as unique keys, under the same rule: an index
  is listed only when the login has a privilege on every key column, with its columns in key
  order. `INCLUDE` columns are not part of the key.
- A table the login sees in `information_schema.tables` but holds no column privilege on, such as
  a `DELETE`-only grant, fails model loading. Grant it `SELECT` as well.
- A foreign key that targets a plain unique index rather than a key constraint is not listed, for
  owners and non-owners alike.

### Cross-dialect type mapping

| GraphQL scalar | SQL Server | PostgreSQL | MySQL / MariaDB | SQLite |
|----------------|------------|------------|-----------------|--------|
| `Int` | `int` | `integer`, `int`, `int4`, `serial` | `int`, `integer`, `mediumint`, `smallint unsigned`, `mediumint unsigned` | `integer`, `int`, `mediumint` |
| `Short` | `smallint` | `smallint`, `int2`, `smallserial` | `smallint`, `tinyint` | `smallint` |
| `Byte` | `tinyint` | — | `tinyint unsigned` | `tinyint` |
| `BigInt` | `bigint` | `bigint`, `int8`, `bigserial` | `bigint`, `int unsigned`, `bigint unsigned`, `bit(2)`…`bit(63)` | `bigint` |
| `Decimal` | `decimal`, `numeric`, `money`, `smallmoney` | `decimal`, `numeric` | `decimal`, `numeric` | `numeric`, `decimal` |
| `Float` | `float`, `real` | `real`, `float4`, `double precision`, `float8` | `float`, `double`, `real` | `real`, `double`, `float` |
| `Boolean` | `bit` | `boolean`, `bool` | `tinyint(1)`, `bit(1)`, `boolean`, `bool` | `boolean`, `bit` |
| `DateTime` | `datetime`, `datetime2`, `smalldatetime` (`datetime`/`datetime2` accept `String` on mutation input) | — (all temporal types map to `String`) | `datetime`, `timestamp` (`String` on mutation input) | `datetime`, `timestamp` (`String` on mutation input) |
| `DateTimeOffset` | `datetimeoffset` (`String` on mutation input) | — | — | — |
| `JSON` | `json` | `json`, `jsonb` | `json` | `json` |
| `String` (default for all other types) | `varchar`, `nvarchar`, `char`, `nchar`, `text`, `ntext`, `uniqueidentifier`, `date`, `time`, `binary`, `varbinary`, `timestamp`/`rowversion`, `xml` | `text`, `varchar`, `char`, `uuid`, `date`, `time`, `timestamp`, `timestamptz`, `interval`, `money`, `bytea`, `inet`, `cidr`, `macaddr`, arrays, `user-defined` | `char`, `varchar`, `text`/`blob` families, `date`, `time`, `year`, `enum`, `set`, `binary`, `varbinary` | `text`, `varchar`, `char`, `clob`, `date`, `blob`, other declared types |

### Type mapping specifics

**SQL Server**:
- `numeric`, `money` and `smallmoney` map to `Decimal`, the same as `decimal`, so they get `_sum`/`_avg` and numeric filters
- `uniqueidentifier` maps to `String`
- `nvarchar`, `nchar`, `ntext` map to `String`

**PostgreSQL**:
- `serial`, `bigserial` are treated as auto-increment
- `uuid` maps to `String`; see [PostgreSQL key and filter value coercion](#postgresql-key-and-filter-value-coercion) below.
- `jsonb`, `json` map to `JSON`. Numbers inside keep their exact text on the wire: `12345678901234567890123` is not rounded through a double
- `text[]` and `integer[]` are exposed as `String` inputs carrying PostgreSQL array literals (for example, `{a,b}`); their bound parameters are explicitly cast to the resolved array type.
- Any other array, including an array of an extension type (`citext[]`), of an enum or of a domain, is also a `String` input carrying an array literal; its bound parameter is cast to the column's own array type as the catalog names it (`udt_schema`/`udt_name`, such as `"public"."_citext"`). An insert of `"{A@x,b@x}"` into a `citext[]` column stores both addresses, and a filter `recipients: { _eq: "{a@X,B@x}" }` finds that row, because a `citext[]` comparison is case-insensitive element by element. The owner login needs no cast of its own (`CREATE CAST` needs ownership of both types).

**MySQL**:
- Only `tinyint(1)` (what `BOOL`/`BOOLEAN` create) and `bit(1)` map to `Boolean`, the way MySQL connectors decide it from the display width in `information_schema.columns.column_type`. Any other `tinyint` is an integer: `Short`, or `Byte` when `UNSIGNED`. A `bit(n)` with n above 1 holds an integer and maps to `BigInt` (`Decimal` for `bit(64)`)
- `UNSIGNED` integers take the next wider type: `smallint unsigned` and `mediumint unsigned` map to `Int`, `int unsigned` to `BigInt`. `bigint unsigned` stays `BigInt`, which carries any width as a decimal string
- `enum` columns map to `String`
- `json` maps to `JSON`
- Column names are case-insensitive

**SQLite**:
- Type affinity rules apply: `INTEGER`, `REAL`, `TEXT`, `BLOB`
- SQLite has no native `BOOLEAN` type; boolean values are stored as `INTEGER` 0 or 1.
- SQLite has no native `DATETIME` type; date and time values are stored as ISO 8601 text.
- `SqliteDbConnFactory` sets `Foreign Keys=True` on connections by default unless the connection string sets `Foreign Keys` explicitly.

### PostgreSQL key and filter value coercion

On PostgreSQL, a text-bound parameter is explicitly cast (`@p::<type>`) for column types in the dialect's cast allow-list (`uuid`, temporal types, `json`/`jsonb`, `boolean`, integers, `numeric`/`decimal`, `real`/`double precision`, `money`, `bytea`, `inet`/`cidr`/`macaddr`/`macaddr8`, `xml`, the geometric types (`point`, `line`, `lseg`, `box`, `path`, `polygon`, `circle`), `bit varying`, `tsvector`/`tsquery`, resolved scalar arrays, and user-defined types and arrays of them, cast to their catalog name; `bit(n)` binds bare, because a cast to `bit` would be `bit(1)`). Any other value binds bare:

| Value sent | Column type | Result |
|------------|-------------|--------|
| Valid text value | Cast-list type (such as `uuid`, `date`, `numeric`) | Cast to the column type; works as a key, foreign key, and filter value. |
| Malformed text (bad `uuid`, bad date, out-of-range number) | Cast-list type | Fails with `INVALID_VALUE`, read from PostgreSQL's SQLSTATE. SQL Server and MySQL conversion errors answer `INVALID_VALUE` from their error numbers too; MySQL compares text with a number leniently, so that comparison is no error, while a bad date is. |
| Non-integer (for example, `1.5`) | Integer key | Binds bare: matches no row on a read or delete, answers `LOCK_ROW_NOT_FOUND` on a lock, and is refused first with `INVALID_VALUE` on an update. |
| `decimal` or `double` | Integer key | Binds bare and scans the whole table instead of using the index. |
| `double` or `decimal` | `real` (`float4`) | Narrowed to `real`; past `real` precision it reaches another row (`16777217` finds the row holding `16777216`). |
| `long`, `double`, or `decimal` on `money`; `int` on `boolean`; `bool` on integer | Mismatched type | Fails with `DATABASE_ERROR`. |
| Text key | Type outside the cast list (such as `bit`) | Fails with `DATABASE_ERROR`; PostgreSQL's `operator does not exist` appears only in the server log. |
| Text key in another case | `citext` | Compared as `text`, so a lookup in another case finds no row. |

## Writing a custom dialect

A database provider in BifrostQL is wired through `IDbConnFactory` (`BifrostQL.Core.Model`), which pairs four components:

- `GetConnection()` — returns an unopened `DbConnection`
- `Dialect` (`ISqlDialect`) — SQL generation and read-only validation
- `SchemaReader` (`ISchemaReader`) — reads tables, columns, constraints, foreign keys, and indexes into `SchemaData`
- `TypeMapper` (`ITypeMapper`) — maps database column types to GraphQL scalar types and validation ranges
- Optional overrides: `ListDatabasesAsync` and `BulkBatchExecutor` (defaults to `null`, using the per-row batch loop)

Rather than implementing `ISqlDialect` from scratch, subclass one of the three base classes in `BifrostQL.Core.QueryModel`:

- `SqlDialectBase` — provides identifier escaping, `TableReference`, `LIMIT`/`OFFSET` `Pagination`, `LikePattern`, `GetOperator`, `CreateTableIfNotExistsSql`, `LowerExpression`, and `ObjectKeyExpression`
- `LimitOffsetDialectBase` — extends `SqlDialectBase` and sets `BeginTransactionSql => "BEGIN;"` (used by MySQL)
- `StandardConcatDialectBase` — extends `LimitOffsetDialectBase` with `||` string concatenation (used by PostgreSQL and SQLite)

A subclass of `SqlDialectBase` must implement the abstract members that have no portable default across engines:

- `ValidateReadOnlySql` and `BeginReadOnlyScopeAsync` (read-only `_rawQuery` enforcement)
- `SearchPredicate` (native `_search` full-text predicate)
- `LowerDateAdd`, `LowerDateDiff`, `LowerDatePart`, and `LowerJsonGet` (`SqlExpr` lowering)
- S3 object-key helpers (`RenderKeySegment`, `PercentEncodeUtf8`, `BinaryOrder`, and the `Key*` string/int formatting helpers)

If your driver's `BeginTransaction` returns before the server has answered, as Npgsql's does, override
`TransactionStartProbe` with a cheap statement that takes no snapshot and no lock. Without it, a
write that draws a [dead pooled connection](#dead-pooled-connections) fails. Implement
`IDbConnFactory.ClearPool` as well if your driver pools connections. The default does nothing, and the
one retry may then draw another dead connection.

If your driver's row count is not the statement's own (on SQL Server `SET NOCOUNT ON` hides it and a
trigger's writes add to it), override `StatementRowCountExpression` with the expression that reads it in
the next statement, as SQL Server's `@@ROWCOUNT` does. The default is null: the count is what
`ExecuteNonQueryAsync` returns.

`ISqlDialect` has no upsert-generation member (upserts are dispatched at the resolver layer).

Register a custom factory with `DbConnFactoryResolver.Register` at startup. Because `DbConnFactoryResolver` is keyed by the `BifrostDbProvider` enum (`SqlServer`, `PostgreSql`, `MySql`, `Sqlite`), host configuration via `BifrostQL:Provider` supports only those four provider slots—you can replace a built-in provider's factory, but adding a fifth database outside `BifrostDbProvider` is not supported through `DbConnFactoryResolver`:

```csharp
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

public sealed class CustomPostgresDialect : StandardConcatDialectBase
{
    public CustomPostgresDialect() : base('"', "lastval()", null) { }

    public override RawSqlValidationResult ValidateReadOnlySql(string sql) => /* ... */;
    public override Task<ReadOnlySqlScope> BeginReadOnlyScopeAsync(DbConnection connection, CancellationToken ct) => /* ... */;
    public override ParameterizedSql SearchPredicate(FtsPredicateRequest request) => /* ... */;
    protected override string LowerDateAdd(SqlExpr.DateAdd node, Func<SqlExpr, string> lowerOperand) => /* ... */;
    protected override string LowerDateDiff(SqlExpr.DateDiff node, Func<SqlExpr, string> lowerOperand) => /* ... */;
    protected override string LowerDatePart(SqlExpr.DatePart node, Func<SqlExpr, string> lowerOperand) => /* ... */;
    protected override string LowerJsonGet(SqlExpr.JsonGet node, Func<SqlExpr, string> lowerOperand) => /* ... */;
    // Plus S3 object-key rendering helpers inherited as abstract from SqlDialectBase.
}

public sealed class CustomPostgresFactory(string connectionString) : IDbConnFactory
{
    public ISqlDialect Dialect { get; } = new CustomPostgresDialect();
    public ISchemaReader SchemaReader => new CustomSchemaReader();
    public ITypeMapper TypeMapper { get; } = new CustomTypeMapper();
    public DbConnection GetConnection() => new Npgsql.NpgsqlConnection(connectionString);
}

// In Program.cs, above any type declarations and before builder.Build():
DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new CustomPostgresFactory(cs));
```

## Related

- [Connect a Database](/BifrostQL/getting-started/connect-a-database/) — step-by-step package install, registration, and first query per database
- [Configuration Reference](/BifrostQL/reference/configuration/#connection-string-formats) — connection string formats, `BifrostQL:Provider`, and metadata rules
- [Mutations](/BifrostQL/guides/mutations/#upsert) — single-row writes, dialect-agnostic upsert, and batches
- [Bulk Batch Performance](/BifrostQL/reference/bulk-batch-performance/) — set-based fast path across SQL Server, PostgreSQL, and MySQL
- [Full-Text Search](/BifrostQL/guides/full-text-search/) — per-database index prerequisites for `_search`
- [Server Operations](/BifrostQL/guides/server-operations/#serializing-on-a-row) — row locking (`LockRowAsync`) and per-engine lock semantics
- [Building SQL Expressions](/BifrostQL/guides/expression-builder/) — portable `SqlExpr` lowering across all four dialects
