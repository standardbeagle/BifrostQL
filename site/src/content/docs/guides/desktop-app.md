---
title: "BifrostQL Desktop App: Local SQL & GraphQL Explorer"
description: "Run the BifrostQL Photino desktop app against SQL Server, PostgreSQL, MySQL, or SQLite with a built-in GraphQL playground, encrypted vault, and CRUD editor."
---

BifrostQL ships a desktop database explorer app built on [Photino.NET](https://www.tryphotino.io/) — a lightweight native window that wraps a web view. Give it a connection string for SQL Server, PostgreSQL, MySQL, or SQLite to open a local GraphQL playground, schema browser, and table editor.

## Install

The desktop app is not published to NuGet or as a release download yet; build it from source with the .NET 11 SDK (pinned in `global.json`) and the .NET 10 runtime and pnpm 11:

```bash
./scripts/build-ui-spa.sh
dotnet build src/BifrostQL.UI/BifrostQL.UI.csproj
```

This produces `src/BifrostQL.UI/bin/Debug/net10.0/bifrostui` (`bifrostui.exe` on Windows). To launch it directly from a repository checkout without invoking the binary by path:

```bash
dotnet run --project src/BifrostQL.UI --
```

### Windows installer

To produce a Windows installer instead, run the Velopack build script (works from Linux/WSL2; needs the .NET 11 SDK, pnpm, and the `vpk` CLI — `dotnet tool install -g vpk`, matching the Velopack version referenced in `src/BifrostQL.UI/BifrostQL.UI.csproj`):

```bash
./scripts/build-windows-installer.sh
```

The output is `dist/installer/BifrostUI-win-Setup.exe`. It installs per-user to `%LocalAppData%\BifrostUI` with Desktop and Start Menu shortcuts; pass `--silent` for an unattended install.

## Usage

Pass a connection string directly:

```bash
bifrostui "Server=localhost;Database=mydb;User Id=sa;Password=xxx"
```

The window opens on that database, with its name in the header. Disconnect returns to the welcome screen, and that tab stays there on a reload.

Or launch without one and connect through the UI:

```bash
bifrostui
```

### Options

| Flag | Short | Default | Description |
|------|-------|---------|-------------|
| `--port` | `-p` | `5000` | Port for the embedded server. When omitted and `5000` is in use, the host binds an OS-assigned free port instead; an explicit `--port` fails fast if taken. |
| `--expose` | — | `false` | Bind `0.0.0.0` to expose the server to the LAN instead of `127.0.0.1`, and disable the loopback `Host`-header check. |
| `--headless` | `-H` | `false` | Run in headless mode (server only, no desktop window). |
| `--vault` | `-V` | `~/.config/bifrost/vault.json.enc` | Path to the encrypted vault file. |
| `--enable-http-bridge` | — | `false` | Testing only. Expose the desktop bridge (`GET /_bridge`, `POST /_bridge/{kind}`) over loopback HTTP so desktop-only panes work headless. Refused with exit code `2` when combined with `--expose`. |

:::caution[`--expose` serves an unauthenticated server to the LAN]
The embedded server runs with authentication disabled (`BifrostQL:DisableAuth`). Passing `--expose` binds `0.0.0.0` and drops the loopback `Host`-header allow-list, making the GraphQL, connection, SSH, vault, saved-object, and blob endpoints reachable by any host on the LAN. CORS remains same-origin only, and `/api/sqlite/*`, `POST /api/databases` and `GET /api/databases/peer-users` still refuse non-loopback callers with `403`. Use `--expose` only on a trusted network.
:::

### Headless mode

Run BifrostQL as a standalone server without the desktop window:

```bash
bifrostui "Server=localhost;Database=mydb;..." --headless --port 8080
```

This gives you the same GraphQL endpoint and playground at `http://localhost:8080/graphql` and `http://localhost:8080/graphiql`, plus the connection management API — useful for remote servers or Docker containers.

## Credentials and vault

A connection string passed on the command line is bound directly in-process. The UI never sends a database password over HTTP: a remote server is connected by its vault entry name (`POST /api/vault/connect`), and remote database passwords stay in the native host inside an encrypted local vault (`~/.config/bifrost/vault.json.enc` by default, or the path passed to `--vault`).

The vault is encrypted with AES-256-GCM using a 32-byte random master key auto-generated at `master.key` in the same directory as the vault file (`chmod 600` on Linux and macOS; an owner-only Full Control ACL with inheritance disabled on Windows). Because the host reads `master.key` automatically, the vault unlocks without a separate passphrase prompt. Environment variables `BIFROST_SERVERS` (a JSON array of server objects) and `BIFROST_SERVER_<NAME>` (a raw connection string) also supply server entries and override matching names from the vault file.

The UI can create vault entries through the Photino native bridge, or you can manage them from the CLI:

```bash
bifrostui vault add prod --provider postgres --host db.example.com --database app --username appuser
bifrostui vault list
bifrostui vault remove prod
bifrostui vault export
```

Use `--password-stdin` for automation:

```bash
printf '%s\n' "$DB_PASSWORD" | bifrostui vault add prod --provider postgres --host db.example.com --database app --username appuser --password-stdin
```

Vault entries may include SSH tunnel settings and WordPress tags. Saved entries appear on the welcome screen without exposing passwords to the renderer.

### SQL Server certificate validation

Vault-backed SQL Server connections encrypt (`Encrypt=Mandatory`) **and validate the server's certificate**. A server presenting a self-signed or internally issued certificate that your machine does not trust will therefore fail to connect, with an error naming the setting below.

To connect anyway, waive validation for that one entry:

```bash
bifrostui vault add internal --provider sqlserver --host sql.internal --database app --username appuser --trust-server-certificate
```

In the desktop UI this is the "Trust Server Certificate" checkbox on the SQL Server connection form.

The waiver accepts **any** certificate the server presents, so the connection is encrypted but the server's identity is unverified — anyone able to sit on the network path can terminate the TLS session themselves and read the credentials and query traffic. Use it only on a network path you trust. Connecting with such an entry logs a warning naming the server.

It applies per entry and is off unless set, including for entries saved before the option existed. The waiver is ignored where it cannot mean anything: with `--ssl-mode disable` there is no certificate to trust, and `--ssl-mode strict` always validates the certificate, so the waiver is ignored there.

A connection string passed straight to `bifrostui` is used verbatim, so it carries whatever `TrustServerCertificate` you put in it and nothing is added on your behalf — see [TrustServerCertificate](/BifrostQL/reference/configuration/#trustservercertificate) for what accepting it costs.

### PostgreSQL peer authentication

The "peer auth" option on the PostgreSQL connection form lists databases by running `psql` as a chosen OS account. For the account the host itself runs as — the form's default — `psql` runs directly; `sudo -u` is used only for other accounts, and those must be named in the `BIFROST_UI_PSQL_PEER_USERS` environment variable (comma-separated) before `bifrostui` starts.

To list databases as a different account — for example `postgres` — name it in the allow-list and it appears as a choice in the form:

```bash
BIFROST_UI_PSQL_PEER_USERS=postgres bifrostui
```

The permitted accounts are read from the host (`GET /api/databases/peer-users`), so the form only offers accounts the gate accepts. A request for an account outside the list is refused before any process is started, and the refusal names the permitted accounts.

## What it does

The desktop app bundles a full BifrostQL server inside a native window:

| Capability | Details |
|---|---|
| Provider-aware connection flow | SQL Server, PostgreSQL, MySQL, and SQLite connection forms with per-provider validation (`GET /api/providers`, `POST /api/databases`). |
| Encrypted credential vault | Saved servers are listed through `GET /api/vault/servers`; connecting uses `POST /api/vault/connect` so credentials stay server-side. |
| SSH and WordPress helpers | Optional SSH tunnels and `wp-cli` WordPress credential discovery run host-side inside `POST /api/vault/connect`; HTTP exposes only `GET /api/ssh/status` and `POST /api/ssh/disconnect`. |
| GraphQL playground and editor | Built-in editor at `/graphiql` and the React table editor loaded from the app shell. |
| SQLite files | `POST /api/sqlite/test` and `POST /api/sqlite/connect` check, open, and bind a file (loopback callers only). The host builds the connection string from the path and opens it read-write; a missing file is an error unless **Create new database at this path** is ticked. A reloaded SQLite session re-binds its file the same way. |
| SQLite quickstarts | Create local demo databases through `POST /api/database/create-quickstart` and stream progress with Server-Sent Events. |
| Transport toggle | Header toggle switches the editor between HTTP and binary WebSocket (`/bifrost-ws`) transports. All editor GraphQL queries — schema, data grid, mutations, stats — route through the selected transport. |
| Health and diagnostics | `GET /api/health` reports server status and connection state, and whether the bound database is still the command-line one (`startupConnection`, with its `database` name; never the connection string); `GET /api/diagnostics` adds host, engine, and runtime versions. |

## Navigator panes

The editor shell switches between several panes, each driven by the live schema:

- **Data grid** — browse and edit any table. Responsive table-list and header that reflow on narrow windows, in-cell text selection (drag to copy without navigating into a row), and **locale-aware value formatting**: dates, relative times ("4 hours ago"), grouped numbers, and percentages render through native `Intl`, with the exact raw value always available on hover. Format per column with the `display-format` metadata key (`date`, `datetime`, `time`, `relative`, `number`, `percent`, `raw`).
- **Opt-in table stats** — the desktop app shows per-table row-count bars that scale with the column width. Stats are off by default in the embeddable editor (zero extra queries) and turned on in the desktop build.
- **[Visual Query Builder](/BifrostQL/concepts/visual-query-builder/)** — an Access-style designer: pick tables, let FK auto-join wire the relationships (composite-aware), set criteria and sort in a grid, preview the parameterized SQL, and run it over the in-process bridge — no SQL required.
- **Form builder** — an Access-style pane for laying out single-record data-entry forms: pick a table, choose control types per column, set labels, required/read-only flags, a 1–4 column grid layout, and see a live preview.
- **Many-to-many picker** — attach and detach junction-table links directly, with optional payload-column editing on the join row.
- **Raw SQL console** — arbitrary SQL (including DML/DDL) over the same in-process execution path the builder uses.

### Why these panes are desktop-only

The query builder, form builder, and SQL console run over the Photino bridge, in process, and never touch the HTTP/GraphQL surface. Inside the desktop app the only possible caller is the window the host itself opened, which is what lets them execute arbitrary SQL with no authentication of their own.

In headless mode there is no `window.external` to talk to, so those panes are unavailable in a browser unless you pass `--enable-http-bridge`, which exposes the same bridge handlers over loopback HTTP (`GET /_bridge` and `POST /_bridge/{kind}`).

`--enable-http-bridge` is for automated testing. Enabling it puts a surface that runs arbitrary SQL against the active connection onto a socket, removing the assumption the bridge's design rests on. It is off by default, is refused outright in combination with `--expose` (startup exits with code `2`: loopback binding is the bridge's only safeguard, and `--expose` removes it), and logs a warning at startup. Bridge POSTs additionally require `Content-Type: application/json` and the preflight-forcing `X-Bifrost-Bridge: 1` header, so no cross-origin `no-cors` request can reach a handler. Do not enable it on a host anyone else can reach.

## Theming the editor

The data editor ships as an embeddable React component (see [Embeddable Data Editor](/BifrostQL/guides/embedded-editor/)) and is themed through a **CSS custom-property contract** layered with `@layer` so host styles win without specificity fights. Override any of the `--ui-*` tokens — `--ui-background`, `--ui-foreground`, `--ui-primary`, `--ui-border`, `--ui-accent`, `--ui-destructive`, and their `-foreground` pairs — to re-skin every grid and form. The desktop app uses this contract to apply its Norse-industrial dark palette.

## About & diagnostics

An **About / diagnostics** panel (welcome-footer link and editor header button) reports the SPA, host, and engine versions side by side — flagging a mismatch that usually means a stale frontend build — plus the .NET runtime, OS, and current connection state. `/api/health` and `/api/diagnostics` expose the same data for scripts and monitoring.

## Architecture

The app runs an embedded ASP.NET Core server on localhost and opens a Photino native window pointed at it. The server hosts both the BifrostQL GraphQL endpoint and a React-based frontend.

```text
bifrostui
├── ASP.NET Core server (127.0.0.1:5000)
│   ├── /graphql                  — BifrostQL GraphQL endpoint
│   ├── /bifrost-ws               — Binary WebSocket endpoint
│   ├── /graphiql                 — GraphQL playground
│   ├── /_saved-objects           — Saved queries, forms, reports, and dashboards
│   ├── /_blob                    — Binary blob downloads
│   ├── /_bridge/*                — Loopback SQL bridge (only with --enable-http-bridge)
│   ├── /api/providers            — Available database providers
│   ├── /api/profiles             — Selectable API profiles for the active connection
│   ├── /api/databases            — List databases on a server
│   ├── /api/databases/peer-users — Permitted OS users for PostgreSQL peer auth
│   ├── /api/sqlite/*             — SQLite file test and bind (loopback only)
│   ├── /api/vault/*              — Server-side credential vault (list and connect)
│   ├── /api/ssh/*                — SSH tunnel status and disconnect
│   ├── /api/database/*           — SQLite quickstart creation stream
│   ├── /api/health               — Health check
│   └── /api/diagnostics          — Host, engine, and runtime versions
└── Photino native window
    └── Loads http://localhost:5000
```

Kestrel is configured with larger request header limits (128KB) to accommodate auth tokens.

## Quickstart database templates

`POST /api/database/create-quickstart` creates a populated SQLite database in the OS temp directory (`bifrost-<schema>-<yyyyMMdd-HHmmss>.db`), activates it as the current connection, and loads any bundled profile config.

Request body fields (JSON):

- `schema` (required) — one of the eight embedded schema names below.
- `dataSize` (optional, default `"sample"`) — `"sample"` or `"full"`.

Invalid values return `400 Bad Request` listing the accepted values.

| Schema | Highlights |
|--------|------------|
| `blog` | Authors, categories, posts, comments, and many-to-many `post_tags` |
| `classroom` | Instructors, courses, students, enrollments, assignments, and submissions |
| `crm` | Companies, contacts, deal stages, deals, activities, polymorphic notes, and invoices |
| `ecommerce` | Categories, customers, addresses, products, orders, order items, reviews, and search conversions |
| `membership-manager` | Club management built on the org model: households, members, plans, dues, and events |
| `org-model` | Multi-tenant foundation: tenants, roles, role permissions, users, memberships, invitations, and audit log |
| `project-tracker` | Workspaces, members, projects, sections, tasks, labels, and multi-assignee assignments |
| `sqlite-advanced` | IoT sensors, `STRICT` `sensor_readings` with a `GENERATED ALWAYS` column, `sensor_reading_stats` view, and `BLOB` attachments |

See [App Schemas](/BifrostQL/getting-started/app-schemas/) for full table lists, seed row counts, and PostgreSQL variants.

```bash
curl -N -X POST http://localhost:5000/api/database/create-quickstart \
  -H "Content-Type: application/json" \
  -d '{"schema":"blog","dataSize":"sample"}'
```

The response streams `text/event-stream` progress events with `stage`, `percent`, and `message` fields. On failure, an event includes `"error":true`; on success, the final `Complete!` event includes `connectionString` and `provider`:

```text
data: {"stage":"Creating database","percent":10,"message":"Creating SQLite database: bifrost-blog-20260415-120000.db"}
data: {"stage":"Loading schema","percent":20,"message":"Reading blog schema definition"}
data: {"stage":"Creating tables","percent":30,"message":"Executing DDL script"}
data: {"stage":"Schema created","percent":70,"message":"Created the blog schema"}
data: {"stage":"Loading seed data","percent":75,"message":"Loading sample dataset"}
data: {"stage":"Data loaded","percent":95,"message":"Loaded the sample dataset"}
data: {"stage":"Complete!","percent":100,"message":"Quickstart database created successfully","connectionString":"Data Source=/tmp/bifrost-blog-20260415-120000.db","provider":"sqlite"}
```

The legacy `/api/database/create` endpoint returns `410 Gone` because it accepted password-bearing connection strings over HTTP.

## Frontend assets

The desktop app serves static assets from `src/BifrostQL.UI/wwwroot`, but those files are generated Vite output and are not tracked in git. Change the React source under `src/BifrostQL.UI/frontend/src`, then rebuild with:

```bash
./scripts/build-ui-spa.sh
```

The script installs the workspace, builds the packages the SPA imports, then the SPA, and skips all of it when no input changed since its last build.

## Troubleshooting

- **Port already in use** — When `--port` is omitted and port `5000` is occupied, `bifrostui` falls back to an OS-assigned free port and prints `Port 5000 is in use; started on port <port> instead.` When `--port` is passed explicitly and that port is taken, startup exits with code `1`; stop the process using that port or choose another with `--port <number>`.
- **SQL Server TLS certificate rejected** — Vault-backed SQL Server connections use `Encrypt=Mandatory` and validate certificates. For a server with a self-signed or internally issued certificate on a trusted network, re-add the entry with `--trust-server-certificate` (or check **Trust Server Certificate** in the form). Against older SQL Servers whose TLS cipher suite OpenSSL 3 rejects, pass `--ssl-mode disable` to set `Encrypt=False`.
- **Stale SPA build or version mismatch** — Open **About** in the header or call `GET /api/diagnostics` to compare `hostVersion` and `serverVersion`. Force a clean frontend rebuild with `BIFROST_SPA_FORCE=1 ./scripts/build-ui-spa.sh` and rebuild `src/BifrostQL.UI/BifrostQL.UI.csproj`.
- **`--expose` with `--enable-http-bridge` exits with code 2** — The two flags are mutually exclusive because `--enable-http-bridge` exposes unauthenticated raw SQL execution and relies on loopback binding. Drop one of the flags.

## Related

- [App Schemas](/BifrostQL/getting-started/app-schemas/) — table lists, seed sizes, and bundled profiles for the quickstart databases.
- [Data Workbench](/BifrostQL/guides/workbench/) — saved queries, forms, reports, charts, pivots, and dashboards in the desktop navigator.
- [Visual Query Builder](/BifrostQL/concepts/visual-query-builder/) — how the designer builds and runs parameterized multi-table SQL over the bridge.
- [Embeddable Data Editor](/BifrostQL/guides/embedded-editor/) — embedding `@standardbeagle/edit-db` and customizing its `--ui-*` theme tokens.
- [Hosted SPA / API Mode](/BifrostQL/guides/hosted-spa/) — serving a Vite SPA and BifrostQL GraphQL API together in one ASP.NET Core host.
- [Configuration Reference](/BifrostQL/reference/configuration/) — connection string formats, metadata rules, and `TrustServerCertificate`.
