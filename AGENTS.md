# BifrostQL Agent Guide

BifrostQL is a .NET library that publishes a SQL database as a GraphQL API, building the GraphQL schema from the database schema. Non-GraphQL front doors (pgwire, RESP, LDAP, gRPC, OData, S3, MCP, feeds) run on the same pipeline.

This file holds only rules that change what you do. The incidents behind them live in `docs/solutions/bifrostql/` and git history (full pre-trim text: `git show 58d13dfb:AGENTS.md`). Most rules name a single home and the test that pins it: extend the home, never write a second copy.

## Build & Test

```bash
dotnet build BifrostQL.sln
tman test                                     # epic tier through testwalk (testwalk.kdl), excludes Category=Fuzz; the test entry point
tman test tests/BifrostQL.Server.Test         # one project; further args go to dotnet test
tman test-by-name '<name from tman list-tests>'  # one test
tman test-js                                  # the JS packages' suites
tman test-release                             # release tier: net9/10/11 + Fuzz (-p:ReleaseTests=true)
scripts/build-ui-spa.sh && pnpm --dir tests/BifrostQL.UI.E2E e2e   # desktop E2E, on its own (never in pnpm -r test)
./dev-ui.sh [--port 5000]                     # desktop UI dev mode (edit-db watch + backend + Vite)
dotnet run --project src/BifrostQL.Host --framework net10.0       # web server
./scripts/kill-dev-processes.sh [--kill]      # stray dev processes for this checkout (dry-run default)
scripts/check-repo-hygiene.sh [--full]        # Repo Hygiene workflow locally: build order, line endings, lockfiles, copies; --full adds build+prettier+eslint+clean tree
```

