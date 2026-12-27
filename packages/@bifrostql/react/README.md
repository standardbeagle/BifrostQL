# @bifrostql/react

> **Status: supported.** `@bifrostql/react` is BifrostQL's low-level hook and client layer. `@standardbeagle/edit-db`, the editor the BifrostQL desktop UI ships, runs its data layer on it (fetch transport, cache keys, writes, validation, schema and filters).
>
> **Change policy (0.x):** breaking changes are allowed while the major version is 0, but they are never silent — every breaking change lands as a version bump with a `### Breaking changes` entry in [CHANGELOG.md](./CHANGELOG.md) describing the rename or removal and how to update call sites. `@bifrostql/types` and `@bifrostql/react` publish to npm as a matched version pair (see the `bifrostql-npm-publish` workflow), so pinning a version pins the whole contract.

React hooks and components for [BifrostQL](https://github.com/standardbeagle/bifrostql) GraphQL APIs. Built on [TanStack Query](https://tanstack.com/query) for caching, background refetching, and optimistic updates.

## Installation

```bash
npm install @bifrostql/react @tanstack/react-query react react-dom
```

### Peer Dependencies

| Package                 | Version   |
| ----------------------- | --------- |
| `react`                 | >= 18.0.0 |
| `react-dom`             | >= 18.0.0 |
| `@tanstack/react-query` | >= 5.0.0  |

## Quick Start

Wrap your application with `BifrostProvider` and a TanStack Query `QueryClientProvider`:

```tsx
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BifrostProvider } from '@bifrostql/react';

const queryClient = new QueryClient();

function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BifrostProvider config={{ endpoint: 'http://localhost:5000/graphql' }}>
        <UserList />
      </BifrostProvider>
    </QueryClientProvider>
  );
}
```

Query data with `useBifrostQuery`:

```tsx
import { useBifrostQuery } from '@bifrostql/react';

function UserList() {
  const { data, isLoading, error } = useBifrostQuery('users', {
    fields: ['id', 'name', 'email'],
    filter: { active: true },
    sort: [{ field: 'name', direction: 'asc' }],
    pagination: { limit: 25 },
  });

  if (isLoading) return <div>Loading...</div>;
  if (error) return <div>Error: {error.message}</div>;

  return (
    <ul>
      {data?.map((user) => (
        <li key={user.id}>{user.name}</li>
      ))}
    </ul>
  );
}
```

## Hooks

### `useBifrost`

Low-level hook for executing raw GraphQL queries. All other query hooks build on this.

```tsx
import { useBifrost } from '@bifrostql/react';

const { data, isLoading, error, invalidate } = useBifrost<MyType>(
  '{ users { id name } }',
  {/* variables */},
  {
    enabled: true,
    staleTime: 5000,
    gcTime: 300000,
    refetchInterval: false,
    refetchOnWindowFocus: true,
    retry: 3,
    retryDelay: 1000,
  },
);

// Invalidate all queries matching this GraphQL string
invalidate();
```

### `useBifrostQuery`

Table-oriented query hook with built-in filter, sort, and pagination support.

When you supply a concrete row type (hand-written or emitted by
`@bifrostql/codegen` into `@bifrostql/types/generated`), `fields` and
`sort[].field` are constrained to `keyof` that row type — a typo like
`fields: ['id', 'nmae']` is a compile error. Untyped usage keeps accepting
plain strings.

```tsx
import { useBifrostQuery } from '@bifrostql/react';

const { data, isLoading, error, invalidate } = useBifrostQuery<User[]>(
  'users',
  {
    fields: ['id', 'name', 'email', 'created_at'],
    filter: {
      active: true,
      age: { _gte: 18 },
      role: { _in: ['admin', 'editor'] },
    },
    sort: [{ field: 'name', direction: 'asc' }],
    pagination: { limit: 50, offset: 0 },
    // TanStack Query options
    staleTime: 10000,
    refetchOnWindowFocus: 'always',
  },
);
```

BifrostQL wraps every table query in a paged envelope — the emitted query is
`{ users(...) { total data { id name email created_at } } }`, never a flat
field selection (the server rejects flat selections). The hook unwraps the
envelope: `data` is the row array, and the result also carries `total`, the
unpaged match count, for building pagers.

**Filter operators:** `_eq`, `_neq`, `_gt`, `_gte`, `_lt`, `_lte`, `_in`, `_nin`, `_contains`, `_ncontains`, `_starts_with`, `_ends_with`, `_null`, `_nnull`

### `useBifrostMutation`

Execute GraphQL mutations with automatic query invalidation.

```tsx
import { useBifrostMutation, buildInsertMutation } from '@bifrostql/react';

const mutation = useBifrostMutation<User, { detail: Partial<User> }>(
  buildInsertMutation('users'),
  {
    invalidateQueries: ['users'],
    onSuccess: (data) => console.log('Created:', data),
    onError: (error) => console.error('Failed:', error),
  },
);

// Execute the mutation
mutation.mutate({ detail: { name: 'Alice', email: 'alice@example.com' } });
```

Every call sends an `Idempotency-Key` header, a fresh v4 UUID from `randomUuid()` (which also works on a non-secure origin, where `crypto.randomUUID` is missing), so a server that [records operation ids](https://github.com/standardbeagle/bifrostql/blob/main/site/src/content/docs/guides/mutations.md#operation-ids) applies one intent once. When a call ends with no GraphQL answer (the fetch failed, or the status was not 2xx), the hook instance remembers its key, and its next call sends it again, even with corrected variables. The server answers an unchanged retry with the first result, runs a changed one when the first rolled back, and refuses it with `OPERATION_ID_REUSED` when the first applied. The memory is the instance's alone: other instances' calls neither use nor end it, so a form's unsettled save keeps its key while other controls write. Only a GraphQL answer, `reset()` (which also clears `error`) or unmount forget it; call `reset()` when the control moves on to another intent.

**Mutation builders:**

| Builder                        | GraphQL Output                                                      |
| ------------------------------ | ------------------------------------------------------------------- |
| `buildInsertMutation('users')` | `mutation Insert($detail: Insert_users) { users(insert: $detail) }` |
| `buildUpdateMutation('users')` | `mutation Update($detail: Update_users) { users(update: $detail) }` |
| `buildUpsertMutation('users')` | `mutation Upsert($detail: Upsert_users) { users(upsert: $detail) }` |
| `buildDeleteMutation('users')` | `mutation Delete($detail: Delete_users) { users(delete: $detail) }` |

### `useBifrostInfinite`

Infinite scrolling with cursor or offset-based pagination.

```tsx
import { useBifrostInfinite } from '@bifrostql/react';

const { data, fetchNextPage, hasNextPage, isFetchingNextPage, invalidate } =
  useBifrostInfinite<{ users: User[] }, number>(
    '{ users(limit: $limit, offset: $offset) { id name } }',
    (pageParam) => ({ limit: 20, offset: pageParam }),
    {
      initialPageParam: 0,
      getNextPageParam: (lastPage, allPages) => {
        if (lastPage.users.length < 20) return undefined;
        return allPages.length * 20;
      },
      maxPages: 10,
    },
  );

// All pages flattened
const allUsers = data?.pages.flatMap((page) => page.users) ?? [];
```

### `useBifrostSubscription` (unsupported, deprecated)

> **Unsupported.** The BifrostQL server has no GraphQL `Subscription` root, no
> `graphql-transport-ws` endpoint and no subscription SSE stream, so this hook
> cannot connect and never delivers data. It is kept only so existing
> imports compile and will be removed. Poll with `useBifrost`'s
> `refetchInterval` instead.

Client side, it speaks WebSocket (graphql-transport-ws protocol) or Server-Sent Events.

```tsx
import { useBifrostSubscription } from '@bifrostql/react';

const { data, connectionState, isConnected, error } = useBifrostSubscription<{
  orderUpdated: Order;
}>({
  subscription: 'subscription { orderUpdated { id status total } }',
  variables: {},
  transport: 'auto', // 'websocket' | 'sse' | 'auto'
  enabled: true,
  reconnectAttempts: 5,
  reconnectBaseDelay: 1000, // exponential backoff, max 30s
  onData: (data) => console.log('Update:', data),
  onError: (error) => console.error('Error:', error),
});
```

**Connection states:** `connecting`, `connected`, `disconnected`, `error`

### `useBifrostDiff`

Diff-based mutations that send only changed fields, with conflict detection.

```tsx
import { useBifrostDiff } from '@bifrostql/react';

const { mutate, preview, setLastKnown } = useBifrostDiff({
  table: 'users',
  idField: 'id',
  strategy: 'deep', // 'shallow' | 'deep'
  invalidateQueries: ['users'],
});

// Store server state for conflict detection
setLastKnown(serverRow);

// Preview what would change before submitting
const { diff, conflicts } = preview({
  id: 1,
  original: { name: 'Alice', age: 30 },
  updated: { name: 'Alice', age: 31 },
});
// diff.changed = { age: 31 }, diff.hasChanges = true
// conflicts = [] (or field names if server state diverged)

// Submit only the changed fields
mutate({ id: 1, original: serverRow, updated: editedRow });
```

### `useBifrostBatch`

Write many operations through the server's `<table>_batch` field. Each document is one transaction, and takes the server's set-based fast path when the table is eligible. Operations are sorted by dependency order (insert, upsert, update, delete).

```tsx
import { useBifrostBatch, BatchError } from '@bifrostql/react';

const { mutateAsync, getProgress } = useBifrostBatch({
  invalidateQueries: ['users'],
  onProgress: ({ total, completed, documents, documentsSettled }) => {
    console.log(`${completed}/${total} operations`);
    console.log(`${documentsSettled}/${documents} documents`);
  },
});

try {
  // One document, one transaction: all four apply or none do.
  const { results } = await mutateAsync([
    { type: 'insert', table: 'users', data: { name: 'Bob' } },
    { type: 'update', table: 'users', id: 1, data: { name: 'Alice Updated' } },
    {
      type: 'upsert',
      table: 'users',
      key: { id: 7 },
      data: { name: 'Carol' },
    },
    { type: 'delete', table: 'users', id: 99 },
  ]);
  console.log(results); // [{ table: 'users', indices: [0, 2, 1, 3], affected: 4 }]
} catch (err) {
  if (err instanceof BatchError) {
    console.log(err.results); // documents that committed
    console.log(err.failed); // { table, indices, error }
    console.log(err.notAttempted); // original indices never sent
    console.log(err.code); // the server's error code, such as 'CONFLICT'
  }
}
```

- **Tell errors apart by code.** A server refusal is a `BifrostGraphQLError` with `code` (the server's `extensions.code`) and `errors` (the whole list), on every hook's `onError` and `error`. `BifrostAuthError` and non-2xx responses have no `code`.
- **One table is one transaction**, unless operations on another table have to run between its operations.
- **There is no transaction across tables.** A batch over several tables is several transactions, sent in order. A later failure does not undo an earlier document, and `BatchError.results` says which committed. For one transaction over rows linked by foreign keys, write a `save` graph mutation.
- **No partial success inside a document.** The batch stops at the first failed document. The server reports no failing row index, and a lost connection cannot tell whether the document committed.
- **`affected` counts rows and is the only result per document.** An update or delete that matches no row adds 0 and does not fail, and inserted keys do not come back. Use `useBifrostMutation` when you need a generated key.
- **A document over the table's `batch-max-size` (default 100) is refused whole.** The hook does not split it, because that would make it several transactions. Raise `batch-max-size` on tables that take bulk writes.
- **`batch-duplicate-policy` applies.** Several updates or deletes of one key collapse to their net effect or are refused, and an upsert sharing a key with an update, delete or another upsert is always refused.
- **An upsert's `key` is the primary key.** A `key` that is not the primary key does not match an existing row: the operation inserts, or is refused if the table's primary key is required.

### `useBifrostTable`

All-in-one headless table state management: sorting, filtering, pagination, row selection, column management, URL sync, computed columns, and aggregates.

```tsx
import { useBifrostTable } from '@bifrostql/react';

const table = useBifrostTable<User>({
  table: 'users',
  columns: [
    { field: 'id', header: 'ID', sortable: true, width: 80 },
    { field: 'name', header: 'Name', sortable: true, filterable: true },
    { field: 'email', header: 'Email', sortable: true },
    {
      field: 'displayName',
      header: 'Display',
      computed: (row) => `${row.name} <${row.email}>`,
    },
  ],
  fields: ['id', 'name', 'email'],
  pagination: { pageSize: 25, pageSizeOptions: [10, 25, 50] },
  defaultSort: [{ field: 'name', direction: 'asc' }],
  defaultFilter: {},
  multiSort: false,
  rowKey: 'id',
  urlSync: true, // or { enabled: true, prefix: 'users', debounceMs: 500 }
  expandable: true,
  aggregates: {
    total: { fn: 'count' },
    avgAge: { field: 'age', fn: 'avg' },
    custom: { fn: (values) => values.length },
  },
});

// Returned state objects:
// table.data           - T[]
// table.columns        - ColumnConfig[]
// table.sorting        - { current, setSorting, toggleSort }
// table.filters        - { current, setFilters, setColumnFilter, clearFilters }
// table.pagination     - { page, pageSize, setPage, setPageSize, nextPage, previousPage }
// table.selection      - { selectedRows, toggleRow, selectAll, clearSelection }
// table.expansion      - { expandedRows, toggleExpand, expandAll, collapseAll }
// table.columnManagement - { visibleColumns, toggleColumn, columnOrder, reorderColumn }
// table.aggregates     - Record<string, unknown>
// table.loading        - boolean
// table.error          - Error | null
// table.refetch        - () => void
```

**Built-in aggregate functions:** `count`, `sum`, `avg`, `min`, `max`

## Components

### `BifrostTable`

A pre-built table component using `useBifrostTable` internally. Supports theming, inline editing, CSV export, row actions, and custom cell rendering.

```tsx
import { BifrostTable } from '@bifrostql/react';
import type { ColumnConfig } from '@bifrostql/react';

const columns: ColumnConfig[] = [
  { field: 'id', header: 'ID', sortable: true },
  { field: 'name', header: 'Name', sortable: true, filterable: true },
  { field: 'email', header: 'Email', sortable: true },
];

function UsersPage() {
  return (
    <BifrostTable
      table="users"
      columns={columns}
      theme="modern" // 'modern' | 'classic' | 'minimal' | 'dense'
      striped
      hoverable
      editable
      exportable
      rowKey="id"
      pagination={{ pageSize: 25 }}
      defaultSort={[{ field: 'name', direction: 'asc' }]}
      urlSync
      onRowClick={(row) => navigate(`/users/${row.id}`)}
      rowActions={[
        { label: 'Edit', onClick: (row) => openEditor(row) },
        { label: 'Delete', onClick: (row) => confirmDelete(row) },
      ]}
      renderCell={(value, row, column) => {
        if (column.field === 'email') {
          return <a href={`mailto:${value}`}>{String(value)}</a>;
        }
        return undefined; // fall back to default rendering
      }}
      renderEmpty={() => <p>No users found.</p>}
      renderError={(error) => <p>Failed to load: {error.message}</p>}
      renderLoading={() => <p>Fetching users...</p>}
    />
  );
}
```

**Themes:** Pass `themeOverrides` to customize individual style properties on any built-in theme.

```tsx
<BifrostTable
  theme="modern"
  themeOverrides={{
    headerCell: { backgroundColor: '#1e293b', color: '#f8fafc' },
    bodyRowHover: { backgroundColor: '#dbeafe' },
  }}
  // ...
/>
```

## Server-Side Rendering

The `@bifrostql/react/server` entry point provides utilities for SSR with Next.js or any server-rendered React framework.

### Next.js App Router

```tsx
// app/users/page.tsx
import { dehydrate, HydrationBoundary } from '@tanstack/react-query';
import { getQueryClient, fetchBifrostQuery } from '@bifrostql/react/server';
import { UserList } from './user-list';

export default async function UsersPage() {
  const queryClient = getQueryClient();

  await fetchBifrostQuery(queryClient, {
    endpoint: process.env.BIFROST_ENDPOINT!,
    headers: { Authorization: `Bearer ${getToken()}` },
    table: 'users',
    fields: ['id', 'name', 'email'],
    sort: [{ field: 'name', direction: 'asc' }],
    pagination: { limit: 50 },
    staleTime: 60000,
  });

  return (
    <HydrationBoundary state={dehydrate(queryClient)}>
      <UserList />
    </HydrationBoundary>
  );
}
```

### Next.js Pages Router

```tsx
// pages/users.tsx
import { dehydrate } from '@tanstack/react-query';
import { getQueryClient, fetchBifrostQuery } from '@bifrostql/react/server';

export async function getServerSideProps() {
  const queryClient = getQueryClient();

  await fetchBifrostQuery(queryClient, {
    endpoint: process.env.BIFROST_ENDPOINT!,
    table: 'users',
    fields: ['id', 'name', 'email'],
  });

  return { props: { dehydratedState: dehydrate(queryClient) } };
}
```

### URL Parameter Parsing

Parse URL search parameters into query options on the server, matching Directus-style filter syntax.

```tsx
import { parseTableParams } from '@bifrostql/react/server';

// URL: /api/users?sort=-created_at,name&limit=25&filter[status]=active&filter[age][gte]=18&fields=id,name,email
const options = parseTableParams(searchParams);
// {
//   sort: [{ field: 'created_at', direction: 'desc' }, { field: 'name', direction: 'asc' }],
//   pagination: { limit: 25 },
//   filter: { status: 'active', age: { _gte: 18 } },
//   fields: ['id', 'name', 'email'],
// }
```

## Utilities

These are also exported from the main entry point for direct use.

| Utility                                                 | Purpose                                                                                                       |
| ------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `buildGraphqlQuery(table, options)`                     | Build `{ query, variables }` for a table read; the filter travels as `$filter: TableFilter<table>Input`       |
| `executeGraphQL(endpoint, headers, query, variables?)`  | Execute a GraphQL request via `fetch`                                                                         |
| `buildMutation(table, type)`                            | Build a mutation string for any operation type                                                                |
| `buildInsertMutation(table)`                            | Shorthand for insert mutations                                                                                |
| `buildInsertWithFilesMutation(table)`                   | Insert a row and the files of its file columns in one mutation                                                |
| `fileContent(file, overrides?)`                         | Read a `File` or `Blob` into a file column's value for that mutation                                          |
| `uploadFile(client, table, column, file, options?)`     | Send the file of an `upload` column before the write, with progress; resolves with its token                  |
| `fileContentFromToken(token)`                           | A sent file as a file column's value for `buildInsertWithFilesMutation`                                       |
| `buildUpdateMutation(table)`                            | Shorthand for update mutations                                                                                |
| `buildUpsertMutation(table)`                            | Shorthand for upsert mutations                                                                                |
| `buildDeleteMutation(table)`                            | Shorthand for delete mutations                                                                                |
| `diff(original, updated, strategy?)`                    | Compute changed fields between two objects                                                                    |
| `detectConflicts(base, current, incoming)`              | Detect three-way merge conflicts                                                                              |
| `serializeSort(sort)`                                   | Serialize sort state to a URL-safe string                                                                     |
| `parseSort(raw)`                                        | Parse a serialized sort string                                                                                |
| `cycleSort(sort, field, additive)`                      | The sort after a header click: asc, desc, off; `additive` (Shift) keeps the other keys                        |
| `pageSizesUnderCeiling(options, ceiling)`               | Page sizes to offer under the server's `_maxQueryRows`, the ceiling in place of larger ones                   |
| `rowsToTsv(columns, rows)` / `rowToJson(columns, row)`  | A row's clipboard text as TSV (formula cells neutralised) or JSON                                             |
| `rowToInsert({ table, schema, columns, row, dialect })` | One SQL `INSERT` quoted for `sqlserver`, `postgres`, `mysql` or `sqlite` (`quoteSqlIdentifier`, `sqlLiteral`) |
| `serializeFilter(filter)`                               | Serialize filter state to JSON                                                                                |
| `parseFilter(raw)`                                      | Parse a serialized filter string                                                                              |
| `writeToUrl(state, prefix)`                             | Write table state to URL search parameters                                                                    |
| `readFromUrl(prefix)`                                   | Read table state from URL search parameters                                                                   |

## API Reference

### Types

```typescript
interface BifrostConfig {
  endpoint: string;
  headers?: Record<string, string>;
}

interface QueryOptions {
  filter?: TableFilter;
  sort?: SortOption[];
  pagination?: PaginationOptions;
  fields?: string[];
}

interface SortOption {
  field: string;
  direction: 'asc' | 'desc';
}

interface PaginationOptions {
  limit?: number;
  offset?: number;
}

interface TableFilter {
  [field: string]: FieldFilter | string | number | boolean | null;
}

interface FieldFilter {
  _eq?: string | number | boolean | null;
  _neq?: string | number | boolean | null;
  _gt?: string | number;
  _gte?: string | number;
  _lt?: string | number;
  _lte?: string | number;
  _in?: Array<string | number>;
  _nin?: Array<string | number>;
  _contains?: string;
  _ncontains?: string;
  _starts_with?: string;
  _ends_with?: string;
  _null?: boolean;
  _nnull?: boolean;
}

type MutationType = 'insert' | 'update' | 'upsert' | 'delete';
type DiffStrategy = 'shallow' | 'deep';
type ConnectionState = 'connecting' | 'connected' | 'disconnected' | 'error';
type SubscriptionTransport = 'websocket' | 'sse' | 'auto';
type ThemeName = 'modern' | 'classic' | 'minimal' | 'dense';
type AggregateFn = 'sum' | 'avg' | 'min' | 'max' | 'count';
```

## Development

```bash
pnpm install
pnpm --sort --filter "@bifrostql/react^..." build   # workspace deps first (@bifrostql/types)
pnpm --dir packages/@bifrostql/react test
pnpm --dir packages/@bifrostql/react build
pnpm --dir packages/@bifrostql/react lint
pnpm --dir packages/@bifrostql/react format
```

## License

MIT
