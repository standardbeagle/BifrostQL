---
title: "Embeddable React Database Editor (edit-db)"
description: "Embed @standardbeagle/edit-db in a React app for schema-driven CRUD tables, generated forms, custom GraphQL fetchers, and CSS-variable theming."
---

The same navigator used by the [BifrostQL desktop app](/BifrostQL/guides/desktop-app/) ships as a standalone React component, `@standardbeagle/edit-db`. Given a BifrostQL GraphQL endpoint, it introspects `_dbSchema` at runtime and renders a data grid, edit forms with schema-derived validation, and foreign-key navigation for the tables the server exposes.

## Install

Requirements:

- React 18 or 19 (`^18.2.0 || ^19.0.0`) and `@tanstack/react-query` (`^5.0.0` peer dependency).
- A reachable BifrostQL GraphQL endpoint exposing `_dbSchema` (same origin, or configured with CORS for cross-origin requests).

```bash
npm install @standardbeagle/edit-db @tanstack/react-query
```

`Editor` creates its own `QueryClient` and renders its own `QueryClientProvider`, so you do not need to wrap it in one. Give the parent element an explicit height because the editor layout fills its container (`height: 100%`):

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

Open the page hosting `<Editor />`. The component queries `_dbSchema`, lists the available tables in the left sidebar, and displays the **Select a Table** panel with the table count until you pick a table.

## Features

- Forms pick a control per column type and run client-side validation matching BifrostQL's server rules: required, `minlength`, `maxlength`, `min`, `max`, `pattern`, `pattern-message`, `input-type`, and `enum-values` / `enum-labels`. `step` sets the increment of number inputs.
- Data grids support server-driven sorting (single-click and multi-column from the header), filtering, pagination up to 1,000 rows per page with Go to page, inline cell editing, bulk edit and delete, copying a cell or a row (TSV, JSON, SQL INSERT), Go to record by key (Ctrl+G), and CSV/JSON export on top of TanStack Table. See [Grid Sort, Copy & Paging](/BifrostQL/guides/workbench/grid-power-features/).
- Single-column and composite foreign keys render as links with hover previews and stacked parent/child drill-down panels.
- Many-to-many relationships support attaching and detaching junction links, including junction tables with payload columns.
- Date, relative time, number, and percentage values format via `Intl` with the raw value in the hover tooltip. Set the `display-format` column metadata key to `date`, `datetime`, `time`, `relative`, `number`, `percent`, or `raw`.
- The layout uses Tailwind CSS and Radix UI primitives.

### Limits and server boundaries

- **Tables without a primary key:** When `_dbSchema` reports no primary keys (`isEditable: false`), rows remain browsable using synthetic row IDs, while Add, row edit, inline cell edit, bulk edit, and delete controls are disabled.
- **Limited grants:** The editor reads each table's `allowedActions` from `_dbSchema`. That list is the table policy, minus any write the server's database login holds no grant for. Add, row edit, inline edit, bulk edit, delete and the edit dialog's Save each follow their own action. A table with no write shows a *Read-only* notice, and one with some writes shows *Limited*. Disabled Add and Save stay focusable and carry the reason as their accessible description. See [Logins with limited grants](/BifrostQL/guides/desktop-app/#logins-with-limited-grants).
- **Authorization:** The editor enforces no access control of its own. It renders the tables and columns returned by `_dbSchema` and sends every read and write through the configured endpoint or `fetcher`. Table, row, and column policies are enforced by the BifrostQL server.

## Props

Pass either `uri` or `fetcher`. Omitting both throws at render time:

> ``Editor requires either a `fetcher` (GraphQLFetcher) or a `uri` prop to reach the GraphQL endpoint; neither was provided.``

If both are provided, `fetcher` takes precedence.

