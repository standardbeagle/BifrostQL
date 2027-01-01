---
title: "BifrostQL Example Projects"
description: "Six BifrostQL example projects: a hosted GraphQL web app, HTML forms, a reference server, a React data editor package, a Vite host, and an LLM chat app."
---

The [BifrostQL repository](https://github.com/standardbeagle/BifrostQL) holds six example projects to try before wiring BifrostQL into your own database: five you run, and `examples/edit-db`, the source of the editor package that you build. Start with `samples/HostedSpa`, which needs no database setup or Node.js. If you'd rather build an API over your own SQL database from scratch, follow the [Quickstart](/BifrostQL/getting-started/) instead.

## Before you start

Clone the repository once; every example runs inside it:

```bash
git clone https://github.com/standardbeagle/BifrostQL
cd BifrostQL
```

All examples need the .NET 11 SDK (pinned by `global.json`) and the .NET 10 ASP.NET Core runtime. The three JavaScript examples (`edit-db`, `host-edit-db`, and `chat`) also need Node.js 22.12 or later, pnpm 11.1.1 (the version the repository pins), and one `pnpm install` at the repository root. `examples/chat` also needs the `sqlite3` CLI and an Anthropic API key in `ANTHROPIC_API_KEY`.

## Examples at a glance

| Example | Port | What it shows |
| --- | --- | --- |
| [`samples/HostedSpa`](#run-the-hosted-spa-first) | `5000` | Hosted GraphQL API and pre-built SPA over an auto-seeded SQLite database |
| [`examples/forms-sample`](#schema-driven-html-forms) | `5000` | Server-rendered HTML forms, list and detail views, and in-memory edits |
| [`src/BifrostQL.Host`](#reference-graphql-host) | `5077` (`7077` HTTPS) | Standalone ASP.NET Core GraphQL server for your own database |
| [`examples/edit-db`](#embeddable-react-data-editor) | None | Source for the `@standardbeagle/edit-db` React data editor package |
| [`examples/host-edit-db`](#minimal-vite-editor-host) | `5173` | Minimal Vite and React app mounting `<Editor />` against a BifrostQL server |
| [`examples/chat`](#llm-chat-with-connectors) | `5173` (`5077` host) | Vite and React chat app wired to BifrostQL's chat module and three connectors |

Samples on the same port can't run at the same time, so stop one before starting another.

## Run the hosted SPA first

`samples/HostedSpa` seeds `samples/HostedSpa/hostedspa-sample.db` (SQLite) on first launch and serves a pre-built Vite single-page application (SPA) beside `/graphql` on the same origin, so no cross-origin (CORS) setup is needed. Pass `--framework net10.0` here and on `src/BifrostQL.Host` because both target multiple .NET frameworks:

```bash
dotnet run --project samples/HostedSpa --framework net10.0
```

Open `http://localhost:5000` for the web app or `http://localhost:5000/playground` for GraphiQL (the browser query page). If startup fails, check that the .NET 11 SDK and .NET 10 runtime are installed and port `5000` is free.

Because the sample sets `policy-default: deny`, anonymous callers can read only `widgets`. Paste this query into `/playground` before signing in:

```graphql
{
  widgets(sort: [id_asc]) {
    total
    data { name color }
  }
}
```

It returns the three seeded widgets:

```json
{
  "data": {
    "widgets": {
      "total": 3,
      "data": [
        { "name": "Sprocket", "color": "red" },
        { "name": "Gear", "color": "blue" },
        { "name": "Cog", "color": "green" }
      ]
    }
  }
}
```

- **Before signing in:** `_dbSchema` (the query field that lists the tables you may see) returns `widgets` alone, and `/_app-metadata` returns `401`.
- **In the web app:** Sign in as `admin@riverside-tennis.example` / `ChangeMe!2024` to unlock the membership tables and `/workflows/membership/*` endpoints for check-in, payments, and renewals. The `password_hash` column stays hidden from GraphQL.

To sign in from a script, save the session cookie and send it to `/auth/session`:

```bash
curl -i -c cookies.txt http://localhost:5000/auth/login -H "Content-Type: application/json" -d '{"login":"admin@riverside-tennis.example","password":"ChangeMe!2024"}'
curl -b cookies.txt http://localhost:5000/auth/session
```

The first command returns `204` and saves the cookie to `cookies.txt`, and the second returns JSON with `"email":"admin@riverside-tennis.example"` and `"roles":["admin"]`. Sending `username` instead of `login` fails with `400`.

See the [Hosted SPA / API Mode guide](/BifrostQL/guides/hosted-spa/) for routing order and dev-proxy setup.

## Schema-driven HTML forms

`examples/forms-sample` renders BifrostQL's HTML forms over in-memory tables, with no database:

```bash
dotnet run --project examples/forms-sample/forms-sample.csproj
```

Open `http://localhost:5000` for the index, or go straight to a route:

| Route | What you see |
| --- | --- |
| `/demo/new/Products` | Product insert form: text, `Price` with min/max/step, textarea, checkbox, `Image` upload (`accept`), category dropdown, `Status` radios |
| `/demo/new/Customers` | Customer insert form: `email` and `tel` inputs with pattern validation, country select |
| `/demo/new/Orders` | Order insert form: Customer and Product dropdowns, status enum |
| `/demo/edit/Products/1` | Edit form pre-filled with Product #1 (`Wireless Mouse`) |
| `/demo/delete/Products/1` | Delete confirmation for Product #1 |
| `/demo/view/Products/1` | Read-only detail view for Product #1 |
| `/demo/list/Products` | Paginated, sortable, searchable list (also works for `Customers` and `Orders`) |
| `/demo/validation/Products` | Always the same sample errors on `Name` and `Price`, whatever you submit |

Submitting a form checks the antiforgery token, validates input, updates the in-memory rows, and redirects to the list; rows reset on restart. `/bifrost-forms-enhance.js` adds delete confirmation and image preview, and `/bifrost-forms.css` provides default styling.

## Reference GraphQL host

`src/BifrostQL.Host` is a standalone ASP.NET Core GraphQL server with SQL Server, PostgreSQL, MySQL, and SQLite registered. Pass your connection string in `ConnectionStrings__bifrost`. The command below assumes the SQL Server `shop` database already exists (the [Quickstart](/BifrostQL/getting-started/) creates it), with `xxx` standing for your own password; see [Connect a Database](/BifrostQL/getting-started/connect-a-database/) for other engines:

```bash
ConnectionStrings__bifrost="Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True" \
  dotnet run --project src/BifrostQL.Host --framework net10.0
```

`dotnet run` starts it in the `Development` environment on `https://localhost:7077` and `http://localhost:5077` with wildcard CORS (`*`). Open `http://localhost:5077/edit` for GraphiQL or `POST` to `http://localhost:5077/graphql`. On `shop`, this query returns two orders with their customers:

```graphql
{
  orders(limit: 2) {
    data { id customers { name } }
  }
}
```

```json
{
  "data": {
    "orders": {
      "data": [
        { "id": 1, "customers": { "name": "Ada Park" } },
        { "id": 2, "customers": { "name": "Ben Ortiz" } }
      ]
    }
  }
}
```

## Embeddable React data editor

Run `pnpm install` from [Before you start](#before-you-start) first, then build [`@standardbeagle/edit-db`](https://www.npmjs.com/package/@standardbeagle/edit-db) from its source in `examples/edit-db`:

```bash
pnpm --sort --filter "@standardbeagle/edit-db..." build
```

It requires React `^18.2.0` or `^19.0.0` and `@tanstack/react-query` `^5.0.0` as peer dependencies. See the [Embeddable Data Editor guide](/BifrostQL/guides/embedded-editor/) for installation, props, and theming.

## Minimal Vite editor host

This sample needs `pnpm install` from [Before you start](#before-you-start). `examples/host-edit-db` is a minimal Vite and React app that mounts `<Editor />` against a local BifrostQL server.

Start a server that allows CORS from Vite, such as `src/BifrostQL.Host`. The app calls `http://localhost:5077/graphql` (the address of `src/BifrostQL.Host`); change `uri` in `examples/host-edit-db/src/App.tsx` only for another server. Build the workspace editor and start Vite:

```bash
pnpm --sort --filter "host-edit-db^..." build
pnpm --dir examples/host-edit-db dev
```

Open `http://localhost:5173` to see the `Host Edit DB` heading with the editor below it. If no tables load, check that the server is running at `http://localhost:5077/graphql` and allows CORS from `http://localhost:5173`.

## LLM chat with connectors

This sample needs `pnpm install` from [Before you start](#before-you-start), plus `sqlite3` and `ANTHROPIC_API_KEY`. `examples/chat` is a Vite and React chat app over BifrostQL's chat module that wires three connectors to SQLite tables: `explore` on `orders` and `blog_posts`, `media` on `products`, and `plan` on `publish_schedule` (inserts and updates waiting for your approval).

1. Seed SQLite into `src/BifrostQL.Host/` (the host resolves `chat-demo.db` relative to its project directory):

   ```bash
   sqlite3 src/BifrostQL.Host/chat-demo.db < examples/chat/sample/chat-demo.sql
   ```

   That populates `orders` (6 rows), `products` (3 rows), `blog_posts` (3 rows), and `publish_schedule`.

2. Start `src/BifrostQL.Host` in the `ChatDemo` environment (`appsettings.ChatDemo.json`). `ANTHROPIC_API_KEY` must be set in this terminal. `--no-launch-profile` keeps `launchSettings.json` from setting the environment back to `Development`. It also drops the default address, so `ASPNETCORE_URLS` sets it:

   ```bash
   ASPNETCORE_ENVIRONMENT=ChatDemo ASPNETCORE_URLS=http://localhost:5077 \
     dotnet run --project src/BifrostQL.Host --framework net10.0 --no-launch-profile
   ```

   The host listens on `http://localhost:5077`, opens `chat-demo.db`, enables the chat endpoints, and logs:

   > `BifrostQL:DevIdentity is set: every request runs as 'demo-user'. Demo/development use only.`

   Keep `ChatDemo` local because that dev identity bypasses authentication. Without an Anthropic API key, startup stops with:

   > `The Anthropic chat completion service has no ApiKey. Set 'BifrostQL:Chat:ApiKey' in configuration or the ANTHROPIC_API_KEY environment variable.`

3. In a second terminal, build the workspace chat client and start Vite:

   ```bash
   pnpm --sort --filter "bifrostql-chat-example^..." build
   pnpm --dir examples/chat dev
   ```

   Open `http://localhost:5173`. Vite proxies `/graphql` to `http://localhost:5077` (set `BIFROST_URL` to override).

See [LLM Chat Endpoints](/BifrostQL/guides/llm-chat/), [Chat over Your Tables](/BifrostQL/concepts/chat/), and [Chat Connectors](/BifrostQL/guides/chat-connectors/) for the server contract and metadata keys.

## Related

- [Connect a Database](/BifrostQL/getting-started/connect-a-database/): dialect packages and connection factories when you wire up SQL Server, PostgreSQL, MySQL, or SQLite.
- [Configuration Reference](/BifrostQL/reference/configuration/): connection strings, auth settings, and metadata keys for your own host.
- [Case Studies](/BifrostQL/case-studies/): larger worked examples once you've tried the local samples.
