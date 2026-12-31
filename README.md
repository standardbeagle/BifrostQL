# BifrostQL

BifrostQL is a .NET library that reads an existing SQL Server, PostgreSQL, MySQL/MariaDB, or SQLite schema and serves a GraphQL API with queries, filters, sorting, paging, nested relationships, and mutations. You write no schema file and run no code generator: change the database, restart the host, and the new fields appear.

[Documentation](https://dev.standardbeagle.com/BifrostQL/) | [GitHub](https://github.com/standardbeagle/BifrostQL) | [NuGet](https://www.nuget.org/packages/BifrostQL.Server) | [Changelog](CHANGELOG.md)

[![BifrostQL.Server](https://img.shields.io/nuget/v/BifrostQL.Server?label=BifrostQL.Server)](https://www.nuget.org/packages/BifrostQL.Server)
[![@bifrostql/react](https://img.shields.io/npm/v/@bifrostql/react?label=%40bifrostql%2Freact)](https://www.npmjs.com/package/@bifrostql/react)

[![Watch: one BifrostQL config connects SQL Server to the web app, analyst, old service, and bookkeeper](site/public/videos/front-doors-poster.png)](https://dev.standardbeagle.com/BifrostQL/)

*One `shop` order read through GraphQL, `psql`, `redis-cli`, and OData under the same tenant and policy rules.*

## Quick Start

You need the .NET 9 SDK or newer. Run [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql) in an empty `shop` database, or use your own.

Create a web project and add `BifrostQL.Server` plus a dialect package (one per database engine). This uses SQL Server; for PostgreSQL (`BifrostQL.Ngsql`), MySQL, or experimental SQLite, see [Databases](#databases) and [Connect a Database](https://dev.standardbeagle.com/BifrostQL/getting-started/connect-a-database/).

```bash
dotnet new web -n MyBifrostApi
cd MyBifrostApi
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.SqlServer
```

Edit `appsettings.json` with your server, login, and password (`shop.sql` creates no login). Local SQL Server needs `TrustServerCertificate=True` for its self-signed TLS cert. `DisableAuth: true` is local dev only; see [Authentication](#authentication).

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=shop;User Id=your_login;Password=your_password;TrustServerCertificate=True"
  },
  "BifrostQL": {"Path": "/graphql", "Playground": "/graphiql", "DisableAuth": true}
}
```

Replace `Program.cs`. Dialect packages don't self-register, so call `DbConnFactoryResolver.Register` first.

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

If TLS fails, or your credentials or database are wrong, the host still starts and the browser sees `"Database connection failed."`. If `Register` is missing, it sees `"The server's BifrostQL configuration is invalid; …"`. Check the server log for the cause, like `No factory registered for provider 'SqlServer'`.

Pass `--urls` because `dotnet new web` picks a random port:

```bash
dotnet run --urls http://localhost:5000
```

Open `http://localhost:5000/graphiql` for GraphiQL, the query page in the browser. On your own database, run `{ _dbSchema { graphQlName } }` to list your tables. On `shop`, query open `orders` with customer names and the count next to the rows:

```graphql
{
  orders(limit: 5, filter: { status: { _eq: "open" } }, sort: [id_desc]) {
    data { id status customers { name } }
    total
  }
}
```

That returns:

```json
{
  "data": {
    "orders": {
      "data": [
        {"id": 5, "status": "open", "customers": {"name": "Ben Ortiz"}},
        {"id": 4, "status": "open", "customers": {"name": "Ada Park"}},
        {"id": 1, "status": "open", "customers": {"name": "Ada Park"}}
      ],
      "total": 3
    }
  }
}
```

## Authentication

Auth is on by default. If `DisableAuth` is unset or `false` without `JwtSettings`, startup stops with `"GraphQL auth is enabled and JwtSettings is missing from config"`.

For bearer auth without touching `Program.cs`, remove `DisableAuth` and add `JwtSettings:Bearer` (`Authority` must be `https`; `Audience` is required):

```json
{
  "JwtSettings": {
    "Bearer": {"Authority": "https://your-idp.com", "Audience": "your-api"}
  }
}
```

`AddBifrostQL` registers bearer validation itself; see the [Authentication guide](https://dev.standardbeagle.com/BifrostQL/guides/authentication/) for local auth and OIDC. Mount other front doors (protocols onto the same tables) like `UseBifrostBinary`, `UseBifrostChat`, and `MapBifrostMcp` after `UseBifrostQL()` or `UseBifrostEndpoints()`, which install auth. MCP starts at `McpAuthOptions.Mode = FailClosed` until you set bearer auth or `AnonymousDev` ([MCP server guide](https://dev.standardbeagle.com/BifrostQL/guides/mcp-server/)).

## What You Get from the Schema

- **Queries, sorting, and paging:** Tables get filters (`_eq`, `_neq`, `_gt`, `_in`, `_contains`), generated sort enums (`id_desc`), and `limit`/`offset` paging (100 rows default). `max-query-rows` caps reads at 10,000 (`{ _maxQueryRows }` reads it).
- **`DECIMAL` values:** `DECIMAL` columns return as JSON strings (`"price": "249.00"`), so parse them as strings.
- **Relationships:** Foreign keys (composite included), matching keys, and join tables become nested fields keeping their table names. A many-to-one relationship returns a single nested object (`customers { name }`), while a one-to-many relationship returns a paged list under `data` (`order_items { data { quantity products { name price } } }`).

### Mutations

Tables with a primary key get insert, update, upsert, delete, `_batch`, and graph save mutations. Single-column keys return the row's key (`0` if unmatched); it isn't a row count. Run these two separately:

```graphql
mutation { products(insert: { name: "Widget", price: 9.99 }) }
```

That returns `4`.

```graphql
mutation { orders(update: { id: 1, status: "shipped" }) }
```

That returns `1`. A `_batch` mutation runs multiple writes in one transaction. A graph save writes a parent with its children in one input and one transaction; see the [mutations guide](https://dev.standardbeagle.com/BifrostQL/guides/mutations/).

### How It Avoids N+1

```graphql
{
  orders(limit: 50) {
    data { id status customers { name email } order_items { data { quantity } } }
  }
}
```

Measured on SQL Server, fetching 50 `orders` with `customers` and `order_items` sends **3 statements in one round trip** (`orders`, `customers`, `order_items`), the same 3 for 5 orders or 50, and selecting `total` adds a count. BifrostQL parses the query, builds one statement per table (joining children to the parent key page), and runs one batch. For those 50 orders, a resolver that queries per row runs 101 queries (1 + 50 + 50), while DataLoader is wired by hand per relationship and takes one round trip per nesting level.

## Rules in Metadata

Put rules in `BifrostQL:Metadata` using CSS-like selectors. On `shop`, scope `orders` by `region`:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { tenant-filter: region }"
    ]
  }
}
```

A tenant is the customer or region a login belongs to, and a claim is a value the login or token carries. Being signed in isn't enough because the tenant claim (`bifrost:tenant` for built-in logins) has to be there, so with `DisableAuth: true` requests to `orders` answer `ACCESS_DENIED`. Once a caller carries that claim, `orders` returns and writes only rows for that `region`, while unmarked tables stay open.

Soft delete (not `shop`'s columns) pairs a table rule with `:root`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { user-audit-key: user_id; }",
      "dbo.orders { soft-delete: deleted_at; soft-delete-by: deleted_by_user_id }"
    ]
  }
}
```

`soft-delete-by` and `*-by` rules need `user-audit-key` on `:root`, or the model won't load. The common keys and selectors are in [Metadata Rule Syntax](#metadata-rule-syntax), and the [configuration reference](https://dev.standardbeagle.com/BifrostQL/reference/configuration/) has the rest.

## Other Front Doors

Alongside GraphQL, seven [protocol adapters](https://dev.standardbeagle.com/BifrostQL/concepts/protocol-adapters/) share the tenant, policy, and mutation pipeline. On one host, an order changed through GraphQL read as `shipped` in `psql`, `redis-cli`, and OData, while another region's login got nothing from any of them. Each protocol uses its own sign-in (pgwire password, Redis user, HTTP Basic, bearer token), then applies the same rules.

| Protocol | Port or path | What it can do |
|----------|--------------|----------------|
| [PostgreSQL wire (pgwire)](https://dev.standardbeagle.com/BifrostQL/guides/pgwire/) | `5432` | Read-only `SELECT` subset for BI tools |
| [Redis wire (RESP)](https://dev.standardbeagle.com/BifrostQL/guides/resp/) | `6379` | Reads; writes opt-in |
| [LDAP](https://dev.standardbeagle.com/BifrostQL/guides/ldap/) | `389` | Directory over tables |
| [gRPC](https://dev.standardbeagle.com/BifrostQL/guides/grpc/) | `5090` | Typed RPC over schema |
| [OData v4](https://dev.standardbeagle.com/BifrostQL/guides/odata/) | `/odata` | Read-only OData v4 |
| [S3 objects](https://dev.standardbeagle.com/BifrostQL/guides/s3/) | `/s3` | S3-compatible object API |
| [MCP server](https://dev.standardbeagle.com/BifrostQL/guides/mcp-server/) | `stdio`, `/mcp` | Agent tools (`src/BifrostQL.Mcp`, not on NuGet) |

Every adapter starts off; port-based ones bind loopback until widened, and `pgwire` and `RESP` need your TLS cert and credential store.

Apart from those seven, `BifrostQL.Server` adds four HTTP/WebSocket endpoints: [Binary WebSocket transport](https://dev.standardbeagle.com/BifrostQL/guides/binary-transport/), [Prometheus metrics](https://dev.standardbeagle.com/BifrostQL/guides/prometheus/), [RSS/Atom feeds](https://dev.standardbeagle.com/BifrostQL/guides/feeds/), and [LLM chat endpoints](https://dev.standardbeagle.com/BifrostQL/guides/llm-chat/).

## Databases

| Database | Status | Package | Factory |
|----------|--------|---------|---------|
| SQL Server | Production | `BifrostQL.SqlServer` | `SqlServerDbConnFactory` |
| PostgreSQL | Production | `BifrostQL.Ngsql` | `PostgresDbConnFactory` |
| MySQL / MariaDB | Production | `BifrostQL.MySql` | `MySqlDbConnFactory` |
| SQLite | Experimental | `BifrostQL.Sqlite` | `SqliteDbConnFactory` |

See [Connect a Database](https://dev.standardbeagle.com/BifrostQL/getting-started/connect-a-database/) for per-engine setup.

## What Else Ships

Start with [Building an App on BifrostQL](https://dev.standardbeagle.com/BifrostQL/guides/building-apps/) to build a backend from tables and metadata with no API code.

- **Control access and privacy:** Enforce [authorization policies](https://dev.standardbeagle.com/BifrostQL/guides/authorization/), [multi-tenant org model](https://dev.standardbeagle.com/BifrostQL/guides/org-model/), [tenant isolation](https://dev.standardbeagle.com/BifrostQL/guides/modules/), [field encryption and masking](https://dev.standardbeagle.com/BifrostQL/concepts/field-encryption/) with [key rotation](https://dev.standardbeagle.com/BifrostQL/guides/field-encryption/), and [data retention and right-to-erasure](https://dev.standardbeagle.com/BifrostQL/guides/retention/).
- **Automate multi-step writes:** Run [server operations](https://dev.standardbeagle.com/BifrostQL/guides/server-operations/), [state machines](https://dev.standardbeagle.com/BifrostQL/guides/state-machines/), [workflows](https://dev.standardbeagle.com/BifrostQL/guides/workflows/), [approval workflows](https://dev.standardbeagle.com/BifrostQL/guides/approval-workflows/), and [deferred effects (undo window)](https://dev.standardbeagle.com/BifrostQL/guides/deferred-effects/).
- **Track changes and files:** Add [change history](https://dev.standardbeagle.com/BifrostQL/guides/change-history/), [CDC / outbound events](https://dev.standardbeagle.com/BifrostQL/guides/cdc-events/), [mutation hooks](https://dev.standardbeagle.com/BifrostQL/guides/mutation-hooks/), [extensibility](https://dev.standardbeagle.com/BifrostQL/guides/extensibility/), and [file storage](https://dev.standardbeagle.com/BifrostQL/guides/file-storage/).
- **Build UIs and browse data:** Use [React hooks and components](https://dev.standardbeagle.com/BifrostQL/guides/react-hooks/) (`@bifrostql/react`), [embeddable data editor](https://dev.standardbeagle.com/BifrostQL/guides/embedded-editor/) (`@standardbeagle/edit-db`), [desktop app](https://dev.standardbeagle.com/BifrostQL/guides/desktop-app/), [data workbench](https://dev.standardbeagle.com/BifrostQL/guides/workbench/), and [CLI tool](#cli).

## Packages

### NuGet

| Package | Version | What it is |
|---------|---------|------------|
| `BifrostQL.Server` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.Server)](https://www.nuget.org/packages/BifrostQL.Server) | ASP.NET Core host, auth, front doors |
| `BifrostQL.Core` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.Core)](https://www.nuget.org/packages/BifrostQL.Core) | GraphQL engine, SQL, modules |
| `BifrostQL.Abstractions` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.Abstractions)](https://www.nuget.org/packages/BifrostQL.Abstractions) | Module and dialect contracts |
| `BifrostQL.SqlServer` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.SqlServer)](https://www.nuget.org/packages/BifrostQL.SqlServer) | SQL Server dialect |
| `BifrostQL.Ngsql` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.Ngsql)](https://www.nuget.org/packages/BifrostQL.Ngsql) | PostgreSQL dialect |
| `BifrostQL.MySql` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.MySql)](https://www.nuget.org/packages/BifrostQL.MySql) | MySQL / MariaDB dialect |
| `BifrostQL.Sqlite` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.Sqlite)](https://www.nuget.org/packages/BifrostQL.Sqlite) | SQLite dialect |
| `BifrostQL.Tool` | [![nuget](https://img.shields.io/nuget/v/BifrostQL.Tool)](https://www.nuget.org/packages/BifrostQL.Tool) | `bifrost` CLI |

Libraries target `net9.0`, `net10.0`, `net11.0`. Reference `BifrostQL.Mcp` and `BifrostQL.Aws` from `src/` (not on NuGet).

### npm

| Package | Version | What it is |
|---------|---------|------------|
| `@bifrostql/react` | [![npm](https://img.shields.io/npm/v/@bifrostql/react)](https://www.npmjs.com/package/@bifrostql/react) | React hooks and components |
| `@bifrostql/types` | [![npm](https://img.shields.io/npm/v/@bifrostql/types)](https://www.npmjs.com/package/@bifrostql/types) | Shared TypeScript types |
| `@standardbeagle/edit-db` | [![npm](https://img.shields.io/npm/v/@standardbeagle/edit-db)](https://www.npmjs.com/package/@standardbeagle/edit-db) | Embeddable data editor |

`@bifrostql/app-shell`, `@bifrostql/binary-client`, `@bifrostql/codegen` stay unpublished in `packages/`.

**Versioning:** NuGet and npm put the CI run number in the third segment instead of the git tag. Keep every `BifrostQL.*` package on one version; [CHANGELOG.md](CHANGELOG.md) maps tags to NuGet versions, and `@bifrostql/react` has a [changelog](packages/@bifrostql/react/CHANGELOG.md).

## CLI

Install `BifrostQL.Tool` (.NET 10) for schema tools or a local server:

```bash
dotnet tool install -g BifrostQL.Tool
bifrost serve --connection-string "Server=localhost;Database=shop;User Id=your_login;Password=your_password" --trust-server-certificate
```

Open `http://localhost:5000/graphiql` (API at `/graphql`); `--port` changes ports and Ctrl+C stops it. Without auth, `bifrost serve` binds `127.0.0.1`, accepts only loopback `Host` headers, and sends no CORS headers; `--host` widens it with a warning, and `--trust-server-certificate` accepts self-signed certs. `bifrost init` creates a `bifrostql.json` and takes no connection string; among the other commands (`schema`, `config-generate`, `export`, `config-validate`, `test`, `doctor`, `watch`), the ones that read a database take `--connection-string`.

## Docker

The image runs `BifrostQL.Host` (all four dialects) on 8080, with GraphiQL at `/edit`. Clone the repository first and run these commands in its root, publishing on loopback while auth is off:

```bash
docker build -t bifrostql .
docker run -e ConnectionStrings__bifrost="Server=host.docker.internal;Database=shop;User Id=your_login;Password=your_password;TrustServerCertificate=True" \
  -e BifrostQL__DisableAuth=true -p 127.0.0.1:5000:8080 bifrostql
# API: http://localhost:5000/graphql, GraphiQL: http://localhost:5000/edit
```

For auth, drop `BifrostQL__DisableAuth` and pass `JwtSettings__Bearer__Authority` and `JwtSettings__Bearer__Audience`.

## HTTP/3

Call `builder.UseBifrostHttp3(o => o.HttpsPort = 5001);` to serve HTTP/1.1, HTTP/2, and HTTP/3 on one port (needs a TLS certificate). `BifrostQL.Host` reads `BifrostQL:Http3:Enabled`, `HttpsPort`, and `HttpPort`.

## Configuration

| Setting | Description | Default |
|---------|-------------|---------|
| `ConnectionStrings:bifrost` | Connection string | Required |
| `BifrostQL:Path` | GraphQL path | `/graphql` |
| `BifrostQL:Playground` | GraphiQL path | `/` |
| `BifrostQL:DisableAuth` | Disable auth (local dev only) | `false` |
| `BifrostQL:Provider` | `sqlserver`, `postgres`, `mysql`, `sqlite` | Auto-detected |
| `BifrostQL:Metadata` | Metadata rules array | `[]` |

### Metadata Rule Syntax

```
"schema.table { property: value; }"         # Table
"schema.table.column { property: value; }"  # Column
"schema.* { property: value; }"             # Schema
"schema.prefix* { property: value; }"       # Wildcard (dbo.sys*, *.__*)
"schema.*|has(column) { property: value; }" # Has column
":root { property: value; }"                # Model-wide
```

| Property | Values | Description |
|----------|--------|-------------|
| `tenant-filter` | column | Queries filter by the caller's tenant and writes pin it to this column. |
| `tenant-context-key` | claim | Tenant lookups read this `:root` claim instead of `bifrost:tenant`. |
| `auto-filter` | `col:claim` list | Rows filter automatically by matching each column to its user claim. |
| `auto-filter-bypass-role` | role | Callers in this role skip `auto-filter` rules (`:root`). |
| `soft-delete` | column | Deletes stamp this column; `_includeDeleted: true` reads them. |
| `soft-delete-by` | column | Deletes store the caller via `user-audit-key`. |
| `user-audit-key` | claim | The `*-by` rules read the caller from this `:root` claim. |
| `populate` | `created-by`, `updated-by`, `created-on`, `updated-on`, `deleted-on`, `deleted-by` | Writes fill timestamp or caller columns (`*-by` needs `user-audit-key`). |
| `visibility` | `hidden` | Hidden tables and columns drop out of the GraphQL schema. |
| `label` | column | The named column's value labels each row. |
| `max-query-rows` | number | Query results cap at this row count (10,000 by default). |
| `raw-sql` | `enabled`/`disabled` | GraphQL exposes or hides the guarded `_rawQuery` field. |
| `generic-table` | `enabled`/`disabled` | GraphQL exposes or hides the guarded `_table` field. |
| `schema-prefix` | `enabled`/`disabled` | Table names include their database schema prefix (`:root`). |

The [configuration reference](https://dev.standardbeagle.com/BifrostQL/reference/configuration/) covers policies, history, retention, encryption, state machines, events, chat, feeds, and storage.

## Repository Layout

Libraries, dialects, host, CLI, and UI live in `src/`, npm packages in `packages/`, demos and `edit-db` in `examples/`, the SPA in `samples/`, docs and films in `site/`, and tests in `tests/`.

## License

MIT
