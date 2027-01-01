---
title: "Contributing to BifrostQL: Build, Test, and Debug"
description: "Build, run, test, and debug BifrostQL from source: prerequisites, test tiers, query logging, CLI diagnostics, and pull request conventions."
---

You've cloned BifrostQL to fix a bug, change SQL generation, or update the CLI or desktop app. This guide takes you from a clean checkout to a passing test run, then covers local runs, debugging, CLI builds, and pull requests. If you're using BifrostQL in your own app, start with [Quickstart](/BifrostQL/getting-started/) or [Extending BifrostQL](/BifrostQL/guides/extensibility/).

## What you need

You need the .NET SDK and pnpm to build the solution and run your first test; Docker is only for the database suites, and `tman` is optional.

- **.NET 11 SDK and .NET 9 and 10 runtimes**: `global.json` pins the .NET 11 SDK, which does the building; the older runtimes are needed to run the tests and projects that target .NET 9 and .NET 10.
- **pnpm 11.1.1**: All JavaScript workspaces use pnpm.
- **Docker (database suites only)**: SQL Server, PostgreSQL, MySQL, and MinIO tests run in containers; you don't need Docker to build or to run `BifrostQL.Core.Test` or SQLite tests.
- **tman (optional)**: [tman](https://github.com/standardbeagle/tman) and [testwalk](https://github.com/standardbeagle/testwalk) run the test tiers, or you can skip them and run the shell scripts in [Run tests](#run-tests) instead.
- **An editor**: Any .NET editor will do. In VS Code, `.vscode/extensions.json` recommends C# Dev Kit, .NET Test Explorer, GitLens, and GraphQL.

## Build and run your first test

Install JavaScript workspace dependencies, build the solution, and run `BifrostQL.Core.Test`, which needs no container:

```bash
git clone https://github.com/standardbeagle/BifrostQL.git
cd BifrostQL
pnpm install --frozen-lockfile
dotnet build BifrostQL.sln
dotnet test tests/BifrostQL.Core.Test
```

When the run ends without a failed test, your checkout works.

The root `pnpm-lock.yaml` is the only JavaScript lockfile in the repository, so don't add `package-lock.json` or nested lockfiles inside workspace packages.

## Where things are

### Solution layout

Libraries, database dialects, and `src/BifrostQL.Host` target `net9.0`, `net10.0`, and `net11.0`. `src/BifrostQL.Tool`, `src/BifrostQL.UI`, and default test runs target `net10.0`.

- `src/BifrostQL.Abstractions/` holds shared contracts (`MetadataKeys`, `BifrostExecutionError`, SQL primitives).
- `src/BifrostQL.Core/` holds the GraphQL engine, schema model, SQL generator, and modules.
- `src/BifrostQL.Server/` holds the ASP.NET Core hosting layer and protocol adapters.
- `src/BifrostQL.Mcp/` implements the Model Context Protocol (MCP) server adapter.
- `src/BifrostQL.Aws/` implements the AWS S3 storage provider.
- `src/BifrostQL.Host/` is the reference ASP.NET Core web host.
- `src/BifrostQL.Tool/` implements the `bifrost` CLI tool.
- `src/BifrostQL.UI/` hosts the Photino desktop app and workbench.
- `src/data/` holds the four database dialects: `BifrostQL.SqlServer`, `BifrostQL.Ngsql` (PostgreSQL), `BifrostQL.MySql`, and `BifrostQL.Sqlite`.
- `examples/forms-sample/` is a sample app included in `BifrostQL.sln`.
- `tests/` holds the test suites and shared helpers; see [Run tests](#run-tests).

### JavaScript workspaces

Workspace packages import each other's compiled `dist/` output, so build dependencies before testing or type-checking. Use `--filter "<package>^..."` for dependencies only, `"<package>..."` to include the package itself, or `pnpm -r --sort build` for every workspace package.

```bash
# React package
pnpm --sort --filter "@bifrostql/react^..." build
pnpm --dir packages/@bifrostql/react test
pnpm --dir packages/@bifrostql/react typecheck

# edit-db package
pnpm --sort --filter "@standardbeagle/edit-db^..." build
pnpm --dir examples/edit-db test
pnpm --dir examples/edit-db ts

# Documentation site
pnpm --dir site dev
pnpm --dir site build
```

### Desktop UI frontend

The Photino desktop app serves its single-page application (SPA) from `src/BifrostQL.UI/wwwroot`, which Vite generates and Git ignores. Edit frontend source in `src/BifrostQL.UI/frontend/src` and rebuild it with `./scripts/build-ui-spa.sh`, which also builds its workspace dependencies and skips work when nothing changed. `BifrostQL.UI.Tests` serves that directory, so build it before running that project directly.

### Run it locally

`src/BifrostQL.Host` supports all four database engines and reads `ConnectionStrings:bifrost`, which is a placeholder in the tracked `appsettings.Development.json`. Set `ConnectionStrings__bifrost` in your shell and pass `--framework` because the project is multi-targeted, for example against the [shop database](/BifrostQL/getting-started/) on SQL Server:

```bash
export ConnectionStrings__bifrost="Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
dotnet run --project src/BifrostQL.Host --framework net10.0
```

With its default launch profile, the host listens on `http://localhost:5077`: open `http://localhost:5077/edit` for GraphiQL (the browser query page), and send GraphQL requests to `http://localhost:5077/graphql`.

To run the desktop UI with live frontend reloads, start `./dev-ui.sh --port 5000`, which watches `examples/edit-db`, runs `src/BifrostQL.UI` with `dotnet watch run --no-hot-reload -- --headless`, and starts the Vite dev server. In VS Code, `.vscode/launch.json` provides five launch configurations: `BifrostQL.Host (web)`, `BifrostQL.Tool (CLI)`, `BifrostQL.UI (Desktop)`, `Run Tests`, and `.NET Core Attach`.

## Run tests

Test tiers live in `testwalk.kdl`. `epic` is the fast default (`net10.0` only, skipping `Category=Fuzz`), `release` runs every target framework plus `Category=Fuzz`, and `js` and `models` run the JavaScript and model suites. With `tman` installed, run them through `tman test`:

```bash
tman test                                        # epic tier (fast default)
tman test tests/BifrostQL.Server.Test            # one project through epic
tman test-by-name '<name from tman list-tests>'  # one test by name
tman test --tier js                              # JavaScript tier (or: tman test-js)
tman test --tier models                          # model tier
tman test-release                                # all target frameworks + Category=Fuzz
```

If you skipped `tman`, the shell scripts run the same `epic` and `release` tiers:

```bash
./scripts/test-epic.sh
./scripts/test-epic.sh tests/BifrostQL.Server.Test
./scripts/test-release.sh   # passes -p:ReleaseTests=true
```

Both scripts start `docker-compose.test.yml` and run `./scripts/build-ui-spa.sh` before calling `dotnet test`. Those containers bind loopback ports `51433` (SQL Server), `55440` (PostgreSQL), `53306` (MySQL), and `59000` (MinIO), and outside CI `BifrostQL.Integration.Test` reads them from `tests/BifrostQL.Integration.Test/local-databases.runsettings`.

A bare `dotnet test` of `BifrostQL.Integration.Test` or `BifrostQL.Server.Test` starts the containers it needs automatically through `LocalTestServices`, though it doesn't build the desktop SPA. If a database test is skipped locally, the containers were down and couldn't start; check the run's error output to see why.

### Test projects

| Project | Coverage | Command |
|---------|----------|---------|
| `tests/BifrostQL.Core.Test` | Core engine, SQL validation, and reference docs | `dotnet test tests/BifrostQL.Core.Test` |
| `tests/BifrostQL.Server.Test` | ASP.NET Core middleware, auth, and protocol adapters | `dotnet test tests/BifrostQL.Server.Test` |
| `tests/BifrostQL.Integration.Test` | SQL Server, PostgreSQL, MySQL, and SQLite | `tman test tests/BifrostQL.Integration.Test` |
| `tests/BifrostQL.AdapterConformance` | Shared security-conformance base for protocol adapters | Run via adapter test projects |
| `tests/BifrostQL.Mcp.Test` | MCP server adapter | `dotnet test tests/BifrostQL.Mcp.Test` |
| `tests/BifrostQL.Host.Test` | Reference web host | `dotnet test tests/BifrostQL.Host.Test` |
| `tests/BifrostQL.Tool.Test` | `bifrost` CLI commands | `dotnet test tests/BifrostQL.Tool.Test` |
| `tests/BifrostQL.UI.Tests` | Desktop UI host | `tman test tests/BifrostQL.UI.Tests` |
| `tests/BifrostQL.UI.E2E` | Desktop UI end-to-end suite | Run the command below |
| `tests/BifrostQL.PublicApi.Test` | Public API surface | `dotnet test tests/BifrostQL.PublicApi.Test` |

The desktop end-to-end suite runs on its own, outside `pnpm -r test`:

```bash
./scripts/build-ui-spa.sh && pnpm --dir tests/BifrostQL.UI.E2E e2e
```

### Hang detection

A test that hangs for 10 minutes fails the run, names the hanging test, and writes a mini dump to `TestResults` through `VSTestBlameHang*` in `Directory.Build.props`. Keep a dump type other than `none`: xUnit v3 runs each test project as its own executable, and without a dump the hung process stays behind holding memory, ports, and database connections.

### Writing unit tests

In `tests/BifrostQL.Core.Test`, schema fixtures live in `BifrostQL.Core.QueryModel.TestFixtures`. Start from a ready-made model like `StandardTestFixtures.SimpleUsers()` or `StandardTestFixtures.ECommerce()`, or build a custom `IDbModel` with `DbModelTestFixture.Create().WithTable(...).Build()`:

```csharp
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Schema;
using FluentAssertions;

public class UsersFieldTests
{
    [Fact]
    public void A_table_gets_a_root_query_field()
    {
        var model = StandardTestFixtures.SimpleUsers();

        var schema = DbSchema.FromModel(model);

        schema.Query.Fields.Should().Contain(field => field.Name == "Users");
    }
}
```

Run it with `dotnet test tests/BifrostQL.Core.Test --filter "FullyQualifiedName~UsersFieldTests"`.

### Isolated test databases

When a test needs its own SQL Server, PostgreSQL, or MySQL database instead of the shared fixtures, create it with `TestDatabases.CreateAsync` from `tests/BifrostQL.TestDb` rather than raw `CREATE DATABASE` SQL:

```csharp
await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "write scope");
// Exposes db.ConnectionString, db.Name, and db.ExecuteAsync(sql)
```

Pass `new TestDatabaseOptions { CreateClause = "..." }` when a test needs the engine's own `CREATE DATABASE` options.

`OutcomeTrackingTestFramework` tells the helper whether a test passed, which decides if its database is dropped or kept. It lives in `BifrostQL.TestDb` (`tests/BifrostQL.TestDb`), and `BifrostQL.Integration.Test`, `BifrostQL.Server.Test`, `BifrostQL.UI.Tests`, and `BifrostQL.Dba.Test` already register it in their `TestFramework.cs`, so add this line only in a new test project:

```csharp
using BifrostQL.TestDb;

[assembly: Xunit.TestFramework(typeof(OutcomeTrackingTestFramework))]
```

:::caution
The test containers trade crash safety for speed, so never put data you want to keep in them.
:::

Each isolated database gets a `bft_<utc>_<host>_<pid>_<seq>_<purpose>` name. Here's how cleanup works:

- **When a test passes**: The helper drops the database automatically.
- **When a test fails**: The helper keeps the database for inspection and prints its name.
- **On later runs**: On first engine use, a test process sweeps expired databases using the thresholds below, leaving alone any database under the max age whose owner process is still running.

| Environment variable | Default | What it controls |
|----------------------|---------|------------------|
| `BIFROST_KEEP_TEST_DBS` | unset (`1` to keep) | Keeps every test database after the run when set to `1` instead of dropping passed ones. |
| `BIFROST_TEST_DB_GRACE_MINUTES` | `10` | Sets the age in minutes before sweeping a `bft_` database whose owner process exited. |
| `BIFROST_TEST_DB_MAX_AGE_HOURS` | `24` | Sets the age in hours before sweeping any `bft_` database. |
| `BIFROST_TEST_DB_LEGACY_GRACE_MINUTES` | `60` | Sets the age in minutes before sweeping legacy test database names. |
| `BIFROST_TEST_DB_LOG` | unset | Overrides the log file path for drop and keep records. |

## Debug BifrostQL

### What the query logger writes

BifrostQL logs through `Microsoft.Extensions.Logging`. `QueryLoggingObserver` is enabled by default under `BifrostQL.Server.Logging.QueryLoggingObserver` and logs every GraphQL table query:

| Level | Message template | When it fires |
|-------|------------------|---------------|
| Debug | `Query parsed: Table={Table} Type={QueryType} Path={Path} CorrelationId={CorrelationId}` | The engine matches the query node to its table. |
| Debug | `Query transformed: Table={Table} FilterApplied={FilterApplied} CorrelationId={CorrelationId}` | Filter transformers finish running. |
| Debug | `Query executing: Table={Table} Sql={Sql} CorrelationId={CorrelationId}` | The statement is about to run; logged only when [both SQL logging settings](#configure-the-query-logger) are enabled. |
| Information | `Query completed: Table={Table} Duration={Duration}ms RowCount={RowCount} CorrelationId={CorrelationId}` | The query finishes under `SlowQueryThresholdMs`. |
| Warning | `Slow query: Table={Table} Duration={Duration}ms RowCount={RowCount} CorrelationId={CorrelationId}` | The query reaches `SlowQueryThresholdMs`; adds `Sql={Sql}` when [both SQL logging settings](#configure-the-query-logger) are enabled. |

For example, running a two-root-field query on the `shop` database with [both SQL logging settings](#configure-the-query-logger) enabled:

```graphql
{
  orders(limit: 1) { data { id customers { name } } }
  products(limit: 1) { data { name } }
}
```

produces a shortened log sequence like this for `orders` (omitting `Query transformed` and the matching entries for `products`):

```text
dbug: BifrostQL.Server.Logging.QueryLoggingObserver
      Query parsed: Table=orders Type=Standard Path=orders CorrelationId=X
dbug: BifrostQL.Server.Logging.QueryLoggingObserver
      Query executing: Table=orders Sql=SELECT [id] [id],[customer_id] [customer_id] FROM [dbo].[orders] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY; SELECT [a].[JoinId] [src_id], [b].[name] ...
info: BifrostQL.Server.Logging.QueryLoggingObserver
      Query completed: Table=orders Duration=32.9ms RowCount=2 CorrelationId=X
```

Every table query in one GraphQL request shares the same `CorrelationId`, so you can filter logs on it to trace a whole request. `RowCount` includes joined rows (`RowCount=2` covers the order and its joined customer).

### Configure the query logger

SQL text only logs when both `BifrostQL:Logging:LogSql` is `true` and `Logging:LogLevel:BifrostQL` is `Debug`. Paste both settings into the `appsettings.json` of the host you're debugging:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "BifrostQL": "Debug"
    }
  },
  "BifrostQL": {
    "Logging": {
      "EnableQueryLogging": true,
      "SlowQueryThresholdMs": 1000,
      "LogSql": true
    }
  }
}
```

| Option | Default | Effect |
|--------|---------|--------|
| `EnableQueryLogging` | `true` | Setting this to `false` disables the query logger. |
| `SlowQueryThresholdMs` | `1000` | Queries at or above this millisecond threshold log a `Slow query` warning instead of `Query completed`. |
| `LogSql` | `false` | When paired with `Logging:LogLevel:BifrostQL` at `Debug`, this includes SQL text in `Query executing` and `Slow query` entries; check who reads your logs first, because SQL names your tables and columns. |

Configure those options in code with `AddBifrostLogging` and `BifrostLoggingConfiguration`. With `SlowQueryThresholdMs` at `0`, `LogSql` at `true`, and `Logging:LogLevel:BifrostQL` at `Debug`, every query logs a `Slow query` warning with its SQL. Copy that SQL into your database's plan tool, such as `EXPLAIN ANALYZE` on PostgreSQL or `SET STATISTICS PROFILE ON` on SQL Server, to inspect slow queries. The logged SQL has parameter placeholders that you fill in with your own values first; keep in mind that `EXPLAIN ANALYZE` on PostgreSQL really runs the statement.

### Error codes

`BifrostExecutionError` exposes error codes in `extensions.code`. These are the codes you'll hit most while debugging engine, auth, or connection changes; see [GraphQL API Contract: Error codes](/BifrostQL/reference/graphql-api/#error-codes) for the full generated list, including constraint and validation codes like `CHECK_VIOLATION` and `VALIDATION_FAILED`.

| Code | When it happens |
|------|-----------------|
| `CONNECTION_FAILED` | A database connection error occurred (`ConnectionFailed` factory). |
| `SCHEMA_ERROR` | Schema loading or parsing failed (`SchemaError` factory). |
| `QUERY_ERROR` | Query validation failed (`QueryError` factory). |
| `DATABASE_ERROR` | A database failure occurred that no narrower code describes; raw database text stays hidden unless `BIFROST_EXPOSE_DB_ERRORS` is set. |
| `ACCESS_DENIED` | An authorization rule rejected a read or write. |

## Build and use the CLI from source

### Build, pack, and install locally

Build, pack, and install `BifrostQL.Tool` from your checkout:

```bash
dotnet build src/BifrostQL.Tool
dotnet pack src/BifrostQL.Tool --configuration Release
dotnet tool install --global --source src/BifrostQL.Tool/bin/Release BifrostQL.Tool
```

Use `--source` instead of `--add-source`: `--source` restricts the install to your local folder, whereas `--add-source` also checks NuGet and may pick a newer published version. Uninstall the tool when you're done with `dotnet tool uninstall --global BifrostQL.Tool`.

### Diagnose with `bifrost doctor` and `bifrost watch`

`bifrost doctor`, `bifrost test`, and `bifrost watch` work on SQL Server, PostgreSQL, MySQL, and SQLite. Run `bifrost doctor` to check the database connection and schema (pass `--connection-string` or `--config`):

```bash
bifrost doctor --connection-string "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
bifrost doctor --config ./bifrostql.json
```

On the `shop` database, `bifrost doctor` prints `All checks passed! No issues found.` after checking all 4 tables, and `bifrost test` reports 4 tables and 14 columns. If `--config` points to a missing file, `bifrost doctor --config ./nope.json` prints `Config file not found: ./nope.json` and exits with status 1. On SQLite, a `Data Source` that names no file fails in every CLI command and never creates an empty database.

To watch for schema changes while you work, run `bifrost watch`:

```bash
bifrost watch --connection-string "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
bifrost watch 10 --connection-string "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
```

`bifrost watch` polls every 5 seconds by default (or pass a positional interval in seconds, such as `10`) and prints a notice whenever tables, columns, views, or indexes change.

### Debug and add CLI commands

In VS Code, choose `BifrostQL.Tool (CLI)` and set `args` in `.vscode/launch.json` (for example, `"args": ["doctor", "--connection-string", "Server=localhost;..."]`).

To add a CLI command, add a class implementing `ICommand` under `src/BifrostQL.Tool/Commands/`, register it in `src/BifrostQL.Tool/Program.cs` (for example, `.Register(new InitCommand())`), and add tests in `tests/BifrostQL.Tool.Test/`.

### CLI commands reference

| Command | What it does |
|---------|--------------|
| `bifrost serve` | Starts a local GraphQL server. |
| `bifrost test` | Checks the database connection and prints table and column counts. |
| `bifrost schema` | Prints the generated GraphQL schema in Schema Definition Language (SDL). |
| `bifrost doctor` | Checks the database connection and schema, and reports a missing config file. |
| `bifrost watch` | Polls the database for schema changes. |
| `bifrost export [format]` | Writes the schema as `json`, `sql`, or `markdown`. |
| `bifrost config-validate` | Validates a `bifrostql.json` configuration file. |
| `bifrost config-generate` | Inspects the database and writes suggested metadata rules. |
| `bifrost undo-scrub` | Removes [purged row](/BifrostQL/guides/deferred-effects/#clear-the-store-by-the-history) values from the undo store. |
| `bifrost init` | Creates a default `bifrostql.json` configuration file. |

## Contribute

CI builds the solution, runs the test suites and desktop end-to-end tests, and checks formatting, line endings, and lockfiles. Run `./scripts/check-repo-hygiene.sh` locally to check build order, line endings, lockfiles, and copied files before you push, or pass `--full` to also run the workspace build, Prettier, and ESLint. Maintainers merge pull requests once every check is green.

Follow these conventions when preparing a pull request:

- **Commit subjects**: Use `type(scope): what changed`.
- **Test stack**: Write .NET tests with xUnit, NSubstitute, and FluentAssertions.
- **Fuzz tests**: Tag fuzz tests with `[Trait("Category", "Fuzz")]` so the epic tier skips them. Pin each test's seed so a failure in the release tier is repeatable.
- **Multi-target build**: Run `dotnet build BifrostQL.sln` after editing any multi-targeted project (see [Solution layout](#solution-layout)), because the epic tier builds `net10.0` only.
- **Changelog**: Add notable changes under `## Unreleased` at the top of `CHANGELOG.md`.
- **Generated reference docs**: Never hand-edit inside `<!-- generated:begin ... -->` and `<!-- generated:end ... -->` markers. Regenerate and commit them after changing XML summaries, metadata keys, schema generation, or options:
  ```bash
  BIFROST_UPDATE_REFERENCE=1 dotnet test tests/BifrostQL.Core.Test --filter Category=ReferenceDocs
  ```

Report bugs or open pull requests on the [BifrostQL GitHub repository](https://github.com/standardbeagle/BifrostQL) and [issue tracker](https://github.com/standardbeagle/BifrostQL/issues).

## Related

- [Configuration Reference](/BifrostQL/reference/configuration/): when you need config file keys, connection strings, or provider options.
- [GraphQL API Contract](/BifrostQL/reference/graphql-api/): for the full generated error-code list and wire behavior.
- [Host Options Reference](/BifrostQL/reference/host-options/): when you're changing ASP.NET Core host or middleware settings.
- [Desktop App](/BifrostQL/guides/desktop-app/): to see how end users run the Photino desktop workbench.