| Prop | Type | Required | Default | Purpose |
|------|------|----------|---------|---------|
| `uri` | `string` | One of `uri` or `fetcher` | — | GraphQL endpoint URL (uses `HttpGraphQLFetcher`). |
| `fetcher` | `GraphQLFetcher` | One of `uri` or `fetcher` | — | Custom `GraphQLFetcher` object for auth headers or custom transports. |
| `uiPath` | `string` | No | `'/'` | Initial internal editor route read on mount (e.g. `'/'` or `'/orders'`). Not a base-path prefix; see [Router integration](#router-integration). |
| `onLocate` | `(location: string) => void` | No | — | Callback fired with the internal editor path (`'/'`, `'/orders'`, `'/orders/edit/42'`) on mount and on every internal navigation. |
| `showStats` | `boolean` | No | `false` | Show per-table row-count bars and column/FK counts in the sidebar. Issues a row-count query per table when enabled. |
| `tables` | `string[]` | No | All server tables | Allow-list of tables to show, matched case-insensitively by GraphQL name or DB name. |
| `defaultColumns` | `Record<string, string[]>` | No | All columns | Columns visible by default (and in leading order) per table; all other columns start hidden until the user changes column visibility. |
| `trailingColumns` | `string[]` | No | — | Columns moved to the right end of every grid in the specified order (for example audit timestamps). |
| `defaultSort` | `Record<string, { column: string; desc?: boolean }>` | No | — | Initial grid sort per table. Key `"*"` applies to tables without a specific entry. Ignored if the column does not exist or cannot be ordered. |
| `defaultSearchColumns` | `Record<string, string>` | No | First searchable column | Initial column selected in the header quick-search per table. Ignored if the column is not string or numeric. |
| `tableActions` | `TableAction[]` | No | — | Extra menu items appended to each table's sidebar kebab menu after the built-in Download CSV/JSON actions. |
| `saveFile` | `(file: { filename: string; content: string; mime: string }) => Promise<void>` | No | Browser download | Custom file saver for grid and table CSV/JSON exports (for example a native save dialog). |
| `onUnsavedChange` | `(dirty: boolean) => void` | No | — | Called with `true` when any grid starts holding staged (unsaved) inline edits and `false` when they are saved, discarded or unmounted. Ask the user before you unmount or remount the editor while it last reported `true`; navigation inside the editor already asks. |
| `sqlDialect` | `'sqlserver' \| 'postgres' \| 'mysql' \| 'sqlite'` | No | Standard SQL quoting | The connected engine. A grid row's **Copy as SQL INSERT** quotes identifiers and values the way this engine reads them. See [Grid Sort, Copy & Paging](/BifrostQL/guides/workbench/grid-power-features/#copy-a-cell-or-a-row). |

`TableAction` has the shape `{ id: string; label: string; icon?: ComponentType<{ className?: string }>; enabled?: (table: Table) => boolean; onSelect: (table: Table) => void | Promise<void> }`.

## Custom fetcher and authentication

`fetcher` expects an object implementing `GraphQLFetcher` with a `query(query, variables, options)` method, not a bare function. The method must pass `options?.signal` for request cancellation, throw on non-2xx HTTP responses, throw `GraphQLRequestError` when `errors` is non-empty, and return `body.data` (matching `HttpGraphQLFetcher`).

Define the fetcher outside render or memoize it with `useMemo` so `Editor` does not re-create its provider value on every render:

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
          Authorization: `Bearer ${getToken()}`,
        },
        body: JSON.stringify({ query, variables }),
        signal: options?.signal,
      });

      if (!res.ok) {
        throw new Error(`GraphQL request failed: ${res.status} ${res.statusText}`);
      }

      const body = await res.json();
      if (body.errors?.length) {
        throw new GraphQLRequestError(body.errors, body.data);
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

## Router integration

`Editor` keeps its route in an internal React reducer seeded once on mount from `uiPath` (default `'/'`) and does not read `window.location` or `popstate`. Internal routes always start at `/` (`'/'`, `'/:table'`, `'/:table/edit'`, `'/:table/edit/:editId'`, `'/:table/:id'`).

To mount the editor under a host prefix such as `/admin/*`:

1. Route `/admin/*` in your host router to the component that renders `<Editor />`.
2. Strip `/admin` from the initial URL before passing `uiPath`, so `/admin/orders` becomes `uiPath="/orders"` and `/admin` becomes `uiPath="/"`.
3. Prepend `/admin` inside `onLocate` and memoize the callback with `useCallback`.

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
      <Editor uri="/graphql" uiPath={initialPath} onLocate={handleLocate} />
    </div>
  );
}
```

Because `uiPath` is read only when `Editor` mounts, driving the editor to a different route from outside (for example from browser Back/Forward or another pane in your shell) requires changing a `key` prop on `<Editor />` so it remounts with the new `uiPath`.

## Theming with the `--ui-*` contract

The editor's styles read `--ui-*` CSS custom properties defined inside the `editdb-theme` cascade layer. Declare your own layer after `editdb-theme` so your token values take precedence regardless of selector specificity:

```css
/* Your app stylesheet */
@layer editdb-theme, app-theme;