- Both test scripts start `docker-compose.test.yml` (loopback ports 51433/55440/53306, MinIO 59000, `restart: "no"`; a bare `dotnet test` of Integration.Test or Server.Test starts the ones it needs, `LocalTestServices`) and run `scripts/build-ui-spa.sh`, because `BifrostQL.UI.Tests` serves the SPA; a bare `dotnet test` skips the SPA build. `tests/BifrostQL.Integration.Test/local-databases.runsettings` is the one copy of the `BIFROST_TEST_*` connection strings; a bare `dotnet test` reads it outside CI. An env-gated skip locally means the containers are down and could not be started (the run's stderr says why).
- Epic tier builds net10.0 only. If you touch `src/BifrostQL.Server/`, `src/BifrostQL.Core/` or `src/BifrostQL.Abstractions/` (multi-TFM), run `dotnet build BifrostQL.sln` before finishing: net10- or net11-only BCL APIs pass epic and break release.
- A test that needs its own SQL Server/Postgres/MySQL database gets it from `TestDatabases.CreateAsync` (`tests/BifrostQL.TestDb`), never an ad-hoc `CREATE DATABASE`: it names, tunes, keeps-on-failure and sweeps them, and the containers are shared by every checkout. A failed test's database stays (its output names it) until a later run's sweep after 24 h.
- Desktop E2E (`tests/BifrostQL.UI.E2E`) runs alone: its script is `e2e`, so `pnpm -r test` leaves it out (`scripts/check-e2e-out-of-fanout.mjs`), with the config's one worker. Its `globalTimeout` is a hang ceiling, not a speed budget; raise it in the config when the suite outgrows it, never per run.
- Tag fuzz tests `[Trait("Category", "Fuzz")]` with pinned `InlineData` seeds.
- A test still running after 10 min fails the run, naming it, with a mini dump in `TestResults` (`VSTestBlameHang*` in `Directory.Build.props`). Raise it for one run with `-p:VSTestBlameHangTimeout=...`, never in the props.
- Tests: xUnit + NSubstitute + FluentAssertions; SQL validation via `Microsoft.SqlServer.TransactSql.ScriptDom`.
- Writing a test: `.claude/rules/regression-test-non-vacuous.md` loads when you touch `tests/**`.
- Line endings: every text file is LF (`.gitattributes`: `* text=auto eol=lf`; only `*.bat`/`*.cmd` are CRLF), and git normalizes on `git add`. A tool that needs CRLF in another file gets an `eol=crlf` line there, never `-text`. `node scripts/check-line-endings.mjs` (commits since main) or `--staged` still fails on a flip; a deliberate conversion needs a `Line-endings: <reason>` trailer.

## Generated output

- `src/BifrostQL.UI/wwwroot` is Vite output of `src/BifrostQL.UI/frontend`. Never hand-edit; `scripts/build-ui-spa.sh` builds it, skipping when inputs are unchanged.
- `samples/HostedSpa/wwwroot` is committed on purpose (`HostedSpaSmokeTests` serves it, no pnpm step). It inlines `@bifrostql/react`, `app-shell` and `types`, so after changing `samples/HostedSpa/spa/src` or any of them, run `pnpm --sort --filter "membership-manager-spa..." build` and commit the regenerated `wwwroot/`.
- `bin`, `obj`, `node_modules`, `dist`, coverage and Storybook output are artifacts.

## Package manager

pnpm 11.1.1 (root `packageManager`), one root `pnpm-lock.yaml` for every workspace package including docs. No `package-lock.json` or nested lockfiles. Use `pnpm --dir <pkg>` / `pnpm --filter <pkg>`.

## Request flow

`BifrostHttpMiddleware` → `BifrostDocumentExecutor` (cached `DbModel` + `ISchema`) → `SqlVisitor` builds the `GqlObjectQuery` tree → filter/mutation transformers → `GqlObjectQuery.AddSqlParameterized()` → `SqlExecutionManager` → response.

Only table root fields enter the `GqlObjectQuery` tree. Other root fields (introspection, `<t>Aggregate`/`Pivot`/`History`, `_rawQuery`, `_dbSchema`) have their own resolvers. Sibling root resolvers share one parse task, so a throw in the builder faults the whole document.

## Core rules

- **Selection-derived SQL** walks `context.FieldAst.SelectionSet` through `Resolvers/SelectionWalk.cs`. Never read `IResolveFieldContext.SubFields`: it is keyed by alias and loses columns when one field has ≥2 aliases.
- **Table identity is `IDbTable`, not a bare `DbName`.** One name can exist in two schemas. Thread the resolved `IDbTable` through. Client-supplied names: reads use schema-qualified `GetTableFromDbName(schema, name)` or `TryGet*`; writes use `IDbModel.TryGetTableFromClientName`. A miss goes through `BifrostErrorSink.LookupMiss`, and the wire text carries no name. Pinned by `ReadPathTableIdentityHygieneTests`.
- **Keyed writes:** predicate columns come from `TableMutationPipeline.SelectPredicateColumns` (pre-chain). The key/SET split lives in `MutationArgumentBinder`. Statement text and the zero-row policy (`EnsureAffectedRows`) live in `MutationCommandExecutor`. Pinned by `KeyedWriteSourceScanTests`.
- **Row ceiling:** every client-reachable row read goes through `GqlObjectQuery.ResolveRowWindow`. The one exception is the engine-only `GqlObjectQuery.ReadsWholeSet` behind `BifrostOperationContext.QueryAllAsync` (host code, one snapshot); never set it from a wire surface. Pass the raw `Limit` and never add `?? DefaultRowWindow`. A flat collection passes `-1` explicitly. The cap goes in the query with an ORDER BY; client-side `.Take(n)` is not a cap. Report truncation with a cap+1 sentinel in the surface's own response envelope. When auditing a limit guard, check for a `return` above the call site.
- **Mutation input normalisation** goes in `MutationTransformersWrap.TransformAsync`, the shared pre-chain seam for executing writes. Keep it out of `MutationArgumentBinder`: insert and delete execution bypass it. Operation-id replay returns the recorded result without running normalisation or the transformer chain.
- **Write events/observers** fire only when `AffectedRows > 0`. Never gate on the scalar `Value`: on a single-column-PK table it is the key.
- **Hook gates** ask applicability (`AppliesTo(IDbTable)` / `AnyApplies`), never registration. The registrar adds every hook to every host.
- **Config validators** call the runtime parse function (`BatchMutationPipeline.GetMaxBatchSize`, `HistoryConfig.FromTable`, …), never a second parser.
- **Hook state:** `MutationState` is per action, `TransactionState` is per transaction. Per-action state left in the transaction bag leaks into the next row.
- **`BifrostErrorSink`** is the one sanitize-the-wire/log-the-detail seam. Attach a logger with `BifrostErrorSink.Attach`, never `??=`. Server-caused faults (database down, plugin unregistered) go through `ServerFault` (Error, exception attached); client-caused refusals through `LookupMiss` / `Sanitized` (Debug).
- **Client text in a log message** (header, body field, protocol token, an exception message quoting the caller's bytes) goes through `BifrostQL.Server.Logging.LogText.Escape`, never a local escape. Pinned by `LogTextTests`.

## Protocol adapters

An adapter owns only the wire and the codec. Reads go through `IQueryIntentExecutor`, writes through `IMutationIntentExecutor`, identity through `IBifrostAuthContextFactory` (fail-closed). Non-HTTP adapters host on a Kestrel `ConnectionHandler` + `IHostedService`. Security checklist: `.claude/rules/protocol-adapter-security.md` (invariants are cited by number in code comments).

### Listener Exposure Posture

Undeclared means `loopback`. Widening (loopback → lan → public) is the operator's decision, never an agent's. Shipped defaults:

| Listener | Port | Posture | Max connections | Pre-auth deadline | Idle | Max message |
|---|---|---|---|---|---|---|
| pgwire | 5432 | loopback (`PgWireOptions.BindAddress`) | `MaxConnections` 100 | `HandshakeTimeout` 30 s; failed auth only, per 1 min: `MaxAuthAttemptsPerSource` 100, `MaxAuthAttemptsPerAccount` 10 (per address and login), `MaxAuthAttemptsPerAccountAcrossSources` 100 | reads none; post-auth writes `WriteTimeout` 60 s | 1 MiB; per session `MaxSessionStatementBytes` 8 MiB held by named statements (text, cached parse, OIDs), `MaxSessionPortalBytes` 32 MiB of bound parameters, pinned statements, translated plans, catalog rows and suspended rows (portals close at Sync) |
| RESP | 6379 | loopback (`RespWireOptions.BindAddress`) | 100, taken before TLS | `AuthenticationTimeout` 30 s (bounds reads and writes) | `IdleTimeout` 10 min; each write `WriteTimeout` 1 min | `MaxBulkLength` / `MaxFrameLength` 1 MiB; before AUTH `MaxPreAuthFrameLength` 4 KiB, flat array of ≤7 bulk strings |
| LDAP / LDAPS | 389 / `LdapsPort` (null = off) | loopback (`LdapWireOptions.BindAddress`) | 100 shared across both | `AuthenticationTimeout` 30 s (bounds reads and writes), `TlsHandshakeTimeout` 30 s | `IdleTimeout` 5 min (credentialed only); each write `WriteTimeout` 1 min | 1 MiB |
| gRPC | 5090 | loopback (`GrpcWireOptions.BindAddress`); gRPC routes answer only on this port, and this port serves nothing else (`GrpcListenerIsolation`, keyed on the accepting socket's local port) | `MaxConcurrentConnections` 100 | Kestrel HTTP/2 | Kestrel | Kestrel |
| HTTP (GraphQL, S3, OData, MCP-HTTP, Prometheus, `POST /_schema-reload` admin-only) | host Kestrel | host's | host | host | host | host |
| File transfers `PUT /_upload/<secret>`, `GET /_blob?s=<seal>` (mounted by `UseBifrostQL`/`UseBifrostEndpoints`; no session, the address is the permission) | host Kestrel | host's | 32 uploads, 64 downloads per host, then 503 (`TransferLimits`) | every request is pre-auth: 10 min whole-request deadline, 5 s per endpoint asked for an upload | host | upload: exactly the size its target was issued for, counted as it arrives, never above the column's `maxSize`; seal 8 KiB |
| HTTP/3 `UseBifrostHttp3` (HTTPS + plaintext HTTP) | 5001 / `HttpPort` 5000 (null = off) | loopback (`BifrostHttp3Options.ListenAddress`, Host key `BifrostQL:Http3:ListenAddress`) | host Kestrel | host | host | host |
| Binary WS `/bifrost-ws` | host Kestrel | host's | `UseBifrostBinary(maxConnections:)` 100 per mount; 16 concurrent requests per connection (`MaxConcurrentRequestsPerConnection`) | `firstFrameTimeout` 30 s | `idleTimeout` 10 min; `writeTimeout` 30 s per frame sent (abort) | frame 4 MiB; reassembly 64 MiB/session, 128 MiB/connection (received bytes plus 64 B per held fragment, held until the request ends) |
| LLM chat `/_chat` | host Kestrel | host's (bifrostui: loopback only, never mounted with `--expose`) | host | identity gate (and a pinned profile's `RequireRole`, `BifrostChatOptions.Profile`) before body read | one SSE stream per conversation | `MaxMessageLength` 32768 chars; body 6×that + 1 KiB (received bytes); media route `MaxMediaBytes` 16 MiB |
| CLI `bifrost serve` | `--port` 5000 | loopback `127.0.0.1` (Host header must be loopback, no CORS); `--host` widens with a warning | Kestrel default | none: no auth, loopback is the only gate | Kestrel | Kestrel |
| Desktop UI `bifrostui` | `--port` | loopback `127.0.0.1` (Host header must be loopback, no CORS); `--expose` widens to LAN and drops the Host check | host | none: loopback is the only gate. `/_chat` (only with `ANTHROPIC_API_KEY` in the env and a chat table pair) runs as the fixed `sub=desktop` principal, stamped only when peer and Host are both loopback; key + `--expose` exits 2 | host | host |

`bifrostui --enable-http-bridge` (`/_bridge/{kind}`) runs SQL with no auth. It refuses to start alongside `--expose` (exit 2), and every POST needs `X-Bifrost-Bridge: 1` + `Content-Type: application/json`. The header is the load-bearing half.

The new-front-door checklist is in `.claude/rules/protocol-adapter-security.md`.

## Key components

| Component | Location |
|---|---|
| `DbModel` (pure schema data) | `Model/DbModel.cs` |
| `TableRelationshipOrchestrator` | `Model/Relationships/` |
| `GqlObjectQuery` (query tree → SQL) | `QueryModel/GqlObjectQuery.cs` |
| `ISqlDialect` | `QueryModel/ISqlDialect.cs` |
| `ResolverBase` | `Resolvers/ResolverBase.cs` |
| `MetadataKeys`, `StringNormalizer` | `src/BifrostQL.Abstractions/Model/MetadataKeys.cs`, `src/BifrostQL.Core/Utils/StringNormalizer.cs` |
| `AppMetadataModel` (client presentation overlay, never merged into schema metadata) | `AppMetadata/` |
| `IProtocolAdapter` (`AddProtocolAdapter<T>`), `ProtocolSessionHost` | `BifrostQL.Server/` |
| `BifrostMcpAdapter`: `McpAuthOptions.Mode` defaults to `FailClosed`, so snippets must declare a mode | `BifrostQL.Mcp/` |
| `IQueryIntentExecutor`, `IMutationIntentExecutor` | `Resolvers/` |
| `ProtocolAdapterConformanceTests` (derive per adapter; opt-in `AdapterSupports*` flags) | `tests/BifrostQL.AdapterConformance/` |

## Extension points

- Dialects: `SqlDialectBase` (SQL Server `[x]`, `+`), `StandardConcatDialectBase` (Postgres/SQLite `"x"`, `||`), `LimitOffsetDialectBase` (MySQL `` `x` ``, `CONCAT()`).
- Filters `SingleColumnFilterTransformerBase`, mutations `MetadataMutationTransformerBase`, resolvers `TableResolverBase`, observers `IQueryObserver`. Priority: 0–99 security, 100–199 data filtering, 200+ app.
- Metadata keys live only in `MetadataKeys`. A new key means updating `MetadataKeys`, validation allow-lists, docs and tests. Tenant and soft-delete keys are security-critical.
- No user input in SQL text, no sync I/O in resolvers, no magic strings, `StringNormalizer` instead of `ToLowerInvariant().Trim()`.

## Clients

- **Client stack:** the shipped chain is `src/BifrostQL.UI/frontend` → `@standardbeagle/edit-db` → `@bifrostql/react`. `@bifrostql/react` is the supported low-level hook and client layer; edit-db's data layer is built on it (#88), so a breaking change in react is a breaking change for the shipped UI. `@bifrostql/app-shell` is experimental. Client rules (fetch clients, transport, table hook, GraphQL text) are in `.claude/rules/clients.md`; composite keys in `.claude/rules/composite-pk-compliance.md`. Both load when you touch client code.

## Merging

Reviewed, and its own checks green: put the label `merge-ready` on the pull request (`gh pr edit <PR> --add-label merge-ready`) and go on with other work. Do not merge by hand, do not wait for it, and do not merge main into it again unless it conflicts.

- The merge queue merges the labelled pull requests onto main's tip, tests them together once (`.github/workflows/merge-batch.yml`) and moves main to the commit that was tested. It splits a batch that fails, and only the pull request that breaks it loses the label and gets a comment naming the failing test: fix that, push, label it again.
- A change under the paths that start `docs.yml` (`site/**`), or of `docs.yml` itself, publishes the docs site when it lands. It also needs the label `docs-approved`, which stands for the owner's yes: only the coordinating session sets it, never the agent of the pull request. Without it the queue passes the pull request over with a comment, and the rest of the batch goes on.
- Security fixes go first: label it, then `MERGE_BATCH_REPO=standardbeagle/BifrostQL python3 ~/.local/lib/merge-batch/merge-batch.py first <PR>` on the machine that runs the queue.
- A new check goes into `merge-batch.yml` too, or a batch lands without it. The queue takes no pull request from a fork.

## Releases & Changelog

- The NuGet version is `0.5.<CI run number>` from `v0.5.0` on, `0.4.<CI run number>` before, not the tag: tag `v0.4.28` shipped as NuGet `0.4.740`. The tag's CI run also dispatches `bifrostql-npm-publish.yml` (`@bifrostql/types` + `@bifrostql/react`) with the same version, and its last step dispatches `npm-publish.yml` (`@standardbeagle/edit-db`, which depends on react) with that version; `npm-publish.yml` waits for `@bifrostql/react@<version>` on the registry and publishes a `pnpm pack` tarball. npm trusted publishing names those two workflows, so publish only through them. `@bifrostql/react` 0.4.2 and earlier were dispatched by hand.
- New `CHANGELOG.md` entries go only under the single top `## Unreleased` heading.
- At tag time, rename that section to `## 0.5.N — <date> (<theme>)` with a ``Tag `v0.5.N` · NuGet `0.5.<run>` `` line, add a row to `## Versions`, and open a fresh `## Unreleased`. A failed publish's changes roll into the next successful tag's section. Mirror all of it in `site/src/content/docs/reference/changelog.md`.
- After a tag, bump the package pins in `templates/bifrost/BifrostQLProject.csproj`.
- At tag time, set `version` in `plugins/bifrostql/.claude-plugin/plugin.json` to the tag (`0.5.N`), so `/plugin` users get the updated skills.

## Docs

Canonical user docs: `site/src/content/docs`. `docs-research` is exploratory and may be stale.

- Consumer-facing material goes in `site/` and `plugins/bifrostql/` (Claude Code skills). `docs/` is internal; never link consumers to it.
- `site/src/content/docs/reference/{graphql-api,graphql-sample-schema,metadata-keys,host-options}.md` carry `<!-- generated:begin X -->` regions written by `tests/BifrostQL.Core.Test/ReferenceDocs/`. Never hand-edit inside a region. Fix the source (XML `<summary>`, allow-list, options default) and run `BIFROST_UPDATE_REFERENCE=1 dotnet test tests/BifrostQL.Core.Test --filter Category=ReferenceDocs`. Text outside the regions is hand-written.
- Those pages render `<summary>` first paragraphs. Write them for a consumer (what it does, what the caller sees), and put maintainer detail in a `<para>` after.
- A new metadata key needs a `<summary>` on its constant: the test fails on a key with no description. When a change retires a mechanism, follow `.claude/rules/steering-docs-follow-mechanism-changes.md`.
