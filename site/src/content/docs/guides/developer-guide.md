---
title: "Contributing to BifrostQL: Build, Test and Debug"
description: "Set up a BifrostQL development environment: .NET 10 and pnpm prerequisites, build and test scripts, CLI tool debugging, logging switches, and PR conventions."
---

Build with `dotnet build BifrostQL.sln`, test with `scripts/test-epic.sh`, and read the conventions below before opening a pull request.

## Development Setup

### Prerequisites

- .NET 11 SDK (pinned in `global.json`) and the .NET 10 runtime (the libraries target `net10.0` and `net11.0`; test projects default to `net10.0`)
- pnpm 11.1.1 for JavaScript workspaces
- Docker (for the SQL Server, PostgreSQL, MySQL, and MinIO test containers in `docker-compose.test.yml`)
- Visual Studio 2022, VS Code, or JetBrains Rider

### Clone and Build

```bash
git clone https://github.com/standardbeagle/BifrostQL.git
cd BifrostQL
pnpm install --frozen-lockfile
dotnet build
```

The root `pnpm-lock.yaml` is the only JavaScript lockfile. Do not add package-specific `package-lock.json` or nested `pnpm-lock.yaml` files for workspace packages.

### Solution Layout

- `src/BifrostQL.Abstractions/` — shared contracts (`MetadataKeys`, `BifrostExecutionError`, SQL primitives)
- `src/BifrostQL.Core/` — GraphQL engine, schema model, SQL generation, and modules (`net10.0`, `net11.0`)
- `src/BifrostQL.Server/` — ASP.NET Core hosting and protocol adapters (`net10.0`, `net11.0`)
- `src/BifrostQL.Anthropic/` — Claude for the chat endpoints (`net10.0`, `net11.0`)
- `src/BifrostQL.Nats/` — NATS JetStream event sink (`net10.0`, `net11.0`)
- `src/BifrostQL.Grpc/` — gRPC front door (`net10.0`, `net11.0`)
- `src/BifrostQL.Oidc/` — provider login and bearer tokens (`net10.0`, `net11.0`)
- `src/BifrostQL.Mcp/` — MCP server adapter (`net10.0`, `net11.0`)
- `src/BifrostQL.Aws/` — AWS S3 storage provider (`net10.0`, `net11.0`)
- `src/BifrostQL.Host/` — reference ASP.NET Core host (`net10.0`, `net11.0`)
- `src/BifrostQL.Tool/` — `bifrost` CLI tool (`net10.0`)
- `src/BifrostQL.UI/` — Photino desktop app and workbench (`net10.0`)
- `src/data/` — database dialects (`BifrostQL.SqlServer`, `BifrostQL.Ngsql`, `BifrostQL.MySql`, `BifrostQL.Sqlite`, all targeting `net10.0`, `net11.0`)
- `tests/` — test suites and shared helpers (see [Testing](#testing))

### JavaScript workspace commands

Workspace packages import each other's built `dist/`, so build a package's
workspace dependencies before testing, type-checking or running it:
`pnpm --sort --filter "<package>^..." build` (`"<package>..."` builds the
package too). `pnpm -r --sort build` builds everything.

```bash
# React package
pnpm --sort --filter "@bifrostql/react^..." build
pnpm --dir packages/@bifrostql/react test
pnpm --dir packages/@bifrostql/react typecheck

# edit-db package
pnpm --sort --filter "@standardbeagle/edit-db^..." build
pnpm --dir examples/edit-db test
pnpm --dir examples/edit-db ts

# documentation site
pnpm --dir site dev
pnpm --dir site build
```

### Desktop UI frontend

The Photino desktop app serves files from `src/BifrostQL.UI/wwwroot`, but that directory is Vite output and is not tracked. Make changes in `src/BifrostQL.UI/frontend/src` and rebuild the assets with:

```bash
./scripts/build-ui-spa.sh
```

The script also builds the workspace packages the SPA imports, and skips when nothing changed. `scripts/test-epic.sh` runs it before the tests, because `BifrostQL.UI.Tests` serves the built SPA; a bare `dotnet test` does not, and those tests then fail naming the script.

### Running the Web Host and Desktop UI

Start the reference web server host:

```bash
dotnet run --project src/BifrostQL.Host --framework net10.0
```

The host targets `net10.0` and `net11.0`, so `dotnet run` needs `--framework`.

Start the desktop UI in dev mode (watches `examples/edit-db`, runs `src/BifrostQL.UI` with `dotnet watch run --no-hot-reload -- --headless`, and starts the Vite dev server on `http://localhost:5173`):

```bash
./dev-ui.sh --port 5000
```

### Running Tests

The repository defines two test tiers:

```bash
# Epic tier: net10.0 only, excludes Category=Fuzz
./scripts/test-epic.sh

# Single project through the epic script
./scripts/test-epic.sh tests/BifrostQL.Server.Test

# Release tier: net10.0, net11.0 plus Category=Fuzz (-p:ReleaseTests=true)
./scripts/test-release.sh
```

With [tman](https://github.com/standardbeagle/tman) and [testwalk](https://github.com/standardbeagle/testwalk) installed, `tman test` runs the epic tier supervised and judges it from its test reports. Add a project path to run one project, or `--tier <name>` for another tier in `testwalk.kdl`. `tman test-release` runs the release tier the same way.

The test tiers use project references. `./scripts/pack-proof.sh` checks the NuGet packages themselves: it packs them into a local feed, then builds and runs small apps from that feed on .NET 10 and 11. Run it before a release and after a change to which package holds what.

Both scripts start `docker-compose.test.yml` (loopback ports `51433` for SQL Server, `55440` for PostgreSQL, `53306` for MySQL, and `59000` for MinIO) and run `scripts/build-ui-spa.sh` before invoking `dotnet test`. Outside CI, `BifrostQL.Integration.Test` reads the local container connection strings from `tests/BifrostQL.Integration.Test/local-databases.runsettings`.

### Test databases

A test that needs its own SQL Server, PostgreSQL or MySQL database gets it from `TestDatabases.CreateAsync` in `tests/BifrostQL.TestDb`, never from its own `CREATE DATABASE`:

```csharp
await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "write scope");
// db.ConnectionString, db.Name, db.ExecuteAsync(sql)
// Create options: new TestDatabaseOptions { CreateClause = "COLLATE Latin1_General_CI_AI" }
```

The test assembly registers the framework that tracks outcomes: `[assembly: Xunit.TestFramework(OutcomeTrackingTestFramework.TypeName, OutcomeTrackingTestFramework.AssemblyName)]`.

- **Names** look like `bft_20261204130559_3fa2c1_81234_0007_write_scope`: prefix, UTC creation time, a hash of the machine name, the owning process id, a sequence number and the purpose.
- **Settings.** Each database is created with test settings that trade crash durability for speed. SQL Server gets `RECOVERY SIMPLE`, `DELAYED_DURABILITY = FORCED`, no auto-close or auto-shrink, and presized files. PostgreSQL gets `synchronous_commit = off` and `jit = off`. The containers add server flags on top (PostgreSQL `fsync`, `synchronous_commit` and `full_page_writes` off; MySQL `innodb_flush_log_at_trx_commit=0`, no binary log, no doublewrite). Isolation and locking defaults are unchanged.
- **Cleanup.** A database is dropped when the tests that used it pass and kept when one fails; the failing test's output names it. The tests that used it are the test that created it, or the whole class or collection for a fixture. Set `BIFROST_KEEP_TEST_DBS=1` to keep every database.
- **Stale databases.** The first time a test process uses an engine, it sweeps that server. It drops `bft_` databases whose owner process is gone and that are older than 10 minutes (`BIFROST_TEST_DB_GRACE_MINUTES`), and any `bft_` database older than 24 hours (`BIFROST_TEST_DB_MAX_AGE_HOURS`). It also drops names from before the helper (`bifrost_test_<guid>` and similar) once they are an hour old (`BIFROST_TEST_DB_LEGACY_GRACE_MINUTES`). A database whose owner is still running is never dropped before the 24-hour limit, so runs from other worktrees are safe. Every drop and keep is logged to `~/.local/share/bifrost/test-databases.log` (`BIFROST_TEST_DB_LOG` overrides).

A bare `dotnet test` skips container startup and the SPA build, so env-gated database tests skip or fail when the containers are down and `BifrostQL.UI.Tests` fails when `src/BifrostQL.UI/wwwroot` is missing. Once the containers and SPA are up, you can target individual projects or tests directly:

```bash
# Run specific test project
dotnet test tests/BifrostQL.Core.Test

# Run with verbose output
dotnet test --logger "console;verbosity=detailed"

# Run specific test
dotnet test --filter "FullyQualifiedName~GqlObjectQueryEdgeCaseTest"
```

A test that hangs for 10 minutes fails the run, which names it and writes a mini dump of the test process to `TestResults` (`VSTestBlameHang*` in `Directory.Build.props`). Keep a dump type other than `none`: the tests run on xunit v3, where each test project is a program of its own, and without a dump the run ends but the hanging program stays behind with its memory, ports and database connections.

## VS Code Development

### Recommended Extensions

`.vscode/extensions.json` recommends C# Dev Kit, .NET Test Explorer, GitLens and GraphQL; VS Code offers to install them when you open the folder.

### Launch Configurations

The `.vscode/launch.json` file defines five configurations:

- `BifrostQL.Host (web)` — Run the web API server
- `BifrostQL.Tool (CLI)` — Debug CLI commands
- `BifrostQL.UI (Desktop)` — Run the desktop application
- `Run Tests` — Execute the test suite
- `.NET Core Attach` — Attach to a running .NET process

## CLI Tool Development

### Building the CLI Tool

```bash
dotnet build src/BifrostQL.Tool
dotnet pack src/BifrostQL.Tool --configuration Release
```

### Installing Locally for Testing

```bash
dotnet tool install --global --add-source src/BifrostQL.Tool/bin/Release BifrostQL.Tool
```

### Uninstalling

```bash
dotnet tool uninstall --global BifrostQL.Tool
```

### CLI Commands Reference

| Command | Description |
|---------|-------------|
| `bifrost serve` | Start GraphQL server |
| `bifrost test` | Test database connection |
| `bifrost schema` | Print GraphQL schema |
| `bifrost doctor` | Diagnose configuration issues |
| `bifrost watch` | Watch for schema changes |
| `bifrost export [format]` | Export schema (json/sql/markdown) |
| `bifrost config-validate` | Refuse any config file `serve` refuses (same shape and kind checks) and parse metadata rules with the server's parser; with `--connection-string`, load the model and run model-load validation |
| `bifrost config-generate` | Auto-generate config rules |
| `bifrost init` | Create default config file |

`serve`, `test`, `schema`, `watch`, `export` and `config-generate` take the connection string from `--connection-string`, or else from `connectionStrings.bifrost` in the config file (`--config <path>`, or `bifrostql.json` in the working directory). Either way, a config file that exists must pass the checks `serve` applies, and an explicit `--config` path that names no file is refused. `schema` and `export` build the model through `serve`'s own model build, with the file's `Metadata` rules, so they show what `serve` would serve; a rule the database cannot satisfy refuses them (exit 1) with the validator's message, as it refuses `serve`'s startup. `config-generate` is the bootstrap tool: it reads the database without the file's `Metadata` rules, so it runs before those rules match the database and still detects tables the file hides.

### Debugging CLI Commands

In VS Code, use the "BifrostQL.Tool (CLI)" launch configuration. Modify the `args` array in `launch.json` to test different commands:

```json
"args": ["doctor", "--connection-string", "Server=localhost;..."]
```

### Adding New CLI Commands

1. Create a class implementing `ICommand` in `src/BifrostQL.Tool/Commands/`
2. Register it on `CommandRouter` in `src/BifrostQL.Tool/Program.cs`
3. Update `WriteHelp` in `src/BifrostQL.Tool/Commands/CommandRouter.cs` if the command belongs under Developer Commands
4. Add tests in `tests/BifrostQL.Tool.Test/`

## Logging and Debugging

BifrostQL logs through Microsoft.Extensions.Logging. Its loggers use the type's full name as the category, so every BifrostQL category starts with `BifrostQL.` and one `Logging:LogLevel` entry covers them all.

### What the query logger writes

`QueryLoggingObserver` is on by default and logs each table query read through GraphQL, under the category `BifrostQL.Server.Logging.QueryLoggingObserver`:

| Level | Message template | When |
|-------|------------------|------|
| Debug | `Query parsed: Table={Table} Type={QueryType} Path={Path} CorrelationId={CorrelationId}` | The query node is matched to its table |
| Debug | `Query transformed: Table={Table} FilterApplied={FilterApplied} CorrelationId={CorrelationId}` | Filter transformers (tenant, soft delete, policy) have run |
| Debug | `Query executing: Table={Table} Sql={Sql} CorrelationId={CorrelationId}` | Only with `LogSql` on: the statement is built and about to run |
| Information | `Query completed: Table={Table} Duration={Duration}ms RowCount={RowCount} CorrelationId={CorrelationId}` | The query finished under the slow-query threshold |
| Warning | `Slow query: Table={Table} Duration={Duration}ms RowCount={RowCount} CorrelationId={CorrelationId}` | The query took longer than `SlowQueryThresholdMs` |

With `LogSql` on, two entries carry the statement: the Debug `Query executing` entry above, and the slow-query warning, which becomes `Slow query: Table={Table} Duration={Duration}ms RowCount={RowCount} Sql={Sql} CorrelationId={CorrelationId}`. With `LogSql` off, no query log entry includes SQL text.

### Configure the query logger

Set the options under `BifrostQL:Logging`, which `BindStandardConfig` reads:

```json
{
  "BifrostQL": {
    "Logging": {
      "EnableQueryLogging": true,
      "SlowQueryThresholdMs": 1000,
      "LogSql": false
    }
  }
}
```

| Option | Default | Effect |
|--------|---------|--------|
| `EnableQueryLogging` | `true` | `false` removes the query logger |
| `SlowQueryThresholdMs` | `1000` | Queries that take this long or longer log the `Slow query` warning instead of `Query completed` |
| `LogSql` | `false` | Logs the SQL text in a Debug `Query executing` entry and adds it to the slow-query warning. The text names your tables and columns, so consider who reads the logs before turning it on |

A `BifrostLoggingConfiguration` instance you register before `AddBifrostQL` is the starting point: the keys present in `BifrostQL:Logging` override it, and the settings the section leaves out keep your values. `AddBifrostLogging(o => ...)` called after `AddBifrostQL` runs its callback on those settings.

### Turn on Debug output

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "BifrostQL": "Debug"
    }
  }
}
```

Or in code:

```csharp
builder.Logging.SetMinimumLevel(LogLevel.Debug);
builder.Logging.AddConsole();
```

To see the SQL of every query while developing, set `LogSql` to `true` and turn on Debug output for `BifrostQL`: each query then logs a `Query executing` entry with its statement. Without Debug output, lowering `SlowQueryThresholdMs` to `0` gets the statement into the Warning-level slow-query entry instead.

### Correlation IDs

Each query log entry carries a `CorrelationId`, assigned once per GraphQL request, so every table query in one request logs the same value. Filter your log store on it to follow one request through parsing, transformation and execution.

## Error Handling

### Error Codes

`BifrostExecutionError` exposes these error codes in `extensions.code`. See [GraphQL API Contract — Error codes](/BifrostQL/reference/graphql-api/#error-codes) for the full generated list.

| Code | Description |
|------|-------------|
| `ACCESS_DENIED` | Read rejected by an authorization transformer (tenant scoping, row/column policy) |
| `CONFLICT` | Unique or primary-key violation, or other conflict with stored rows |
| `DATABASE_ERROR` | Database failure no narrower code describes; raw text is hidden unless `BIFROST_EXPOSE_DB_ERRORS` is set |
| `EXCLUSION_VIOLATION` | Exclusion-constraint violation (PostgreSQL SQLSTATE `23P01`) |
| `FOREIGN_KEY_VIOLATION` | Foreign-key violation, on every dialect (PostgreSQL SQLSTATE `23503`) |
| `INVALID_VALUE` | Value the database could not read as its column's type |
| `NOT_FOUND` | Unknown table or key, malformed address, or row scoped away by the read pipeline |
| `STATEMENT_TIMEOUT` | Statement cancelled by the database or driver at its time limit |
| `CONNECTION_FAILED` | Database connection error (raised by the `ConnectionFailed` factory) |
| `SCHEMA_ERROR` | Schema loading or parsing error (raised by the `SchemaError` factory) |
| `QUERY_ERROR` | Query validation error (raised by the `QueryError` factory) |

### Using the Doctor Command

The `doctor` command diagnoses common issues:

```bash
# Check connection and configuration
bifrost doctor --connection-string "..."

