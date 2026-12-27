---
title: "React Hooks for BifrostQL (@bifrostql/react)"
description: "Query and mutate a BifrostQL GraphQL API in React with TanStack Query hooks for reads, idempotent writes, batches, diffs, and tables."
---

`@bifrostql/react` provides React hooks and table components for BifrostQL GraphQL endpoints. It wraps [TanStack Query](https://tanstack.com/query), which handles caching, background refetching, and cache invalidation.

:::note[Package status]
`@bifrostql/react` is BifrostQL's supported hook and client layer, and the data layer `@standardbeagle/edit-db` (the desktop editor) runs on. `@bifrostql/react` and `@bifrostql/types` are published to npm as a matched version pair, at the same version as each BifrostQL release. Peer dependencies are `react` `^18.0.0 || ^19.0.0`, `react-dom` `^18.0.0 || ^19.0.0`, and `@tanstack/react-query` `^5.0.0`. While the major version is `0`, breaking changes may land in any release and are documented under `Breaking changes` in the package changelog.
:::

## Install and configure

```bash
npm install @bifrostql/react @tanstack/react-query react react-dom
```

Wrap your app once with the TanStack `QueryClientProvider` and `BifrostProvider`:

```tsx
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BifrostProvider } from '@bifrostql/react';

const queryClient = new QueryClient();

export default function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BifrostProvider config={{ endpoint: 'http://localhost:5000/graphql' }}>
        <UserList />
      </BifrostProvider>
    </QueryClientProvider>
  );
}
```

`BifrostProvider` reuses an enclosing `QueryClientProvider`, accepts an explicit `queryClient` prop, or creates an internal `QueryClient` if neither is provided.

### `BifrostConfig` options

| Option | Type | Default | Purpose |
|--------|------|---------|---------|
| `endpoint` | `string` | Required | BifrostQL GraphQL endpoint URL |
| `headers` | `Record<string, string>` | `{}` | Static HTTP headers sent with every request |
| `getToken` | `() => string \| null \| Promise<string \| null>` | — | Bearer token provider; sent as `Authorization: Bearer <token>` |
| `transport` | `BifrostTransport` | HTTP POST to `endpoint` | Sends every GraphQL request instead; see [Custom transport](#custom-transport) |
| `cacheScope` | `string` | `endpoint` | Names this provider's share of the query cache and of write invalidation |
| `refreshToken` | `() => string \| null \| void \| Promise<string \| null \| void>` | — | Called on HTTP `401` or a GraphQL auth error; retries the request once with the returned token or a fresh `getToken()` call |
| `onSessionExpired` | `(error: Error) => void` | — | Called with a `BifrostAuthError` when authentication cannot be recovered |
| `defaultQueryOptions` | `{ retry?: number \| false; staleTime?: number; gcTime?: number }` | `{ retry: 3 }` | Applied when `BifrostProvider` creates its own internal `QueryClient` |
| `onError` | `(error: Error) => void` | — | Global mutation error handler when `BifrostProvider` creates its own internal `QueryClient` |

### Custom transport

By default every request is an HTTP POST of `{ query, variables }` to `endpoint`. Set `transport` to send them some other way, such as a binary WebSocket. Every request goes through it: the hooks, `useBifrostTable`'s page, export and child reads, `useDbSchema`, `usePolicy` and the `_dbSchema` rule read, `useBifrostClient` and `fetchBifrostQuery`. Subscriptions still use `endpoint`.

```ts
import type { BifrostTransport } from '@bifrostql/react';

const transport: BifrostTransport = async ({ query, variables, headers, signal }) => {
  const reply = await socket.request({ query, variables, headers }, { signal });
  return { data: reply.data, errors: reply.errors };
};

<BifrostProvider config={{ endpoint: '/graphql', transport, cacheScope: 'ws:/graphql' }}>
```

`headers` already holds the config's headers, the bearer token and a write's `Idempotency-Key`. react reads what the transport returns the same way it reads HTTP:

- `status: 401` starts the session flow (`refreshToken`, then `onSessionExpired`).
- Any other `status` outside 200-299 is a failure with no answer: a plain `Error`, and a write's next call repeats its idempotency key.
- An `errors` list is the server's answer: a `BifrostGraphQLError` holding each entry unchanged, with `code` from `extensions.code`.
- Otherwise `data` is the result.

Leave `status` out when the wire has none. Reject the promise when the server could not be reached. `cacheScope` (default `endpoint`) keys the provider's cache and limits the write hooks' invalidation to it; give each server its own.

## Hook overview

| Hook | Purpose | Return shape |
|------|---------|--------------|
| `useBifrost` | Raw GraphQL queries; all other read hooks build on it | TanStack `UseQueryResult<T>` + `invalidate()` |
| `useBifrostQuery` | Table reads with declarative filter, sort, and pagination | TanStack `UseQueryResult<T>` + `total` + `invalidate()` |
| `useBifrostInfinite` | Infinite scroll with offset or cursor pagination | TanStack `UseInfiniteQueryResult` + `invalidate()` |
| `useBifrostMutation` | Insert, update, upsert, or delete with idempotency keys and cache invalidation | TanStack `UseMutationResult` (with `reset()` clearing the pending key) |
| `useBifrostDiff` | Preview and submit only changed fields, with three-way conflict detection | TanStack `UseMutationResult` + `preview()` + `setLastKnown()` |
| `useBifrostBatch` | Multi-operation writes through `<table>_batch`: one transaction per document, dependency-ordered | TanStack `UseMutationResult<BatchResult>` + `getProgress()` |
| `usePolicy` | Read the server's `_grants` and per-table `_dbSchema` permissions | `{ can, hasColumn, readable, writable, rules, grants, isLoading, isError, error, refresh }` |
| `useBifrostTable` | Headless table state: sort, filter, paginate, select, expand, columns, URL sync, aggregates, inline editing | `{ data, totalRows, sorting, filters, pagination, selection, expansion, columnManagement, editing, policy, rowCan, isColumnMasked, ... }` |
| `useBifrostSubscription` | **Deprecated (unsupported).** No BifrostQL server serves GraphQL subscriptions, WebSocket transport, or subscription SSE; poll with `refetchInterval` instead | `{ data, connectionState, isConnected, error }` (never delivers data) |

## Query tables with `useBifrostQuery`

`useBifrostQuery` builds a parameterized table query inside BifrostQL's paged envelope (`{ total data { ... } }`), unwraps `data` to the row array, and returns `total` for the unpaged match count.

Pass a row type argument (hand-written or generated by `@bifrostql/codegen` into `@bifrostql/types/generated`) so `data` is typed and `fields` and `sort[].field` are checked against `keyof` that row type. Without a type argument, `data` defaults to `unknown` and field names accept any string.

```tsx
import { useBifrostQuery } from '@bifrostql/react';

interface User {
  id: number;
  name: string;
  email: string;
}

function UserList() {
  const { data, total, isLoading, error } = useBifrostQuery<User[]>('users', {
    fields: ['id', 'name', 'email'],
    filter: { active: true, age: { _gte: 18 }, role: { _in: ['admin', 'editor'] } },
    sort: [{ field: 'name', direction: 'asc' }],
    pagination: { limit: 25 },
  });

  if (isLoading) return <div>Loading…</div>;
  if (error) return <div>{error.message}</div>;
  return (
    <>
      <p>{total ?? 0} users</p>
      <ul>{data?.map((u) => <li key={u.id}>{u.name}</li>)}</ul>
    </>
  );
}
```

Options accept `fields`, `filter`, `sort`, `pagination` (`{ limit?, offset? }`), and TanStack Query options (`enabled` defaulting to `true`, `staleTime`, `gcTime`, `refetchInterval`, `refetchOnWindowFocus`, `retry`, `retryDelay`).

### Filter operators

`FieldFilter` types these operators: `_eq`, `_neq`, `_gt`, `_gte`, `_lt`, `_lte`, `_in`, `_nin`, `_contains`, `_ncontains`, `_starts_with`, `_ends_with`, `_icontains`, `_istarts_with`, `_iends_with`, `_between`, `_null`, and `_nnull`.

- Bare values (`{ active: true }`) serialize as `{ _eq: value }`; bare `null` serializes as `{ _null: true }`.
- `_between: [low, high]` is translated to `_gte: low` and `_lte: high`.
- `_nnull` is a client-only shorthand translated to `_null: !value` (the server schema exposes only `_null: Boolean`).
- Combine filters with `CompoundFilter` using `_and` and `_or` arrays (serialized as `and` and `or` in the `$filter` variable).
- Server operators `_nstarts_with`, `_nends_with`, `_like`, `_nlike`, `_nbetween`, and table-scoped `_search` are not declared on `FieldFilter`. At runtime, `buildFilterInput` accepts those five column operators, but TypeScript rejects them on typed `FieldFilter` objects, and `buildFilterInput` has no `_search` form: as a column operator it throws, and a top-level `_search` key is serialized as a column filter (`{ _search: { _eq: … } }`), which the server rejects. See the server's [Filter operators](/BifrostQL/guides/queries/#filter-operators) table for the full GraphQL vocabulary.

### Raw queries and polling with `useBifrost`

Use `useBifrost<T>(query, variables?, options?)` for custom GraphQL queries, joins, aggregates, or server operations. Pass `queryKeySuffix` to isolate session-sensitive cache entries, and pass `refetchInterval` to poll for fresh data in place of the deprecated `useBifrostSubscription` hook:

```tsx
import { useBifrost } from '@bifrostql/react';

const { data, isLoading, invalidate } = useBifrost<{
  orders: { total: number; data: Array<{ id: number; status: string }> };
}>(
  'query ($status: String) { orders(filter: { status: { _eq: $status } }, limit: 20) { total data { id status } } }',
  { status: 'open' },
  { refetchInterval: 10_000 },
);
```

### Imperative calls with `useBifrostClient`

`useBifrostClient()` returns `{ query, mutate }` for code that builds its own documents and calls them from event handlers or loaders. Both use the provider's transport, headers, token and session flow, and reject with the same error types as the hooks. Neither caches.

```tsx
const client = useBifrostClient();

const data = await client.query<{ orders: PagedResult<Order> }>(text, { id }, { signal });
await client.mutate(buildUpdateMutation('orders'), { detail }, { invalidateQueries: ['orders'] });
```

`mutate` sends an `Idempotency-Key` like `useBifrostMutation`. When a call ends with no GraphQL answer, the next call with the same text and variables (the retry) sends the same key, and an answer forgets it.

### Infinite scroll with `useBifrostInfinite`

`useBifrostInfinite<TData, TPageParam>(query, buildVariables, options)` wraps TanStack Query's `useInfiniteQuery`. Required options are `initialPageParam` and `getNextPageParam`; optional options include `getPreviousPageParam`, `maxPages`, `enabled` (default `true`), `retry` (default `3`), `retryDelay` (default `1000`), `staleTime`, `gcTime`, and `refetchOnWindowFocus`.

```tsx
import { useBifrostInfinite } from '@bifrostql/react';
import type { PagedResult } from '@bifrostql/types';

interface User {
  id: number;
  name: string;
}

const PAGE_SIZE = 20;

const { data, fetchNextPage, hasNextPage, isFetchingNextPage } =
  useBifrostInfinite<{ users: PagedResult<User> }, number>(
    'query ($limit: Int, $offset: Int) { users(limit: $limit, offset: $offset) { total data { id name } } }',
    (offset) => ({ limit: PAGE_SIZE, offset }),
    {
      initialPageParam: 0,
      getNextPageParam: (lastPage, allPages) => {
        const loaded = allPages.length * PAGE_SIZE;
        return lastPage.users.data.length < PAGE_SIZE ? undefined : loaded;
      },
    },
  );
```

## Mutate rows with `useBifrostMutation`

Each mutation builder returns the parameterized GraphQL document for one verb, and `invalidateQueries` refetches matching cached queries on success:

```tsx
import { useBifrostMutation, buildInsertMutation } from '@bifrostql/react';

const insert = useBifrostMutation(buildInsertMutation('users'), {
  invalidateQueries: ['users'],
});
insert.mutate({ detail: { name: 'Alice', email: 'alice@example.com' } });
```

`buildInsertMutation`, `buildUpdateMutation`, `buildUpsertMutation`, and `buildDeleteMutation` all declare a single `$detail` variable (`mutation <Verb>($detail: <Verb>_<table>) { <table>(<verb>: $detail) }`). Pass the row fields—including every primary-key column for update, upsert, and delete—inside `{ detail }`:

```tsx
import {
  useBifrostMutation,
  buildUpdateMutation,
  buildUpsertMutation,
  buildDeleteMutation,
} from '@bifrostql/react';

const update = useBifrostMutation(buildUpdateMutation('users'), {
  invalidateQueries: ['users'],
});
update.mutate({ detail: { id: 1, name: 'Alice Smith' } });

const upsert = useBifrostMutation(buildUpsertMutation('users'), {
  invalidateQueries: ['users'],
});
upsert.mutate({ detail: { id: 1, name: 'Alice', email: 'alice@example.com' } });

const remove = useBifrostMutation(buildDeleteMutation('users'), {
  invalidateQueries: ['users'],
});
remove.mutate({ detail: { id: 1 } });
```

`useBifrostMutation` accepts `{ invalidateQueries?, onSuccess?, onError? }`. In `invalidateQueries`, a plain table name such as `'users'` invalidates every cached query in that provider's cache scope that reads rows, because a query can show `users` through a relationship field (`orders { user { name } }`) without naming the table; queries that read only `_dbSchema` / `_grants` are left alone. A string containing `{` matches as an exact query-key prefix.

### Insert a row with its file

On a table with a [file column](/BifrostQL/guides/file-storage/#create-a-row-with-its-file),
`buildInsertWithFilesMutation` inserts the row and its files in one mutation. `fileContent` reads
a picked `File` (or any `Blob`) into the value a file column takes:

```tsx
import {
  useBifrostMutation,
  buildInsertWithFilesMutation,
  fileContent,
} from '@bifrostql/react';

const attach = useBifrostMutation(buildInsertWithFilesMutation('invoice_attachments'), {
  invalidateQueries: ['invoice_attachments'],
});

async function onPick(file: File) {
  attach.mutate({ detail: { invoice_id: 17, name: file.name, file: await fileContent(file) } });
}
```

`fileContent(file, { filename, contentType })` overrides the file's own name or type. Check the
file against the column's `_dbSchema` `file { maxSize accept }` first, so an oversized pick is
refused before it is read.

A column that declares [`upload:direct`](/BifrostQL/guides/file-storage/#direct-transfers) takes its file straight to
storage instead. `uploadDirect` sends it and resolves with a token, and `fileContentFromToken` is the column's value:

```tsx
const client = useBifrostClient();

async function onPick(file: File, signal: AbortSignal) {
  const token = await uploadDirect(client, 'invoice_attachments', 'file', file, {
    signal,
    onProgress: ({ loaded, total }) => setShare(loaded / total),
  });
  attach.mutate({ detail: { invoice_id: 17, name: file.name, file: fileContentFromToken(token) } });
}
```

Pass `recordId` when the file replaces the one of a row that exists. A refusal by the server is a `BifrostGraphQLError`
(`FILE_TOO_LARGE`, `CONTENT_TYPE_NOT_ALLOWED`) and nothing is sent; a refusal by the store is a `BifrostUploadError` with its
HTTP `status`.

### Idempotency keys

1. Every call sends an `Idempotency-Key` header with a fresh v4 UUID from `randomUuid()`, so a server that [records operation ids](/BifrostQL/guides/mutations/#operation-ids) applies one intent once.
2. When a call ends with no GraphQL answer (the fetch failed or the HTTP status was not 2xx), the hook instance remembers that key and resends it on its next call, even with changed variables.
3. On a retried key, the server replies with the first result if the input is unchanged, runs a changed input if the first attempt rolled back, or refuses a changed input with `OPERATION_ID_REUSED` if the first attempt applied.
4. Key memory belongs to that hook instance alone: calls on other hook instances neither reuse nor clear it, so a form's unsettled save keeps its key while other controls write.
5. A GraphQL answer (data or GraphQL errors), calling `reset()` (which also clears `error`), or unmounting clears the key. Call `reset()` when the control moves on to a new intent.

## Patch changed fields with `useBifrostDiff`

`useBifrostDiff` computes the changed fields between `original` and `updated`, checks for three-way conflicts against a stored server snapshot, and submits an update mutation containing only the key columns and changed fields.

Options: `{ table, idField, strategy?, invalidateQueries?, onSuccess?, onError? }`. `strategy` defaults to `'deep'` (or `'shallow'`). For a composite primary key, pass `idField` as an array of key columns in order (for example `['order_id', 'line_no']`) and pass `id` as an object naming every key column; passing a scalar for a composite key throws. Attempting to modify a key column rejects without sending a request.

```tsx
import { useBifrostDiff } from '@bifrostql/react';

const diffMutation = useBifrostDiff({
  table: 'users',
  idField: 'id',
  strategy: 'deep',
  invalidateQueries: ['users'],
});

// Store the server snapshot (pass a second `id` argument when one hook tracks multiple rows).
diffMutation.setLastKnown(serverRow, serverRow.id);

const { diff, conflicts } = diffMutation.preview({
  id: serverRow.id,
  original: initialRow,
  updated: editedRow,
});

if (diff.hasChanges && conflicts.length === 0) {
  diffMutation.mutate({ id: serverRow.id, original: initialRow, updated: editedRow });
}
```

If no fields changed, the mutation resolves to `null` without sending a request. If `setLastKnown` was called and a field changed on both the server and the client to different values, the mutation rejects with a plain `Error`.

## Batch writes with `useBifrostBatch`

`useBifrostBatch` sends operations through the server's [`<table>_batch` field](/BifrostQL/guides/mutations/#batch-mutations), grouped into documents in `insert` → `upsert` → `update` → `delete` order. Each document runs in one transaction and uses the [set-based fast path](/BifrostQL/reference/bulk-batch-performance/#when-the-fast-path-runs) when the table is eligible.

Options: `{ invalidateQueries?, onProgress?, onSuccess?, onError? }`. The hook returns a TanStack Query mutation result plus `getProgress()`.

```tsx
import { useBifrostBatch } from '@bifrostql/react';

const batch = useBifrostBatch({ invalidateQueries: ['users'] });

// One table, one document, one transaction: all three apply or none do.
const { results } = await batch.mutateAsync([
  { type: 'insert', table: 'users', data: { name: 'Bob' } },
  { type: 'update', table: 'users', id: 1, data: { name: 'Alice' } },
  { type: 'delete', table: 'users', id: 99 },
]);
// results: [{ table: 'users', indices: [0, 1, 2], affected: 3 }]
```

Each `BatchOperation` has `{ type, table, data?, id?, key? }`. `id` is shorthand for a single primary-key column literally named `id`. For a renamed or composite primary key (and for `upsert`), pass `key` instead:

```tsx
await batch.mutateAsync([
  {
    type: 'update',
    table: 'order_lines',
    key: { order_id: 42, line_no: 1 },
    data: { quantity: 3 },
  },
  {
    type: 'delete',
    table: 'order_lines',
    key: { order_id: 42, line_no: 2 },
  },
]);
```

### Batch transactions and limits

- **One table's operations share one transaction** unless operations on another table must run between them.
- **No transaction spans multiple tables.** Each document is its own transaction, sent sequentially; for one transaction over parent and child rows linked by foreign keys, send a [`save` graph mutation](/BifrostQL/guides/mutations/#explicit-ops-graph-saves-save) with `useBifrostMutation`.
- **No partial success inside a document.** The batch stops at the first failed document and rejects with a `BatchError`.
- **`affected` counts rows, not operations.** No per-row results or generated keys are returned; use `useBifrostMutation` when you need a generated key.
- **`invalidateQueries` runs once anything has committed**, even if a later document fails.

| Situation | What happens |
|-----------|--------------|
| Inserts on `users` and `orders`, then deletes on `orders` and `users` | Sent as three documents in order: `users` inserts, `orders` inserts and deletes, `users` deletes. |
| A later document fails | Earlier documents stay committed. `BatchError` exposes `results` (committed documents), `failed` (`{ table, indices, error }`), `notAttempted` (original indices never sent), and `code`. `failed.index` is the original index of the operation the server refused, from `extensions.actionIndex`; it is absent when the server names no action (see [Which action failed](/BifrostQL/guides/mutations/#which-action-failed)). A dropped connection cannot tell whether the in-flight document committed. |
| An `update` or `delete` matches no row | Adds `0` to `affected` and does not fail. |
| Tracking progress with `onProgress` or `getProgress()` | `completed` and `failed` count operations, moving one whole document at a time (`documents` and `documentsSettled` track documents). A single-table batch jumps from `0` to `total` in one step. |
| Document exceeds `batch-max-size` (default `100`) | The server refuses the document whole. The hook does not split it, because splitting would create multiple transactions; raise `batch-max-size` on tables that take bulk writes. |
| Duplicate keys in one document | Server `batch-duplicate-policy` applies: multiple updates or deletes on one key collapse to their net effect or are refused. An `upsert` sharing a key with an `update`, `delete`, or another `upsert` is always refused (use delete-then-insert instead of delete-then-upsert). |
| Ordering within a verb, or delete-then-insert replace | Tables run in the order first mentioned for each verb (list parents before children for inserts, children before parents for deletes). A `delete` followed by an `insert` or `upsert` on the same table preserves your input order across the entire batch so the replace is not inverted (`[insert x, delete y, insert y]` stays in order on both server paths). |
| Missing `id`/`key` on `update`/`delete`, or empty columns | Throws a plain `Error` naming the operation index before sending any document. |

## Validate before sending

The server publishes each column's effective validation rules in `_dbSchema` (`required`, `minLength`, `maxLength`, `min`, `max`, `step`, `pattern`, `patternMessage`, `precision`, `scale`, `enumValues`, `inputType`), derived from the column's [validation metadata](/BifrostQL/concepts/computed-columns-and-validation/) and its database type. `@bifrostql/react` checks a row against those rules before it is sent and words each refusal the way the server's write validation words it, so a field shows the same sentence before submit as the server would answer after it.

`validateRow(rules, row, mode)` serves any form. `usePolicy(table).rules` holds the table's rules (read in the same `_dbSchema` request as the policy flags):

```tsx
import { usePolicy, validateRow } from '@bifrostql/react';

function ContactForm({ draft }: { draft: Record<string, unknown> }) {
  const { rules } = usePolicy('contacts');
  const errors = validateRow(rules, draft, 'insert');
  // [{ field: 'name', message: 'name is required.', code: 'BIFROST_EXECUTION_ERROR' },
  //  { field: 'age', message: 'age must be at least 18.', code: 'BIFROST_EXECUTION_ERROR' }]
  const errorFor = (field: string) => errors.find((e) => e.field === field)?.message;
  // ...render each input with errorFor(field)
}
```

- **Insert vs update.** `required` follows the server. On `'insert'` (the default) a required field must be sent and not blank. On `'update'` it is checked only when the row sends it, so a partial update never has to repeat untouched required fields. A field the row does not send is not checked otherwise, and a column the caller cannot see is left to the server.
- **Messages and codes.** Each refusal is `{ field, message, code }`: `field` is the GraphQL field name, `message` the server's sentence (`email must be a valid email address.`, `amount must have at most 5 digits before the decimal point.`), and `code` the `extensions.code` the server would answer with: `INVALID_VALUE` for refusals derived from the column type (unparseable date, integer out of range, too many digits), `BIFROST_EXECUTION_ERROR` for declared rules. `validateField(column, value)` checks one value.
- **The server stays the authority.** A rule the client cannot evaluate (a pattern JavaScript cannot compile) is left to the server, and a custom `validation-plugin` runs only on the server.

The write hooks run the same check when you pass `validate`. A row that breaks a rule is not sent; the call rejects with a `BifrostValidationError`:

```tsx
import {
  BifrostGraphQLError,
  buildInsertMutation,
  useBifrostBatch,
  useBifrostDiff,
  useBifrostMutation,
} from '@bifrostql/react';

const insert = useBifrostMutation(buildInsertMutation('contacts'), {
  validate: { table: 'contacts', mode: 'insert' }, // checks variables.detail
});
const save = useBifrostDiff({ table: 'contacts', idField: 'id', validate: true });
const batch = useBifrostBatch({ validate: true });

try {
  await insert.mutateAsync({ detail: draft });
} catch (error) {
  if (error instanceof BifrostGraphQLError) {
    // A client-side refusal, or a server one the schema ties to fields.
    setFieldErrors(error.fieldErrors); // [{ field, message, code }]
  }
}
```

| Hook | Option | Checks |
|------|--------|--------|
| `useBifrostMutation` | `validate: { table, mode, variable?, identity? }` | `variables[variable ?? 'detail']` as `mode`. `table` is a GraphQL table name or rules you already hold. Use `mode: 'update'` for an upsert. |
| `useBifrostDiff` | `validate: true` or rules, `identity` | The update it sends (changed fields plus key) as an update. |
| `useBifrostBatch` | `validate: true` or `{ [table]: rules }`, `identity` | Every row before anything is sent: inserts as inserts, updates and upserts as updates. One bad row refuses the whole batch with nothing written, and each field error carries the operation's `index` and `table`. |
| `useBifrostTable` / `BifrostTable` | `validateSchema` (default `true`) | Each changed cell, as an update of that field, after the column's own `validate`. The error shows on the cell and the row is not saved. |

With `true` or a table name, the rules are read from `_dbSchema` once per table and `identity`, under the same cache entry `usePolicy(table, { identity })` uses, so a screen that already shows the policy sends no extra request. If that read fails, or the table is not projected for the caller, the write goes to the server unchecked; the server enforces the same rules either way.

A `BifrostValidationError` is a `BifrostGraphQLError` shaped like the server's refusal of the same write: one error whose `message` joins every refusal with `"; "`, as the server does, and whose `code` is `INVALID_VALUE` when every refusal is type-derived, else `BIFROST_EXECUTION_ERROR`. One error path handles both. `fieldErrors` adds each refusal with its field. Nothing was sent, so `useBifrostMutation` keeps the `Idempotency-Key` of an earlier unanswered call for the retry.

Every `BifrostGraphQLError` has `fieldErrors`. From the server it lists each field of an error that carries `extensions.columns`, which a constraint refusal does when its table's [`constraint-messages`](/BifrostQL/guides/mutations/#wording-a-constraint-refusal) lists columns for it: `{ field, message, code }` with the server's sentence and code (`CONFLICT`, `FOREIGN_KEY_VIOLATION`, `CHECK_VIOLATION`, `EXCLUSION_VIOLATION`). It is empty when no error names a field. In a batch, `BatchError.failed.index` says which operation it was.

Two details differ from the server's write path:

- `_dbSchema`'s `required` is also `true` for a `NOT NULL` column with no default. The client refuses a blank value for it; the server refuses a missing value (the insert input type requires it) and `null` (the database does), but would store an empty string.
- `_dbSchema` does not say when a table or column sets `server-validation: off`, so the client still checks its rules. Omit `validate`, or pass `validateSchema: false`, for such a table.

## Handle errors

When the server returns GraphQL errors, hooks reject with a `BifrostGraphQLError`. Inspect `error.code` (from `extensions.code`) instead of matching message text:

```tsx
import {
  BatchError,
  BifrostGraphQLError,
  buildUpdateMutation,
  useBifrostBatch,
  useBifrostMutation,
} from '@bifrostql/react';

function UserEditor() {
  const updateUser = useBifrostMutation(buildUpdateMutation('users'), {
    onError: (error) => {
      if (error instanceof BifrostGraphQLError && error.code === 'CONFLICT') {
        alert('Another edit conflicted with this row. Reload and try again.');
      }
    },
  });

  const batch = useBifrostBatch();

  async function saveBatch() {
    try {
      await batch.mutateAsync([
        { type: 'update', table: 'users', id: 1, data: { name: 'Alice' } },
      ]);
    } catch (error) {
      if (error instanceof BatchError && error.code === 'ACCESS_DENIED') {
        alert('You do not have permission to update users.');
      }
    }
  }

  return (
    <>
      <button onClick={() => updateUser.mutate({ detail: { id: 1, name: 'Alice' } })}>
        Save user
      </button>
      <button onClick={saveBatch}>Save batch</button>
    </>
  );
}
```

- `code` is the first entry's `extensions.code` that has one. `ACCESS_DENIED`, `CONFLICT`, and `PENDING_APPROVAL` come from the engine (see [Error codes](/BifrostQL/reference/graphql-api/#error-codes)), and a [server operation](/BifrostQL/guides/server-operations/) can set its own. Field execution errors with no explicit code carry `BIFROST_EXECUTION_ERROR`.
- `errors` holds every error entry returned by the server (`message`, `path`, `locations`, `extensions`). `message` joins their messages with `"; "`.
- `data` is the answer's `data` when the server sent some with the errors (a partial success: the fields that did resolve), else `undefined`.
- The same `BifrostGraphQLError` reaches `onError`, the hook `error` property (`useBifrost`, `useBifrostQuery`, `useBifrostInfinite`, `useBifrostMutation`), and `executeGraphQL`. On a `BatchError`, it is available at `failed.error` and its code is forwarded to `error.code`.

Three failures carry no `code`:

- **`BifrostAuthError`** triggers the [session flow](/BifrostQL/guides/react-native/) (`refreshToken` / `onSessionExpired`) and has no `code`:
  - Raised on HTTP `401` or on a GraphQL error whose `extensions.code` is `UNAUTHENTICATED` or `UNAUTHORIZED`.
  - Any GraphQL error carrying another `extensions.code` stays a `BifrostGraphQLError` regardless of message text (so a server operation returning `NOT_TIMER_OWNER` with "You are unauthorized…" does not log the user out).
  - A GraphQL error is never judged by its message. An error with no `extensions.code` (request-setup errors such as an unknown profile or a missing connection, see [Request Profiles errors](/BifrostQL/guides/profiles/#errors), or an answer over a transport that carries no codes) stays a `BifrostGraphQLError`.
  - Errors raised while executing a field carry a code (`BIFROST_EXECUTION_ERROR` by default), so a server operation that requires re-authentication must set `ErrorCode = "UNAUTHENTICATED"`. A custom [`transport`](#custom-transport) signals an expired session with `status: 401`.
- **A non-2xx HTTP response** (other than `401`) throws a plain `Error` naming the status (`BifrostQL request failed: HTTP 403 Forbidden`), such as HTTP `400` or `403` from the endpoint.
- **Client-raised errors**, such as a `useBifrostDiff` conflict or a malformed batch operation, throw plain `Error` instances. The exception is a refusal by [`validate`](#validate-before-sending): a `BifrostValidationError`, which does carry the server's `code`.

## Read server permissions with `usePolicy`

`usePolicy(tableGraphQlName?, { identity?, enabled? })` fetches the caller's `_grants` and, when a table name is given, that table's `allowedActions` and per-column `readable`/`writable` flags from `_dbSchema`.

- The query is cached per `identity` with `staleTime: Infinity`; it refetches only when `identity` changes or you call `refresh()`. Omit `identity` for anonymous callers.
- While loading, on error, or for a table the server does not project, `can()`, `readable()`, and `writable()` all return `false`, and `rules` is `undefined`.
- `rules` holds the table's per-column validation rules from the same request, for [`validateRow`](#validate-before-sending).

```tsx
import { usePolicy } from '@bifrostql/react';

function MemberToolbar({ userId }: { userId: string }) {
  const policy = usePolicy('members', { identity: userId });

  return (
    <div>
      {policy.can('create') && <button>New member</button>}
      {policy.writable('role') && <button>Change roles</button>}
    </div>
  );
}
```

## Build tables with `useBifrostTable` and `BifrostTable`

`useBifrostTable` manages table state without rendering markup: sorting, multi-column filtering, pagination, row selection, expandable rows, column visibility and order, URL sync (`urlSync`, on by default; pass `urlSync: false` to turn it off), client `computed` columns, and `count`/`sum`/`avg`/`min`/`max` aggregates. Use it with your own markup, or render the pre-built `BifrostTable` component (theming, inline editing, CSV export, row actions, grouping, a selection column, server-side search).

Key options: `table`, `columns`, `fields` (defaults to non-computed column fields), `rowKey` (defaults to `'id'`; pass every column in key order such as `['order_id', 'line_no']` for composite primary keys; a `rowKey` you pass is always selected, even when no column shows it, while the `'id'` default is selected only when a column or `fields` names it), `pagination` (`{ pageSize: 25, pageSizeOptions }`), `defaultSort`, `defaultFilter`, `filter` (controlled), `multiSort` (default `false`), `urlSync`, `editable` (default `'auto'`), `identity`, `validateSchema` (default `true`), `onRowUpdate`, `onBatchSave`, `aggregates`, `expandable`, and `childQuery`.

```tsx
import { useBifrostTable } from '@bifrostql/react';

interface OrderLine {
  order_id: number;
  line_no: number;
  sku: string;
  quantity: number;
}

function OrderLinesGrid() {
  const table = useBifrostTable<OrderLine>({
    table: 'order_lines',
    rowKey: ['order_id', 'line_no'],
    // The key columns are not display columns here, so select them explicitly.
    fields: ['order_id', 'line_no', 'sku', 'quantity'],
    columns: [
      { field: 'sku', header: 'SKU', sortable: true, filterable: true },
      { field: 'quantity', header: 'Qty', sortable: true },
    ],
    pagination: { pageSize: 25 },
    defaultSort: [{ field: 'line_no', direction: 'asc' }],
  });

  if (table.loading) return <div>Loading…</div>;
  if (table.error) return <div>{table.error.message}</div>;

  return (
    <div>
      <p>
        Showing {table.data.length} of {table.totalRows ?? 0}
      </p>
      <button onClick={() => table.sorting.toggleSort('sku')}>Sort by SKU</button>
      <button onClick={table.pagination.nextPage}>Next page</button>
    </div>
  );
}
```

### Columns from a related table

`fields`, `columns[].field` and `groupBy.field` take dotted selection paths. `client.name` selects `client { name }` through the relation, and `_can.update` selects the row's own capability flag; the cell, the group row, `renderCell`'s `value` and exports read the nested value.

```tsx
<BifrostTable
  table="projects"
  fields={['id', 'name', 'client.name', '_can.update']}
  columns={[
    { field: 'name', header: 'Project', sortable: true },
    { field: 'client.name', header: 'Client', sortable: true },
  ]}
  defaultSort={[
    { field: 'client.name', direction: 'asc' },
    { field: 'name', direction: 'asc' },
  ]}
  groupBy={{ field: 'client.name' }}
/>
```

Every segment of a path must be a GraphQL name, so a path can never add text of its own to the query. A nested column is read-only.

A `sortable` nested column one level deep sorts on the server when its first segment is a to-one link: `client.name` is sent as the sort member `client__name_asc`. The table reads the table's sort enum once (`__type(name: "<Table>SortEnum")`, through introspection) and offers the sort button only when the member is there, so it is absent for a collection (`orders.total`), a column the parent does not publish, or while the enum is being read. A deeper path (`client.owner.name`) is never sortable. A `defaultSort` or a URL or stored sort on a dotted column the enum lacks is left out of the query rather than sent. `sorting.canSort(field)` tells a custom header the same thing. If that read fails (introspection disabled, say), no nested column is sortable: sort by the foreign key (`client_id`) instead. `useBifrostQuery` and `buildGraphqlQuery` accept a one-level `sort` field the same way, unchecked, and refuse a deeper one.

A `defaultSort` entry may also name a dotted sort member that no column shows. `pins.exists` is sent as `pins__exists`, the server's [to-many existence member](/BifrostQL/guides/queries/#sorting-by-whether-a-related-row-exists): 1 when the row has a related `pins` row the caller can read. After the group field it orders rows within each group, so a list grouped by client shows the caller's pinned projects first in each client:

```tsx
<BifrostTable
  table="projects"
  columns={[
    { field: 'name', header: 'Project', sortable: true },
    { field: 'clients.name', header: 'Client', sortable: true },
  ]}
  groupBy={{ field: 'clients.name' }}
  defaultSort={[
    { field: 'clients.name', direction: 'asc' },
    { field: 'pins.exists', direction: 'desc' },
    { field: 'name', direction: 'asc' },
  ]}
/>
```

The member is checked against the sort enum like a dotted column, and left out of the query if the enum lacks it. It is part of the sort state like any other entry, so a header click that replaces the sort drops it; use `multiSort` to keep it.

### Editing follows the server's policy

Both `useBifrostTable` and `BifrostTable` read the table's `_dbSchema` projection for the caller (the same document `usePolicy` reads, fetched once per `identity` and shared through the query cache) and shape themselves from it:

- `editable` defaults to `'auto'`: the table takes edits only when the projection's `allowedActions` includes `update` **and** a write handler is wired (`onRowUpdate` on the component; `onRowUpdate` or `onBatchSave` on the hook). Pass `true` to assert editing — the component still throws without `onRowUpdate` — or `false` to switch it off; `false` wins over any projection.
- A column takes an editor only when the projection marks it `writable`. A column config's `editable: true` opts a column in, but cannot grant what the server withholds.
- A column projected `readable: false` renders its cell as `—`, so a withheld value never reads as a null.
- A changed cell is checked against the column's `_dbSchema` rules from the same projection before it is saved (`validateSchema`, default `true`). A cell that breaks one keeps its editor open with the server's sentence under it (`BifrostTable` renders it with `role="alert"`; the hook exposes it as `editing.getCellError(rowKey, field)`), and the row is not sent. See [Validate before sending](#validate-before-sending).
- A row carrying `_can { update delete }` follows its own answer; a row without it inherits the table's. Row actions declare the capability they need with `permission: 'update' | 'delete'` and render only where it holds; an action without `permission` always renders. Beyond policy, `visible: (row) => boolean` leaves an action off rows it does not apply to, and `disabled: (row) => string | false` shows it disabled with the returned reason as its `title` and accessible description (it stays focusable, marked `aria-disabled`, and a click does nothing). Both apply inline and in `rowActionsMenu`.
- If the policy document fails to load, the table renders read-only and `BifrostTable` shows the error above the rows. The hook exposes the projection as `policy`, plus `rowCan(row, action)` and `isColumnMasked(field)` for a custom UI.

```tsx
<BifrostTable
  table="members"
  columns={columns}
  identity={session.userId}
  onRowUpdate={async (row, changes) => {
    await update.mutateAsync({ detail: { id: row.id, ...changes } });
  }}
  rowActions={[
    { label: 'Delete', permission: 'delete', onClick: remove },
    { label: 'View', onClick: open },
  ]}
/>
```

### Group, select, menus and default expansion

`BifrostTable` takes four layout props, each styled by its own `TableTheme` key:

| Prop | What it renders | Theme keys |
|---|---|---|
| `groupBy={{ field, renderGroup? }}` | A full-width group row each time `field`'s value changes from the row before. `renderGroup(value, rows)` receives the group value and the run of rows it heads on this page; it defaults to the value. Rows are not reordered, so sort by the field (`defaultSort`) for one group per value. A dotted `field` must go through to-one relations only: a path through a to-many relation (`contacts.name`) has a list per row, not one value, and throws. | `groupRow` |
| `selectable` | A checkbox column first, with a select-all checkbox for the page (indeterminate when only some rows are checked). The selection is `useBifrostTable`'s `selection`: it survives paging and sorting, and is cleared whenever a filter (column, compound or the controlled `filter`) or the search term changes, so a bulk action never reaches rows the current filter hides. `renderToolbar` receives `selectedRows` and `clearSelection` for bulk actions. | `selectCell` |
| `rowActionsMenu` | Each row's `rowActions` in one dropdown instead of inline buttons. `true` labels the button "Actions"; `{ label }` changes it. It is a menu button: opening it moves focus to the first item, the arrow keys, Home and End move between items, and a choice or Escape closes it and returns focus to the button; a click outside closes it too. | `actionMenu`, `actionMenuItem` |
| `defaultExpanded` | Every row's child rows open when the row first loads, fetched through `childQuery`. Implies `expandable`. A row the user collapses stays collapsed when the data refetches. | (existing expansion keys) |

```tsx
<BifrostTable
  table="orders"
  columns={columns}
  defaultSort={[{ field: 'status', direction: 'asc' }]}
  groupBy={{ field: 'status', renderGroup: (status, rows) => `${status} (${rows.length})` }}
  selectable
  rowActionsMenu
  rowActions={[
    {
      label: 'Cancel',
      permission: 'update',
      visible: (order) => order.status !== 'cancelled',
      disabled: (order) => (order.shipped ? 'Already shipped' : false),
      onClick: cancel,
    },
  ]}
  renderToolbar={({ selectedRows, clearSelection }) => (
    <button disabled={selectedRows.length === 0} onClick={() => archive(selectedRows).then(clearSelection)}>
      Archive {selectedRows.length}
    </button>
  )}
/>
```

### Accessibility

`BifrostTable` targets WCAG 2.2 AA. The table has a visually hidden caption and scrolls sideways inside its own focusable region rather than widening the page; a polite status region announces "Loading rows" and then the rows shown after each read; pagination is a `<nav>` landmark; only a sortable column carries `aria-sort`; every control is at least 24 x 24 px; and a clickable row or an editable cell answers Enter as well as the mouse. The default themes meet AA contrast in light and dark.

Three optional props shape the text it gives assistive technology:

| Prop | Default | Use |
|---|---|---|
| `tableLabel` | "`<table>` data table" | The caption, which also names the scroll region and the pagination landmark. Give each table on a page its own. |
| `rowLabel(row)` | The first data column's text, else the row key | The row's name in its controls: "Select Alice", "Expand Alice", "Actions for Alice". |
| `labels` | `DEFAULT_TABLE_LABELS` (English) | Any string from `TableLabels`, to reword or translate it, such as ``{ selectRow: (name) => `Choisir ${name}` }``. |

A column drawn with no heading (`header: ''`, for a bar or an icon) still has a column header, visually hidden, so a screen reader names it. Give it words with `headerLabel`: `{ field: 'project_budget_status.percent_used', header: '', headerLabel: 'Budget used' }`. Without one the hidden heading is the field path, which is no name for a person. A nonempty `header` is drawn and names the column; `headerLabel` is then unused. `ColumnSelector` lists such a column by its `headerLabel` too.

A custom `editorComponent` receives `errorId` while its cell has a validation error: set it as the control's `aria-describedby`, with `aria-invalid`, so the error is announced with the field. A theme built with `createBifrostTheme` keeps text at 4.5:1 only if your tokens do; `inputBorderColor` is the border of text inputs, which needs 3:1 against the background.

### Columns the page shows and hides

`BifrostTable` draws every column in `columns` unless the page says otherwise. A page with its own columns menu, or a stored choice per person, passes the fields to draw as `visibleColumns` and takes changes from `onVisibleColumnsChange`:

```tsx
const [shown, setShown] = useStoredColumns('projects', ['name', 'client.name', 'status']);

<BifrostTable
  table="projects"
  columns={columns}
  visibleColumns={shown}
  onVisibleColumnsChange={setShown}
  renderToolbar={({ visibleColumns, setVisibleColumns }) => (
    <ColumnsMenu columns={columns} shown={visibleColumns} onChange={setVisibleColumns} />
  )}
/>
```

- **Drawn and selected.** A column `visibleColumns` does not name is drawn nowhere (no header, no cells, not in a CSV export) and what only it reads is not selected, so a hidden column costs no read. A field a client-side operation reads (`clientSideSort`, `clientSideFilter` and its compound filter, `groupBy`, `aggregates`) stays selected while the operation needs it, without being shown. Naming a column again selects it again; until that read answers, the table shows its loading state rather than the earlier rows, which lack the field. A computed column reads only what is selected; list a field in `fields` to keep it selected regardless.
- **State kept.** A hidden column's sort and filter stay in force, as they would for a column the page has not drawn yet.
- **Controlled.** The table draws the list the page passes, in `columns` order whatever order the list is in. `renderToolbar` receives that list as `visibleColumns`; its `setVisibleColumns(fields)` calls `onVisibleColumnsChange` with the fields in `columns` order, and nothing changes until the page passes the new list back. Each action starts from the list the page last passed, so change several columns at once with one `setVisibleColumns` call: of two `hideColumn` calls in one event, only the second is kept.
- **Without the prop**, the table keeps visibility itself: every column starts drawn, `setVisibleColumns` changes it, and `onVisibleColumnsChange` reports each change once it is drawn. A column hidden this way is still selected.

With the hook, the same options are `useBifrostTable({ visibleColumns, onVisibleColumnsChange })`, and `columnManagement` (`visibleColumns`, `toggleColumn`, `showColumn`, `hideColumn`, `showAllColumns`, `setVisibleColumns`, presets) asks through `onVisibleColumnsChange` instead of changing its own state.

### Expanded rows and child queries

`expandable` adds a toggle column; `childQuery={{ table, fields, childFilterField, parentKeyField? }}` reads an expanded row's child rows from another table, matching `childFilterField` (the child's foreign key column or columns) to `parentKeyField` (defaults to `rowKey`). A composite key lists every column on both sides, in the same order.

`renderExpandedRow(row, child)` renders the expanded row. `child` is `{ data, loading, error, truncated }`, where `data` is the child rows (`null` until they arrive). Without `renderExpandedRow`, a `childQuery` table lists the child rows in a nested table with one column per `childQuery.fields` entry. With the hook, read the same state from `expansion.getChildData(rowId)`.

Child reads live in the query cache, keyed like every other bifrost read. They refresh whenever the parent rows arrive again (`refetch`, a filter or page change, an invalidation of the parent table) and whenever a write invalidates the child table, for example a `useBifrostMutation(buildUpdateMutation('orders'), { invalidateQueries: ['orders'] })`. Expanding a row whose read failed tries it again; `expansion.clearChildCache(rowId?)` forgets a row's read, or every read.

When many rows open at once (`defaultExpanded`, Expand All, or `expansion.fetchChildDataForRows(rows)` with the hook), the children of the whole page come from one read, `childFilterField: { _in: [keys] }` (an OR of key equalities for a composite key), split by key in the client. The child key columns are always selected for that, whatever `fields` lists.

- **Row ceiling.** Every child read asks for one row past `childQuery.limit` (default 1000; the server's `max-query-rows` also caps it). A batch that gets the extra row, or whose `total` is larger than what came back, may have dropped some parent's children, so each of its parents is read on its own instead. A single parent that still has more children than the limit shows its first `limit` with `child.truncated` set; `BifrostTable` says so under the rows.

```tsx
<BifrostTable
  table="clients"
  columns={columns}
  childQuery={{ table: 'orders', fields: ['id', 'total'], childFilterField: 'client_id' }}
  renderExpandedRow={(client, orders) => (
    <OrderList client={client} orders={orders.data ?? []} />
  )}
/>
```

### Search, including a related table

`searchFields` matches the search term against the table's own columns (`_contains`, any of them) on the server. `searchVia` also matches it against a child table and keeps the rows that a matching child row points to. Either one shows a search input in `BifrostTable`'s toolbar (theme key `searchInput`); with the hook, call `search.setSearch(term)`. The term is debounced (`searchDebounceMs`, default 300) and a new term returns the table to its first page. With `urlSync` on (the default), the term is kept in the URL as `<prefix>_search` (`table_search` unless you set a `prefix`): the table reads it on mount, so a reload or a shared link reopens the same search on the page the URL names, and `BifrostTable`'s input shows it. With `urlSync: false` the URL is neither read nor written.

```tsx
// Find a client by its own name, or by any of its contacts' names or emails.
<BifrostTable
  table="clients"
  columns={columns}
  rowKey="client_no"
  searchFields={['name']}
  searchVia={{ table: 'contacts', fields: ['name', 'email'], key: 'client_id' }}
/>
```

For each term, the table first reads the child table's `key` column for the rows matching `fields`, then filters itself with

```js
// The $filter variable of the table read
{ or: [{ name: { _contains: "ann" } }, { client_no: { _in: [7, 3] } }] }
```

Both branches are plain column filters, so the whole search runs on the server and paging and `totalRows` stay correct.

- **Parent key.** The `_in` branch filters the table's `rowKey`, whatever it is named (`client_no` above, not `id`). A composite `rowKey` cannot be matched by one child column, so `searchVia` throws at render unless you name a single parent column with `parentKey` (for example a unique `client_uid` that the child's `key` refers to). It never falls back to the first column of the key.
- **Keys.** The child keys are de-duplicated and nulls are dropped. When no child row matches, the `_in` branch is left out; an empty `_in: []` is never sent. With no `searchFields` and no child match, the search matches no rows.
- **Truncation.** The child read selects only `key` and asks for `limit + 1` rows (`limit` defaults to 1000; the server's `max-query-rows` ceiling also caps it). If the extra row comes back, or the server counts more matches than it returned, `search.truncated` is `true`: some rows that match only through a child may be missing. `BifrostTable` then shows "Too many related matches" in the toolbar (theme key `searchNotice`), and `renderToolbar` receives it as `search.truncated`.
- **Stale answers.** Each term is its own query, so a slow answer for an older term never replaces a newer one: a read whose term is no longer current is aborted. While the child read for a new term is in flight, the table keeps showing the previous search, so the own-field half and the child half of the filter always describe the same term.
- **Errors.** If the child read fails, the table searches its own fields only and exposes the error as `search.viaError` (`search.error` in `renderToolbar`); `BifrostTable` says so in the toolbar. The same holds when a child read that had answered fails on a later refetch (window focus, a refetch after a write): the list stays on screen with the notice, and the next good answer is taken again.
- The search filter always goes to the server, even with `clientSideFilter` on, because the child keys exist only there. It is combined with the table's other filters by `and`.

A `searchFields` entry can also name a column of the row's parent through one to-one link, as `link.column`:

```tsx
// Find a project by its name, its code, or its client's name.
<BifrostTable table="projects" columns={columns} searchFields={['name', 'code', 'clients.name']} />
```

```js
// The $filter variable of the table read for "acme"
{ or: [
  { name: { _contains: "acme" } },
  { code: { _contains: "acme" } },
  { clients: { name: { _contains: "acme" } } },
] }
```

`link` is the to-one link's field (the one you select and filter by), which can differ from the parent table's name. The parent's own row rules apply on the server: a project whose client the caller cannot read does not match through it.

- **To-one only.** The table reads its links once from `_dbSchema` (`singleJoins`, `multiJoins`) and throws at render, naming the field, when a dotted entry goes through a to-many link (`contacts.name`; use `searchVia` for a child table), a composite-key link, or a name that is not a link of the table. A path through two links (`clients.region.name`) or a segment that is not a GraphQL name throws before any request.
- **Waiting for the links.** Until that read answers, no search is sent. If it fails, or the table is not in the caller's `_dbSchema`, the nested filter goes out unchecked and the server refuses a link it cannot filter through.
- A dotted entry composes with `searchVia`: the `_in` branch is ORed with it like any other field.

### Export

`useBifrostTable`'s `export` writes the visible columns, in their current order, as CSV (`exportCsv`), a tab-separated `.xls` (`exportExcel`), JSON (`exportJson`) or tab-separated text on the clipboard (`copyToClipboard`). `export.formatters` (`{ [field]: (value, field, row) => string }`) renders a column's cells; `export.filename` names the file. `BifrostTable` shows an Export CSV button with `exportable`.

Without an argument an export writes the loaded page. `exportCsv(true)` (likewise `exportExcel`, `exportJson`, `copyToClipboard` and `downloadFile(format, true)`) first reads every row the table's current query matches, in one request without paging, and writes those. `export.fetchAll()` returns the same rows for an export of your own. Each resolves to what it wrote:

```tsx
const { rows, truncated } = await table.export.exportCsv(true);
if (truncated) toast(`Exported the first ${rows} rows; narrow the filter for the rest.`);
```

- **Row ceiling.** The read asks for one row past `export.maxRows` (default 10000). If that row comes back, or the server's `max-query-rows` ceiling returned fewer rows than its `total`, the export holds the first `maxRows` rows and `truncated` is `true`; rows are never dropped without saying so.
- **Same query.** `table.serverQuery` is `{ filter, sort, fields }`, the query the table sends for its rows minus paging: column and compound filters, the controlled `filter`, and the search, including `searchVia`'s `_in` branch. Computed columns are filled in on the exported rows, and `clientSideFilter` / `clientSideSort`, which are not in `serverQuery`, are applied to them. `BifrostTable`'s `renderToolbar` receives it as `query`, with `exportAll()`, which writes every row as CSV the way the Export CSV button writes the page.

A spreadsheet runs a cell that starts with `=`, `+`, `-` or `@` as a formula. Every CSV and tab-separated export therefore prefixes such a cell, and one starting with a tab or a carriage return, with `'` (the OWASP CSV-injection guidance), headers included; a plain number such as `-5` is left as it is. `rowsToCsv(rows, fields, headers, formatters?)`, `triggerDownload(content, filename, mimeType)` and `neutralizeFormula(text)` are exported for exports you build yourself.

## A ready-made editor

If you want a pre-built admin UI instead of assembling screens from hooks, use the [Embeddable Data Editor](/BifrostQL/guides/embedded-editor/), which renders a schema-driven CRUD interface from a single `<Editor>` component.

## Related

- [GraphQL Filtering, Sorting, and Paging](/BifrostQL/guides/queries/)
- [GraphQL Insert, Update, Upsert, Delete](/BifrostQL/guides/mutations/)
- [GraphQL API Contract](/BifrostQL/reference/graphql-api/)
- [Bulk Batch Performance](/BifrostQL/reference/bulk-batch-performance/)
- [Server Operations](/BifrostQL/guides/server-operations/)
- [React Native Client Support](/BifrostQL/guides/react-native/)
- [Embeddable Data Editor](/BifrostQL/guides/embedded-editor/)
