---
title: "Connect SQL Server, Postgres, MySQL, and SQLite to BifrostQL"
description: "Step-by-step NuGet packages, DbConnFactoryResolver registration, connection strings, and GraphQL verification for SQL Server, PostgreSQL, MySQL, and SQLite."
---

BifrostQL reads connection strings for SQL Server, PostgreSQL, MySQL, and SQLite,
and serves the same GraphQL API over each. Every engine follows the same three
steps, so switching from SQLite in development to Postgres in production changes
two lines.

If you have not installed BifrostQL yet, start with
[getting started](/BifrostQL/getting-started/).

## 1. Install the packages

Every project needs `BifrostQL.Server` plus exactly one dialect package:

```bash
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.SqlServer   # or BifrostQL.Ngsql / BifrostQL.MySql / BifrostQL.Sqlite
```

`BifrostQL.Core` arrives transitively. Add it explicitly only if you call Core
APIs from your own code.

| Database | Package | Underlying driver |
|---|---|---|
| SQL Server | `BifrostQL.SqlServer` | Microsoft.Data.SqlClient |
| PostgreSQL | `BifrostQL.Ngsql` | Npgsql |
| MySQL / MariaDB | `BifrostQL.MySql` | MySqlConnector |
| SQLite | `BifrostQL.Sqlite` | Microsoft.Data.Sqlite |

For PostgreSQL, the NuGet package ID is `BifrostQL.Ngsql` (without a `p`), even
though the underlying driver is `Npgsql`. `BifrostQL.Npgsql` is not the package name.

## 2. Register the provider

Dialect packages do not register themselves. Call
`DbConnFactoryResolver.Register` once, before the host starts, for the engine you
installed. Skip it and schema loading throws `No factory registered for provider '…'`.

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
```

In this host, `UseBifrostQL` mounts the GraphQL endpoint and the GraphiQL
playground, plus the authentication middleware when authentication is enabled.

Swap the last `using` and the registration line per engine:

| Database | Namespace | Registration |
|---|---|---|
| SQL Server | `BifrostQL.SqlServer` | `DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));` |
| PostgreSQL | `BifrostQL.Ngsql` | `DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));` |
| MySQL | `BifrostQL.MySql` | `DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));` |
| SQLite | `BifrostQL.Sqlite` | `DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));` |

Register more than one provider when a single host serves several databases
through `AddBifrostEndpoints` and `UseBifrostEndpoints` (see
[Host Options Reference](/BifrostQL/reference/host-options/#registration-methods-add-use-map)).

## 3. Supply the connection string

`BindStandardConfig` reads the connection string from `ConnectionStrings:bifrost`
and the rest of the settings from the `BifrostQL` section:

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=mydb;User Id=sa;Password=xxx;TrustServerCertificate=True"
  },
  "BifrostQL": {
    "Path": "/graphql",
    "Playground": "/graphiql",
    "DisableAuth": true,
    "Provider": "sqlserver"
  }
}
```

When omitted from the `BifrostQL` section, `Path` defaults to `/graphql`,
`Playground` defaults to `/`, and `DisableAuth` defaults to `false`. The example
above overrides `Playground` to `/graphiql` and `DisableAuth` to `true`.

Connection string shapes per engine:

| Database | Connection string | Notes |
|---|---|---|
| SQL Server | `Server=localhost;Database=mydb;User Id=sa;Password=xxx;TrustServerCertificate=True` | `Microsoft.Data.SqlClient` encrypts by default and validates certificates; `TrustServerCertificate=True` is for local development. |
| PostgreSQL | `Host=localhost;Port=5432;Database=mydb;Username=postgres;Password=xxx` | `Host=` or `Username=` triggers PostgreSQL auto-detection. |
| MySQL / MariaDB | `Server=localhost;Port=3306;Database=mydb;Uid=root;Pwd=xxx` | MySQL and MariaDB share `BifrostQL.MySql`. Use `Uid=` and `Pwd=` so auto-detection does not match SQL Server. |
| SQLite | `Data Source=app.db` | `SqliteDbConnFactory` defaults `Foreign Keys=True` unless overridden; `Data Source=:memory:` is also supported. |