# Check with config file
bifrost doctor --config ./bifrostql.json
```

This checks:
- Connection string format
- Database connectivity
- Schema access permissions
- Configuration file validity: the file goes through the reader `serve` and `config-validate` use, so doctor refuses exactly the files they refuse

## Schema Watching

### Watch for Changes

During development, watch for database schema changes:

```bash
# Check every 5 seconds (default)
bifrost watch --connection-string "..."

# Custom interval (10 seconds)
bifrost watch 10 --connection-string "..."
```

When changes are detected, restart your BifrostQL server to pick them up.

## Performance Debugging

### Slow Query Detection

Slow queries log at Warning with their table, duration and row count; see [What the query logger writes](#what-the-query-logger-writes) for the format and [Configure the query logger](#configure-the-query-logger) for the threshold. To find what makes a query slow, turn on `LogSql`, copy the statement from the warning, and run it with your database's plan tool (`EXPLAIN ANALYZE` on PostgreSQL, `SET STATISTICS PROFILE ON` on SQL Server).

## Testing

| Project | Scope | Command |
|---------|-------|---------|
| `tests/BifrostQL.Core.Test` | Core unit tests, SQL validation, reference-doc checks | `dotnet test tests/BifrostQL.Core.Test` |
| `tests/BifrostQL.Server.Test` | ASP.NET Core middleware, auth, and protocol adapter tests | `dotnet test tests/BifrostQL.Server.Test` |
| `tests/BifrostQL.Integration.Test` | Live SQL Server, PostgreSQL, MySQL, and SQLite tests (uses `docker-compose.test.yml`) | `./scripts/test-epic.sh tests/BifrostQL.Integration.Test` |
| `tests/BifrostQL.AdapterConformance` | Shared security-conformance suite for protocol adapters | Run via adapter test projects |
| `tests/BifrostQL.Mcp.Test` | MCP server adapter tests | `dotnet test tests/BifrostQL.Mcp.Test` |
| `tests/BifrostQL.Host.Test` | Reference host tests | `dotnet test tests/BifrostQL.Host.Test` |
| `tests/BifrostQL.Tool.Test` | `bifrost` CLI tests | `dotnet test tests/BifrostQL.Tool.Test` |
| `tests/BifrostQL.UI.Tests` | Desktop UI host tests (requires `scripts/build-ui-spa.sh`) | `./scripts/test-epic.sh tests/BifrostQL.UI.Tests` |
| `tests/BifrostQL.PublicApi.Test` | Public API surface tests | `dotnet test tests/BifrostQL.PublicApi.Test` |

Shared test helpers live in `tests/BifrostQL.Testing/`.

### Writing Tests

Use the test fixtures for common setup:

```csharp
public class MyTests : IClassFixture<DbModelTestFixture>
{
    private readonly DbModelTestFixture _fixture;

