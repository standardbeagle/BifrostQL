---
title: "BifrostQL Example Projects You Can Run"
description: "Clone the BifrostQL repo and run example projects: HTML forms, React data editor, Vite host, LLM chat SPA, and ASP.NET GraphQL servers."
---

The [BifrostQL repository](https://github.com/standardbeagle/BifrostQL) ships runnable examples under `examples/`, `samples/`, and `src/BifrostQL.Host`. Clone the repo to run them locally:

```bash
git clone https://github.com/standardbeagle/BifrostQL
cd BifrostQL
```

## Prerequisites

- **.NET 11 SDK** (pinned in `global.json`), plus the .NET 10 runtime for the `net10.0`-only apps. `examples/forms-sample` targets `net9.0`, so it also needs the .NET 9 runtime. `samples/HostedSpa` and `src/BifrostQL.Host` target `net9.0`, `net10.0`, and `net11.0`, so `dotnet run` needs `--framework`.
- **Node.js 22.12 or later and pnpm 11** (`packageManager: pnpm@11.1.1`) for the JavaScript and TypeScript examples. Run `pnpm install` once at the repo root to install the workspace.
- **`sqlite3` CLI and an Anthropic API key** (`ANTHROPIC_API_KEY`) if you run `examples/chat`.

## Examples at a glance

| Example | What it shows | Needs a database | Start command |
| --- | --- | --- | --- |
| `examples/forms-sample` | Server-rendered HTML forms, list views, detail views, validation | No (in-memory) | `dotnet run --project examples/forms-sample/forms-sample.csproj` |
| `examples/edit-db` | Source for `@standardbeagle/edit-db` React data editor package | Via host API | `pnpm --sort --filter "@standardbeagle/edit-db..." build` |
| `examples/host-edit-db` | Minimal Vite + React app hosting `<Editor />` | Yes (running BifrostQL server) | `pnpm --sort --filter "host-edit-db^..." build && pnpm --dir examples/host-edit-db dev` |
| `examples/chat` | Streaming LLM chat SPA with explore, media, and plan connectors | Local SQLite (`chat-demo.db`) | `pnpm --sort --filter "bifrostql-chat-example^..." build && pnpm --dir examples/chat dev` |
| `samples/HostedSpa` | ASP.NET Core host serving a pre-built Vite SPA and `/graphql` together | No (auto-seeded SQLite) | `dotnet run --project samples/HostedSpa --framework net10.0` |
| `src/BifrostQL.Host` | Reference ASP.NET Core GraphQL server with all four SQL dialects | Yes (configured connection string) | `dotnet run --project src/BifrostQL.Host --framework net10.0` |

## Schema-driven HTML forms (`examples/forms-sample`)

An ASP.NET Core app that renders BifrostQL's HTML forms over in-memory data, with no database required:

```bash
dotnet run --project examples/forms-sample/forms-sample.csproj
```

Open `http://localhost:5000` to see the index page, or open a route directly:

| Route | What you see |
| --- | --- |
| `/demo/insert/Products` | Insert form with text, number (`Price` min/max/step), textarea, checkbox, file upload (`Image` with `accept`), category FK dropdown, and `Status` enum radios |
| `/demo/insert/Customers` | Metadata-driven `email` and `tel` inputs (with pattern validation) and a country select |
| `/demo/insert/Orders` | Foreign-key dropdowns for Customers and Products plus an order status enum |
| `/demo/update/Products/1` | Update form pre-populated with Product #1 (`Wireless Mouse`) |
| `/demo/delete/Products/1` | Delete confirmation form for Product #1 |
| `/demo/view/Products/1` | Read-only detail view rendered as a definition list with formatted values |
| `/demo/list/Products` | Paginated list view with sortable headers and a search form (also works for `Customers` and `Orders`) |
| `/demo/validation/Products` | Validation error messages with ARIA attributes on invalid `Name` and `Price` inputs |

The app loads `wwwroot/bifrost-forms-enhance.js` for progressive enhancement (client-side validation, delete confirmation, and image file preview) and `wwwroot/bifrost-forms.css` for default styling via `--bf-*` CSS custom properties.

The included `schema.sql` creates the equivalent SQL Server schema if you want to run the same shape against a live BifrostQL connection.

## Embeddable React data editor (`examples/edit-db`)

The source of [`@standardbeagle/edit-db`](https://www.npmjs.com/package/@standardbeagle/edit-db), the React data editor used throughout the [case studies](/BifrostQL/case-studies/). Browse it to see how the schema-driven forms, data table, and mutation hooks are built; consume it from npm in your own app:

```bash
npm install @standardbeagle/edit-db @tanstack/react-query
```

Or with pnpm:

```bash
pnpm add @standardbeagle/edit-db @tanstack/react-query
```

`@standardbeagle/edit-db` requires React 18 (18.2 or newer) or 19 and declares `@tanstack/react-query` `^5.0.0` as a peer dependency.

See the [Embeddable Data Editor guide](/BifrostQL/guides/embedded-editor/) for integration, props, and theming.

## Minimal Vite editor host (`examples/host-edit-db`)

A one-component Vite + React app that hosts `<Editor />` against a local BifrostQL endpoint. Use it as a starting template for an admin front end.

Before starting it, run a BifrostQL server that allows cross-origin requests from the Vite dev server (for example, `src/BifrostQL.Host` in the `Development` environment) and build the workspace editor package with its own workspace dependencies (`pnpm --sort --filter "host-edit-db^..." build`). Then update `<Editor uri="..." />` in `examples/host-edit-db/src/App.tsx`. It ships hardcoded to `https://localhost:7077/raw`; change it to your server's GraphQL endpoint (such as `https://localhost:7077/graphql` or `http://localhost:5077/graphql`).

```bash
pnpm install
pnpm --sort --filter "host-edit-db^..." build
pnpm --dir examples/host-edit-db dev
```

Open `http://localhost:5173`. Once connected, the page renders the `Host Edit DB` heading and the table navigator populated from your server's `_dbSchema` query.

## Streaming LLM chat with connectors (`examples/chat`)

A Vite + React SPA over BifrostQL's chat module that lists conversations over GraphQL, streams completions over server-sent events, and exercises all three chat connectors: `explore` (`orders`, `blog_posts`), `media` (`products`), and `plan` (`publish_schedule`, with approve/deny cards).

1. Seed the local SQLite database. Run this from the repo root; the file goes in the host's project directory, because that is where the host resolves the relative `chat-demo.db` path:

```bash
sqlite3 src/BifrostQL.Host/chat-demo.db < examples/chat/sample/chat-demo.sql
```

2. Start `src/BifrostQL.Host` with the committed `ChatDemo` profile (which uses `chat-demo.db`, enables `BifrostQL:Chat`, and stamps a dev-only identity). Pass `--no-launch-profile`: otherwise `launchSettings.json` resets the environment to `Development`. Without the launch profile the URL has to be set explicitly. Startup fails without an Anthropic API key:

```bash
export ANTHROPIC_API_KEY=sk-ant-...
ASPNETCORE_ENVIRONMENT=ChatDemo ASPNETCORE_URLS=http://localhost:5077 \
  dotnet run --project src/BifrostQL.Host --framework net10.0 --no-launch-profile
```

The host listens on `http://localhost:5077`.

3. Build the chat client it imports, then start the Vite dev server in a second terminal:

```bash
pnpm --sort --filter "bifrostql-chat-example^..." build
pnpm --dir examples/chat dev
```

Open `http://localhost:5173`. Vite proxies `/graphql` and `/_chat` to `http://localhost:5077` (set `BIFROST_URL` to override). Create a conversation and ask about pending orders or product images to verify streaming and connector responses.

See the [LLM Chat Endpoints guide](/BifrostQL/guides/llm-chat/), [Chat over Your Tables](/BifrostQL/concepts/chat/), and [Chat Connectors](/BifrostQL/guides/chat-connectors/) for the server contract and metadata keys.

## Hosted SPA and GraphQL API (`samples/HostedSpa`)

A single ASP.NET Core host that serves both a BifrostQL GraphQL API (`/graphql`) and a pre-built Vite SPA (`/`) from the same origin, with no CORS configuration. On first run it creates and seeds `hostedspa-sample.db` (SQLite) and wires local DB-backed auth, policy metadata (`policy-default: deny`), an app-metadata overlay (`/_app-metadata`), and sidecar workflows (`/workflows`).

```bash
dotnet run --project samples/HostedSpa --framework net10.0
```

Open the printed URL (`http://localhost:5000` by default) to load the SPA, or open `/playground` for GraphiQL. Anonymous callers can read `widgets`; sign in with the seeded sample admin (`admin@riverside-tennis.example` / `ChangeMe!2024`) to access the policy-protected membership tables.

See the [Hosted SPA / API Mode guide](/BifrostQL/guides/hosted-spa/) for the routing order and dev-proxy workflow.

## Reference ASP.NET GraphQL host (`src/BifrostQL.Host`)

A standalone ASP.NET Core server that registers all four SQL dialects (SQL Server, PostgreSQL, MySQL, and SQLite) and wires JWT/cookie auth plus opt-in HTTP/3, MCP over HTTP, and LLM chat endpoints.

Set `ConnectionStrings:bifrost` (and `BifrostQL:Provider` if you are not using SQL Server) in `src/BifrostQL.Host/appsettings.Development.json`, then run:

```bash
dotnet run --project src/BifrostQL.Host --framework net10.0
```

In `Development`, the host listens on `https://localhost:7077` and `http://localhost:5077` with CORS enabled. Open `http://localhost:5077/edit` for the GraphiQL playground or send POST requests to `http://localhost:5077/graphql`.

## Case studies

The [case studies](/BifrostQL/case-studies/) walk complete, simulated deployments — a web admin beside a legacy WPF app, a two-tier admin portal, and a multi-tenant SaaS back office — with full server configuration and client code.

## Related

- [Installation & Setup](/BifrostQL/getting-started/)
- [Connect a Database](/BifrostQL/getting-started/connect-a-database/)
- [Embeddable Data Editor](/BifrostQL/guides/embedded-editor/)
- [Hosted SPA / API Mode](/BifrostQL/guides/hosted-spa/)
- [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/)
- [Configuration Reference](/BifrostQL/reference/configuration/)