`TrustServerCertificate=True` accepts any certificate the server presents. It
suits local development. For anything else, read
[what accepting it costs](/BifrostQL/reference/configuration/#trustservercertificate).

### Naming the provider

`BifrostQL:Provider` is optional. When it is absent, `DbConnFactoryResolver.DetectProvider`
inspects the connection string keys in order and throws rather than guessing when
nothing matches:

1. **SQLite:** `Filename=`, `Data Source=:memory:`, `Data Source=` ending in `.db`, `.sqlite`, or `.sqlite3`, or `Mode=` paired with `Data Source=` or `Filename=`.
2. **PostgreSQL:** `Host=` (without `Data Source=`) or `Username=`.
3. **MySQL / MariaDB:** `Uid=`, `Pwd=` (without `User Id=`), or `SslMode=` paired with `Server=` (without `Initial Catalog=`, when `Port=3306` or without `Host=`).
4. **SQL Server:** `Server=`, `Data Source=`, `Initial Catalog=`, `Integrated Security=`, `Trusted_Connection=`, `TrustServerCertificate=`, or `User Id=`.

Set `BifrostQL:Provider` explicitly when a connection string is ambiguous or uses
keys shared with another engine (for example, a MySQL string with `Server=`,
`User=`, and `Password=` instead of `Uid=` and `Pwd=`, which otherwise falls
through to SQL Server because of `Server=`). Accepted names (case-insensitive):

| Engine | Accepted values |
|---|---|
| SQL Server | `sqlserver`, `mssql` |
| PostgreSQL | `postgresql`, `postgres`, `npgsql`, `pgsql` |
| MySQL | `mysql`, `mariadb` |
| SQLite | `sqlite` |

### Authentication

Authentication is on by default. `"DisableAuth": true` suits a first run only —
see [authentication and OIDC](/BifrostQL/guides/authentication/) before exposing
the endpoint. Without it, `BindStandardConfig` requires a `JwtSettings` section
and throws when it is missing.

## 4. Confirm the connection

```bash
dotnet run
```

Open the URL `dotnet run` prints followed by `/graphiql` (for example,
`http://localhost:5000/graphiql` when listening on port 5000; projects created
with `dotnet new web` assign a random port in `Properties/launchSettings.json`).
The API endpoint sits at `/graphql` on the same origin.

Every table in the database is now a query field. Pick one and read ten rows:

```graphql
{
  users(limit: 10, sort: [name_asc]) {
    data {
      userId
      name
      email
    }
  }
}
```

A working connection returns a JSON response with rows nested inside `data`:

```json
{
  "data": {
    "users": {
      "data": [
        {
          "userId": 1,
          "name": "Ada Lovelace",
          "email": "ada@example.com"
        }
      ]
    }
  }
}
```

Rows come back nested inside `data`, and the field takes `limit`, `offset`,
`sort`, and `filter` arguments.

If the field names surprise you, read
[schema generation](/BifrostQL/concepts/schema-generation/) — BifrostQL derives
GraphQL names from your table and column names.

### When it fails

- **`Connection string has not been explicitly set and config is missing bifrost connection string`** —
  Thrown at startup by `BindStandardConfig`. Add a `ConnectionStrings:bifrost`
  entry to `appsettings.json`, or pass a connection string to
  `BindConnectionString`.
- **`GraphQL auth is enabled and JwtSettings is missing from config`** —
  Thrown at startup by `BindStandardConfig`. Add a `JwtSettings` section, or set
  `"DisableAuth": true` under `BifrostQL` for a local first run.
- **`No factory registered for provider '<Provider>'`** —
  Thrown during schema loading (check the server log). Call
  `DbConnFactoryResolver.Register(...)` before `builder.Build()` for the dialect
  package you installed.
- **`Could not detect a database provider from the connection string`** —
  Thrown during schema loading when `BifrostQL:Provider` is omitted and none of
  the detection rules match (check the server log). Set `BifrostQL:Provider`
  explicitly or use keys `DetectProvider` recognizes.

## Where the engines differ

The GraphQL surface is identical across all four, but the SQL underneath is not.
Identifier quoting, paging syntax, string concatenation, full-text search, and
upsert strategy each have a per-engine spelling. The
[SQL dialect reference](/BifrostQL/reference/dialects/) has the capability matrix.

## Next steps

- [Ready-made database schemas](/BifrostQL/getting-started/app-schemas/) — eight sample databases to try this against
- [Filtering, sorting, and paging](/BifrostQL/guides/queries/) — every filter, sort, and paging argument
- [Automatic table joins](/BifrostQL/guides/joins/) — traversing foreign keys as nested fields
- [Insert, update, upsert, delete](/BifrostQL/guides/mutations/) — single-row, batch, and nested writes
- [Configuration reference](/BifrostQL/reference/configuration/) — every setting in one table
