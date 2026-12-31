---
title: "Embeddable React Database Editor (edit-db)"
description: "Embed @standardbeagle/edit-db in a React app for schema-driven tables, generated forms, custom auth fetchers, router sync, and CSS theming."
---

If your React app needs an admin area for browsing and editing SQL tables, `@standardbeagle/edit-db` embeds the same database editor used by the [BifrostQL desktop app](/BifrostQL/guides/desktop-app/) as one React component. It reads `_dbSchema` (BifrostQL's schema metadata field) at runtime to render data grids, edit forms, and foreign-key links without hand-built screens. Use it when you want a full table browser and editor; reach for [`@bifrostql/react` hooks](/BifrostQL/guides/react-hooks/) when you're building custom screens around individual queries and mutations.

These examples were tested against `@standardbeagle/edit-db` `0.4.1326`.

## Quick start

You need a running BifrostQL host exposing `/graphql` and `_dbSchema` (follow [Getting Started](/BifrostQL/getting-started/) to stand one up on the `shop` database) and a React app using `react` and `react-dom` (`^18.2.0 || ^19.0.0`). Install `@standardbeagle/edit-db` alongside `@tanstack/react-query` (`^5.0.0`). `@standardbeagle/edit-db` brings `@bifrostql/react` as a regular dependency; npm 7+ installs peer dependencies automatically, while pnpm and yarn users should install all three peers directly: `react`, `react-dom`, and `@tanstack/react-query`.

```bash
npm install @standardbeagle/edit-db @tanstack/react-query
```

During local development, proxy `/graphql` from your frontend dev server to the BifrostQL host so requests stay same-origin. In Vite, add this `server.proxy` block to your existing `vite.config.ts` (adjust the port if your host isn't on `5000`):

```ts
import { defineConfig } from 'vite';

export default defineConfig({
  // ...your existing plugins and options
  server: {
    proxy: {
      '/graphql': 'http://localhost:5000',
    },
  },
});
```

In production, either serve the SPA and API from the same origin with `UseBifrostSpa` (see [Hosted SPA / API Mode](/BifrostQL/guides/hosted-spa/)) or list your SPA's origin in `Cors:AllowedOrigins` on the host. When the API is on another origin, `uri` must be the API's full address (for example, `https://api.example.com/graphql`), and a custom `fetcher` needs that full address too.

`Editor` creates its own `QueryClient` (5-minute stale time, 1 retry) and renders its own `QueryClientProvider`, so you don't need to wrap it in one. Give the parent element an explicit height because the layout fills its container (`height: 100%`), and import `@standardbeagle/edit-db/style.css` once:

```tsx
import { Editor } from '@standardbeagle/edit-db';
import '@standardbeagle/edit-db/style.css';

export default function Admin() {
  return (
    <div style={{ height: '100vh' }}>
      <Editor uri="/graphql" />
    </div>
  );
}
```

Open the page hosting `<Editor />`. It sends one `_dbSchema` query, lists the `shop` tables (`Customers`, `Order Items`, `Orders`, and `Products`) in the left sidebar, and shows **Select a Table** with the table count until you pick one.

1. Click **Orders** to inspect the grid. The table loads five rows with `ID`, `Customer ID`, `Region`, `Status`, and `Order Items`, and `Customer ID` renders customer names (`Ada Park`, `Ben Ortiz`, `Chloe Webb`) as links.
2. Click **Products** to see `Trail tent` (`249.00`), `Camp stove` (`64.50`), and `Headlamp` (`32.00`).
3. Double-click **Headlamp**, type `Head lamp`, and press Enter. A staging bar appears with `1 unsaved row`, **Save all**, and **Discard**. If you leave the table before saving, the editor prompts `Discard unsaved changes?` with **Keep editing** and **Discard**.
4. Click **Save all** to write `Head lamp` back to the database.

If something fails on load or save:

- **Blank page with a render error:** Omitting both `uri` and `fetcher` throws at render time: ``Editor requires either a `fetcher` (GraphQLFetcher) or a `uri` prop to reach the GraphQL endpoint; neither was provided.`` Pass one of the two props.
- **`Database Connection Error` with `Failed to fetch` and a Retry button:** The initial `_dbSchema` request couldn't reach `/graphql`. Check that the BifrostQL host is running, that your dev proxy forwards `/graphql`, or (for cross-origin requests) that your SPA's origin is listed in `Cors:AllowedOrigins`.
- **Tables load, then saves fail across origins:** Every write sends an `Idempotency-Key` header (so retries don't duplicate writes) alongside `Content-Type` and any `Authorization` header. `BifrostQL.Host` and the project template allow every header for origins in `Cors:AllowedOrigins`, so they need no extra header config. If you wrote your own ASP.NET Core host with an explicit CORS header list, add `Idempotency-Key` to it.

## What the editor includes

- **Sorting and filtering:** Grids support column sorting, column filters, and header quick-search.
- **Paging:** Page sizes cover `Fit` and `10` through `1,000` rows per page, capped by a lower server `max-query-rows`.
- **Inline and bulk editing:** Users can edit cells inline, run bulk edit and delete, or click **Add** to open a generated form.
- **Generated forms and validation:** Each form picks an input control per column type and validates against BifrostQL's server metadata keys (`required`, `min`, `max`, `pattern`, `input-type`, `enum-values`, `enum-labels`, and `step` for numeric increments). For example, `min: 0` and `max: 1000` on `products.price` displays `Range: 0 to 1000` and blocks `-1` with `Price must be at least 0.`
- **Jump, copy, and export:** `Ctrl+G` (`Cmd+G` on macOS) opens **Go to record** by key. Users can also copy any cell or row as TSV, JSON, or SQL `INSERT`, or export a table to CSV or JSON (see [Grid Sort, Copy & Paging](/BifrostQL/guides/workbench/grid-power-features/)).
- **Foreign keys and join tables:** Single-column and composite foreign keys render as links with hover previews and stacked parent/child drill-down panels. Many-to-many relationships support attaching and detaching junction links, including junction tables with payload columns.
- **Value formatting:** Setting the `display-format` column metadata key to `date`, `datetime`, `time`, `relative`, `number`, `percent`, or `raw` controls how cell values format.

## Permissions, keyless tables, and server boundaries

On a table without a primary key, users can still browse and add rows, while row edit, inline cell edit, bulk edit, and delete controls stay disabled. (Every table in `shop` has a primary key, so this only comes up when your schema includes a keyless table.) The table displays `"No primary key: rows can be added here, but not edited or deleted, because nothing identifies one row."` If the database login also lacks permission to insert rows, the banner changes to `"No primary key, and your login can't add rows: this table is read-only here."`

The editor reads each table's `allowedActions` from `_dbSchema`, which reflects both your BifrostQL table policy and the database login's SQL grants. Add, row edit, inline edit, bulk edit, delete, and the edit dialog's **Save** button each follow their own action. A table with no allowed writes displays `"Read-only: your login can't change this table."` A table with partial writes shows a notice such as `"Limited: your login can't add or delete rows in this table."` Disabled **Add** and **Save** buttons stay focusable and carry the reason as their accessible description, such as `"Your login can't add rows to this table."` See [Logins with limited grants](/BifrostQL/guides/desktop-app/#logins-with-limited-grants) for how grants map to UI state.

The editor enforces no access control of its own. It renders whatever tables and columns `_dbSchema` returns and sends every read and write through `uri` or `fetcher`, while the BifrostQL server enforces table, row, and column policies. See [Authorization Policies](/BifrostQL/guides/authorization/).

## Custom fetcher and authentication

When your BifrostQL host requires bearer tokens or a custom transport, pass `fetcher` instead of `uri`. The prop takes a `GraphQLFetcher` object with a `query(query, variables, options)` method rather than a bare function.

Inside `query`, pass `options?.signal` to `fetch` so canceled queries abort cleanly, and spread `...options?.headers` into your request headers so writes keep their `Idempotency-Key`. Check `res.status === 401` and `!res.ok` before calling `res.json()`, throw `GraphQLRequestError` when `body.errors` isn't empty, and throw if the response has neither `data` nor `errors` before returning `body.data`. For comparison, the built-in `HttpGraphQLFetcher` used by `uri` does the same checks, throws `BifrostAuthError` on `401`, and formats HTTP failures as `BifrostQL request failed: HTTP <status> <text>`.

Define the fetcher outside your component or wrap it in `useMemo` so `<Editor />` gets a stable object reference across renders:

```tsx
import { useMemo } from 'react';
import {
  Editor,
  GraphQLRequestError,
  type GraphQLFetcher,
} from '@standardbeagle/edit-db';

function createAuthFetcher(getToken: () => string): GraphQLFetcher {
  return {
    async query(query, variables, options) {
      const res = await fetch('/graphql', {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          ...options?.headers,
          Authorization: `Bearer ${getToken()}`,
        },
        body: JSON.stringify({ query, variables }),
        signal: options?.signal,
      });

      if (res.status === 401) {
        // Refresh an expired token and retry once, or redirect to your sign-in route
        throw new Error(`GraphQL request failed: ${res.status} ${res.statusText}`);
      }

      if (!res.ok) {
        throw new Error(`GraphQL request failed: ${res.status} ${res.statusText}`);
      }

      const body = await res.json();
      if (body?.errors?.length) {
        throw new GraphQLRequestError(body.errors, body.data);
      }

      if (body?.data === undefined) {
        throw new Error('GraphQL response contained neither data nor errors.');
      }

      return body.data;
    },
  };
}

export default function Admin({ getToken }: { getToken: () => string }) {
  const fetcher = useMemo(() => createAuthFetcher(getToken), [getToken]);
  return (
    <div style={{ height: '100vh' }}>
      <Editor fetcher={fetcher} />
    </div>
  );
}
```

If the server returns `401` on the initial `_dbSchema` request, the editor shows `Database Connection Error` with `BifrostQL request failed: HTTP 401 Unauthorized` (when using `uri`) or `GraphQL request failed: 401 Unauthorized` (with the fetcher above). Handle token refresh or sign-in redirection inside the `res.status === 401` branch before `res.json()` runs.

## Router integration

Pick the router integration that matches your app:

- **React Router, Next.js, or TanStack Router:** Wrap `<Editor />` in that router's `@standardbeagle/virtual-router` connector. The editor detects the wrapping provider and keeps browser Back and Forward working without `uiPath`, `onLocate`, or a remounting `key`.
- **Any other router:** Sync paths manually with `uiPath`, `onLocate`, and `key` (see [Manual router sync](#manual-router-sync)).

`@standardbeagle/virtual-router` ships three connector import paths:

- **React Router** imports from `@standardbeagle/virtual-router/connectors/react-router`.
- **Next.js** imports from `@standardbeagle/virtual-router/connectors/nextjs`.
- **TanStack Router** imports from `@standardbeagle/virtual-router/connectors/tanstack`.

Your code imports `@standardbeagle/virtual-router` directly, so list it in your own `package.json`:

```bash
npm install @standardbeagle/virtual-router
```

In React Router, route `/admin/*` to the component that renders `<Editor />`:

```tsx
<Route path="/admin/*" element={<AdminRoute />} />
```

Pass the same `/admin` prefix as `basePath` on `ReactRouterConnector`:

```tsx
import { ReactRouterConnector } from '@standardbeagle/virtual-router/connectors/react-router';
import { Editor } from '@standardbeagle/edit-db';

export default function AdminRoute() {
  return (
    <div style={{ height: '100vh' }}>
      <ReactRouterConnector basePath="/admin">
        <Editor uri="/graphql" />
      </ReactRouterConnector>
    </div>
  );
}
```

### Manual router sync

Use manual sync only when your router has no `@standardbeagle/virtual-router` connector. Without a wrapping provider, `<Editor />` keeps its route in an internal React reducer seeded once on mount from `uiPath` (default `'/'`) and doesn't read `window.location` or `popstate`. Internal routes always start at `'/'` (for example, `'/'`, `'/orders'`, and `'/products/edit/1'`).

Before copying this setup, know what `key={location.pathname}` costs:

- Every path change, including table clicks inside the editor, remounts `<Editor />`, re-reading `_dbSchema` and dropping any staged inline edits.
- A history entry that changes only the query string (such as a `cf` column filter) isn't restored because `location.search` isn't part of `key`.
- Browser Back remounts the editor before a host prompt can run, so `onUnsavedChange` only lets you warn before your own app navigation or page unload.

You still need `key` on `<Editor />` because `onLocate` fires again whenever the callback's identity changes. When a router's `navigate` function changes identity on every navigation, leaving `key` off causes the editor to re-report its previous path and undo browser Back.

To mount `<Editor />` under a prefix such as `/admin/*`:

1. Route `/admin/*` in your host router to the component that renders `<Editor />`.
2. Strip `/admin` from the URL before passing `uiPath`, so `/admin/orders` becomes `uiPath="/orders"` and `/admin` becomes `uiPath="/"`.
3. Prepend `/admin` inside `onLocate` before calling your router's navigate function.
4. Key `<Editor />` on the current pathname.

The snippet below uses React Router only as a concrete example of a host router; swap `useLocation` and `useNavigate` for your own router's hooks:

```tsx
import { useCallback } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import { Editor } from '@standardbeagle/edit-db';

const BASE = '/admin';

export default function AdminRoute() {
  const location = useLocation();
  const navigate = useNavigate();

  const initialPath = location.pathname.startsWith(BASE)
    ? (location.pathname.slice(BASE.length) || '/') + location.search
    : '/';

  const handleLocate = useCallback(
    (editorPath: string) => {
      const target = editorPath === '/' ? BASE : `${BASE}${editorPath}`;
      if (target !== `${window.location.pathname}${window.location.search}`) {
        navigate(target);
      }
    },
    [navigate],
  );

  return (
    <div style={{ height: '100vh' }}>
      <Editor
        key={location.pathname}
        uri="/graphql"
        uiPath={initialPath}
        onLocate={handleLocate}
      />
    </div>
  );
}
```

If `uiPath` still includes the `/admin` prefix, it matches `/:table` and opens on **Table not found** with `There is no table named "admin" in this database.` Strip the host prefix so `uiPath` starts at `'/'` or `'/<tableName>'`.

## Theming with the `--ui-*` contract

The editor's styles read `--ui-*` CSS custom properties from the `editdb-theme` cascade layer. Import your stylesheet after `@standardbeagle/edit-db/style.css`: the editor's stylesheet declares its own layers with `editdb-theme` last (`@layer base, theme, utilities, editdb-theme;`), so an `app-theme` layer in your stylesheet comes after `editdb-theme` and wins regardless of selector specificity, but only if your app names `app-theme` for the first time after the editor's stylesheet is imported. Because layer order beats selector specificity, any token you override on `:root` inside `app-theme` also overrides the editor's built-in `.dark` defaults unless you set it on `.dark` inside `app-theme` too.

```css
/* Import after '@standardbeagle/edit-db/style.css' */
@layer app-theme {
  :root {
    --ui-primary: #2563eb;
    --ui-primary-foreground: #ffffff;
  }
}
```

That rule changes only the primary accent to `#2563eb` with `#ffffff` text (5.2:1 contrast) and leaves every other light token at its default.

`--ui-primary-fill` and `--ui-destructive-fill` paint filled buttons, checkboxes, and toggles that carry `--ui-*-foreground` text, and they default to `--ui-primary` and `--ui-destructive`. If your brand color is too light for `#ffffff` text (`#3b82f6` gives 3.7:1, below the 4.5:1 WCAG AA requires), keep it on `--ui-primary` for links, rings, and accents, and put a darker shade on the fill, such as `--ui-primary-fill: #2563eb` (5.2:1).

### Dark mode

The stylesheet includes built-in dark defaults scoped to `.dark` inside `editdb-theme`. Add `class="dark"` to `<html>` rather than a wrapper element around `<Editor />`, because dialogs, menus, and popovers render in a React portal under `<body>` and wouldn't inherit a class on a descendant container.

Because the editor paints no root background of its own, an app that doesn't already paint its own page background and text color needs these two lines on `body` so light text doesn't sit on a white page:

```css
body {
  background: var(--ui-background);
  color: var(--ui-foreground);
}
```

To customize dark colors or pair dark values with any `:root` overrides in `app-theme`, add a `.dark` block to `app-theme`:

```css
@layer app-theme {
  .dark {
    --ui-primary: #3b82f6;
    --ui-primary-fill: #2563eb;
    --ui-primary-foreground: #ffffff;
  }
}
```

If you also replace `--ui-background` or `--ui-foreground` for a custom dark surface, override the other surface groups (`--ui-card`, `--ui-popover`, `--ui-secondary`, `--ui-muted`, and their `-foreground` pairs) together so dialogs and panels don't stay on the default dark palette.

### Token reference

| Group | Tokens |
|-------|--------|
| Surface | `--ui-background`, `--ui-foreground` |
| Card | `--ui-card`, `--ui-card-foreground` |
| Popover | `--ui-popover`, `--ui-popover-foreground` |
| Primary | `--ui-primary`, `--ui-primary-foreground`, `--ui-primary-fill` |
| Secondary | `--ui-secondary`, `--ui-secondary-foreground` |
| Muted | `--ui-muted`, `--ui-muted-foreground` |
| Accent | `--ui-accent`, `--ui-accent-foreground` |
| Destructive | `--ui-destructive`, `--ui-destructive-foreground`, `--ui-destructive-fill` |
| Controls | `--ui-border`, `--ui-input`, `--ui-ring` |

## Props reference

Pass either `uri` or `fetcher`; if you pass both, `fetcher` wins. Every other prop is optional.

| Prop | Type | Default | Purpose |
|------|------|---------|---------|
| `uri` | `string` | - | The built-in `HttpGraphQLFetcher` sends GraphQL requests to this URL. |
| `fetcher` | `GraphQLFetcher` | - | Your custom `GraphQLFetcher` handles requests when you need auth headers or a custom transport. |
| `uiPath` | `string` | `'/'` | This initial internal route seeds the editor on mount (such as `'/'` or `'/orders'`) when no connector wraps it; it isn't a base-path prefix (see [Router integration](#router-integration)). |
| `onLocate` | `(location: string) => void` | - | This callback receives the internal path (`'/'`, `'/orders'`, `'/products/edit/1'`) on mount, on internal navigation, and whenever the callback identity changes. |
| `showStats` | `boolean` | `false` | When `true`, the sidebar displays per-table column, row, and foreign-key counts by sending one `GetTableRowCounts` request with a count per table. |
| `tables` | `string[]` | All server tables | The sidebar shows only these tables, matched case-insensitively by GraphQL or database name. Omitted tables can still appear as child-count columns and are still queried, so enforce real access control in [Authorization Policies](/BifrostQL/guides/authorization/). |
| `defaultColumns` | `Record<string, string[]>` | All columns | Each listed table opens showing only these columns in the given order (for example, `{ orders: ['status', 'id'] }` shows `Status` then `ID`); users can turn other columns back on from the column picker. |
| `trailingColumns` | `string[]` | - | Every grid pins these columns to the right end in the given order, which works well for audit timestamps. |
| `defaultSort` | `Record<string, { column: string; desc?: boolean }>` | - | Each table opens sorted by its configured column, with `"*"` acting as the fallback for unlisted tables; missing columns are ignored without error. |
| `defaultSearchColumns` | `Record<string, string>` | First searchable column | Header quick-search starts on this column per table (for example, `{ orders: 'status' }` starts on `Status`). |
| `tableActions` | `TableAction[]` | - | Each table's sidebar kebab menu appends these host items after **Download CSV** and **Download JSON**. |
| `saveFile` | `(file: { filename: string; content: string; mime: string }) => Promise<void>` | Browser download | CSV and JSON exports call this handler instead of triggering a browser download, letting you open a native save dialog. |
| `onUnsavedChange` | `(dirty: boolean) => void` | - | This callback fires with `true` when any grid holds staged inline edits and `false` once they're saved, discarded, or unmounted; use it to warn before host navigation or page unload (see [Manual router sync](#manual-router-sync) for the Back-button limit). |
| `sqlDialect` | `'sqlserver' \| 'postgres' \| 'mysql' \| 'sqlite'` | Standard SQL quoting | **Copy as SQL INSERT** quotes identifiers and values for this database engine (see [Grid Sort, Copy & Paging](/BifrostQL/guides/workbench/grid-power-features/#copy-a-cell-or-a-row)). |
| `skipLink` | `boolean` | `true` | When `true`, the editor renders a `"Skip to table data"` link at the top for keyboard users; set it to `false` to hide it. |

Each item in `tableActions` follows the `TableAction` shape:

```ts
interface TableAction {
  id: string;
  label: string;
  icon?: ComponentType<{ className?: string }>;
  enabled?: (table: Table) => boolean;
  onSelect: (table: Table) => void | Promise<void>;
}
```

## Other package exports

Besides `Editor`, `@standardbeagle/edit-db` exports lower-level building blocks used by the desktop shell:

| Export | Purpose |
|--------|---------|
| `HttpGraphQLFetcher`, `GraphQLRequestError`, `type GraphQLFetcher` | `Editor` uses this HTTP fetcher, GraphQL error class, and interface under the hood; import them when writing a custom `fetcher`. |
| `useTableMutation`, `type UseTableMutationResult` | This hook runs insert and update mutations bound to a schema table. |
| `FormRunner`, `FormRunnerView`, `FormRunnerHost`, `parseFormDefinition`, `visibleFields` | Saved form definitions parse and render at runtime through these components and helpers. |
| `createSavedObjectsClient`, `parseSavedObject`, `SavedObjectConflictError`, `SAVED_OBJECTS_PATH` | A typed client and error class talk to BifrostQL's `/_saved-objects` store. |
| `buildCsv`, `buildJson`, `exportAllRows`, `downloadTextFile`, `filenameFor`, `mimeFor` | Export helpers serialize rows to CSV or JSON and trigger downloads. |
| `serializeColumnFilters`, `deserializeColumnFilters` | Filter codecs encode and decode grid column filters for the `cf` URL query parameter. |
| `type TableAction`, `type Table`, `type Column` | TypeScript types describe host-contributed table menu actions and introspected schema tables and columns. |

## Related

- [Getting Started](/BifrostQL/getting-started/): stand up a BifrostQL host on the `shop` database.
- [Desktop Database Explorer App](/BifrostQL/guides/desktop-app/): run the standalone desktop navigator built on the same editor, including login grant behavior.
- [Hosted SPA / API Mode](/BifrostQL/guides/hosted-spa/): serve your React SPA and `/graphql` from one ASP.NET Core host with `UseBifrostSpa`.
- [React Hooks & Components](/BifrostQL/guides/react-hooks/): build custom screens on `@bifrostql/react` primitives instead of a full admin UI.
- [Authentication](/BifrostQL/guides/authentication/): configure JWT bearer tokens, local sign-in, or OIDC on the BifrostQL host.
- [Authorization Policies](/BifrostQL/guides/authorization/): enforce table, row, and column access rules on the server.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): look up validation, display formatting, and policy keys read by the editor.
- [`_dbSchema` Reference](/BifrostQL/reference/db-schema/): inspect the exact schema payload the editor fetches at startup.