    public MyTests(DbModelTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void MyTest()
    {
        var model = _fixture.Model;
        // Test code
    }
}
```

## Contributing

Meet these conventions before opening a pull request:

- **Test stack:** Write tests with xUnit, NSubstitute, and FluentAssertions.
- **Fuzz tests:** Tag fuzz tests with `[Trait("Category", "Fuzz")]` and use pinned seeds so `scripts/test-epic.sh` excludes them and `scripts/test-release.sh` runs them deterministically.
- **Multi-TFM build:** Run `dotnet build BifrostQL.sln` before finishing when touching `BifrostQL.Abstractions`, `BifrostQL.Core`, `BifrostQL.Server`, `BifrostQL.Mcp`, `BifrostQL.Aws`, `BifrostQL.Host`, or `src/data/*`. The epic test tier builds `net10.0` only, and code that compiles there can still break on `net11.0`.
- **Changelog:** Add notable changes under the top `## Unreleased` heading in `CHANGELOG.md`.
- **Generated reference docs:** Never hand-edit inside `<!-- generated:begin ... -->` / `<!-- generated:end ... -->` markers. After changing XML summaries, metadata keys, schema generation, or options, regenerate and commit the updated pages with:
  ```bash
  BIFROST_UPDATE_REFERENCE=1 dotnet test tests/BifrostQL.Core.Test --filter Category=ReferenceDocs
  ```
- **Desktop UI assets:** Edit `src/BifrostQL.UI/frontend`, never `src/BifrostQL.UI/wwwroot`, and rebuild with `./scripts/build-ui-spa.sh`.

Report bugs or propose changes on the [BifrostQL GitHub repository](https://github.com/standardbeagle/BifrostQL) and [issue tracker](https://github.com/standardbeagle/BifrostQL/issues).

## Related

- [Installation & Setup](/BifrostQL/getting-started/)
- [Configuration Reference](/BifrostQL/reference/configuration/)
- [GraphQL API Contract](/BifrostQL/reference/graphql-api/)
- [Host Options Reference](/BifrostQL/reference/host-options/)
- [Desktop App](/BifrostQL/guides/desktop-app/)
- [Extending BifrostQL](/BifrostQL/guides/extensibility/)