@layer app-theme {
  :root {
    --ui-background: #0b0f14;
    --ui-foreground: #e6edf3;
    --ui-primary: #4f9cf9;
    --ui-primary-foreground: #ffffff;
    --ui-border: #1f2933;
    --ui-accent: #1b2733;
    --ui-destructive: #f85149;
  }
}
```

Because `app-theme` is declared after `editdb-theme`, its token values override the editor's defaults. The full token set:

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

`--ui-primary-fill` and `--ui-destructive-fill` paint the filled buttons, checkboxes and toggles that carry `--ui-*-foreground` text. They default to `--ui-primary` and `--ui-destructive`. If your brand colour is too light for white text (`#3b82f6` gives 3.5:1, under the 4.5:1 WCAG AA needs), keep it as `--ui-primary` for links, rings and accents, and set a darker shade of the same hue as the fill, such as `--ui-primary-fill: #2563eb` (4.9:1).

### Dark mode

The stylesheet includes built-in dark defaults scoped to `.dark` inside `@layer editdb-theme` (using `@custom-variant dark (&:is(.dark *))`). Add `class="dark"` to `<html>` to switch to dark mode (dialogs, menus and popovers render in a portal under `<body>`, so a class on a container around `<Editor />` does not reach them), and override `.dark` in your own layer when you want custom dark tokens:

```css
@layer editdb-theme, app-theme;

@layer app-theme {
  .dark {
    --ui-background: #0b0f14;
    --ui-foreground: #e6edf3;
    --ui-border: #1f2933;
  }
}
```

Change a token and every grid, form, and dialog re-themes at once.

## Troubleshooting

- **``Editor requires either a `fetcher` (GraphQLFetcher) or a `uri` prop...``:** Pass one of `uri` or `fetcher`.
- **`Database Connection Error` on load:** The initial `_dbSchema` request failed. Check that the GraphQL URL is reachable and, if cross-origin, that the BifrostQL host allows the SPA's origin along with `Content-Type` and `Authorization` headers (or serve both same-origin with `UseBifrostSpa`).
- **`GraphQL request failed: 401 ...`:** The server rejected the request before GraphQL execution. In a custom `fetcher`, inspect `res.status === 401` before calling `res.json()` to refresh an expired token and retry once, or redirect to your sign-in route.
- **`Table not found` on initial load:** `uiPath` included a host route prefix such as `/admin`, which matched the internal `/:table` route. Strip the host prefix so `uiPath` starts at `'/'` or `'/<tableName>'`.

## Other package exports

Besides `Editor`, `@standardbeagle/edit-db` exports lower-level building blocks used by the desktop shell:

| Export | Purpose |
|--------|---------|
| `HttpGraphQLFetcher`, `GraphQLRequestError`, `type GraphQLFetcher` | Default HTTP fetcher, GraphQL error class, and fetcher interface. |
| `useTableMutation`, `type UseTableMutationResult` | Insert and update mutation hook bound to a schema table. |
| `FormRunner`, `FormRunnerView`, `FormRunnerHost`, `parseFormDefinition`, `visibleFields` | Runtime renderer and helpers for saved form definitions. |
| `createSavedObjectsClient`, `parseSavedObject`, `SavedObjectConflictError`, `SAVED_OBJECTS_PATH` | Client for BifrostQL's `/_saved-objects` store. |
| `buildCsv`, `buildJson`, `exportAllRows`, `downloadTextFile`, `filenameFor`, `mimeFor` | CSV and JSON export utilities. |
| `serializeColumnFilters`, `deserializeColumnFilters` | Encode and decode grid column filters for the `cf` URL query parameter. |
| `type TableAction`, `type Table`, `type Column` | Types for host-contributed table menu actions and introspected schema objects. |

## Editor vs. hooks

Use the **Editor** when you want a ready-made admin surface. Reach for [`@bifrostql/react` hooks](/BifrostQL/guides/react-hooks/) when you're building bespoke screens and want query/mutation/table primitives instead of a full UI.

## Related

- [Desktop Database Explorer App](/BifrostQL/guides/desktop-app/)
- [Hosted SPA / API Mode](/BifrostQL/guides/hosted-spa/)
- [React Hooks & Components](/BifrostQL/guides/react-hooks/)
- [Authentication](/BifrostQL/guides/authentication/)
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)
- [`_dbSchema` Reference](/BifrostQL/reference/db-schema/)
