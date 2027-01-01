---
title: "Using BifrostQL with React Native (@bifrostql/react)"
description: "Query and mutate a BifrostQL API from React Native with @bifrostql/react, expo-secure-store tokens, auth refresh, Hermes crypto keys, and mobile limits."
---

Suppose you serve a BifrostQL GraphQL API over your SQL database and want an iOS or Android app for those tables. `@bifrostql/react` gives you the same query and mutation hooks you'd use on the web, while you render rows in native lists like `FlatList` or `SectionList`. For a browser app with the ready-made table and file helpers, start with [React Hooks and Tables](/BifrostQL/guides/react-hooks/).

Every code sample here passed a strict TypeScript check and bundled with `expo export` for Android and iOS. Five hooks (`useBifrostQuery`, `useBifrostTable`, `useBifrostMutation`, `useBifrostBatch`, and `useBifrostDiff`) ran in Node against a live host with bearer sign-in under a React Native-like global without DOM APIs or `crypto`; see the [compatibility table](#api-compatibility-on-react-native) for the rest. Nobody has run them on a phone or simulator yet, and the package's own tests run in Vitest with `jsdom`.

## Install

Start from a fresh Expo TypeScript app and install `@bifrostql/react`, `@tanstack/react-query`, and `expo-secure-store` (`SecureStore`, Expo's encrypted key-value store for tokens):

```bash
npx create-expo-app@latest shop --template blank-typescript
cd shop
npm install @bifrostql/react @tanstack/react-query --legacy-peer-deps
npx expo install expo-secure-store -- --legacy-peer-deps
```

`@bifrostql/react` requires `react` (`^18.0.0 || ^19.0.0`), `react-dom` (`^18.0.0 || ^19.0.0`), and `@tanstack/react-query` (`^5.0.0`) as peers. Without `--legacy-peer-deps`, npm stops with `ERESOLVE unable to resolve dependency tree` when it fetches the newest `react-dom` against Expo's pinned `react`.

This page describes releases after `0.4.1326`. If `npm ls @bifrostql/react` prints `0.4.1326`, the `0.4.1326` notes below apply.

## List customers with FlatList

These steps use `shop` from the [Quickstart](/BifrostQL/getting-started/). The sample has no sign-in screen and works from either starting point:

- **Local host without sign-in (`DisableAuth: true`):** You need no token. `getToken` returns `null`, no `Authorization` header goes out, and the app runs unchanged (local development only; see [Authentication](/BifrostQL/guides/authentication/) to enable sign-in).
- **Host with bearer sign-in:** Your app's own sign-in saves the bearer token with `await SecureStore.setItemAsync('access_token', token)`, and `getToken` reads it before each request.

Point `endpoint` at an address the phone can reach (`localhost` on a phone is the phone itself). iOS and Android block plain `http` by default, so use HTTPS or follow React Native's [Networking guide](https://reactnative.dev/docs/network).

Replace `App.tsx` to wrap the app in `QueryClientProvider` and `BifrostProvider`, read `'access_token'` via `SecureStore.getItemAsync` (`Promise<string | null>`), and render `customers` in a `FlatList`:

```tsx
import { FlatList, Text, View } from 'react-native';
import * as SecureStore from 'expo-secure-store';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import {
  BifrostAuthError,
  BifrostProvider,
  useBifrostQuery,
} from '@bifrostql/react';
import type { BifrostConfig } from '@bifrostql/react';

interface Customer {
  id: number;
  name: string;
}

const queryClient = new QueryClient();

const config: BifrostConfig = {
  endpoint: 'https://api.example.com/graphql',
  getToken: () => SecureStore.getItemAsync('access_token'),
};

function CustomerList() {
  const { data, isLoading, error } = useBifrostQuery<Customer[]>('customers', {
    fields: ['id', 'name'],
    sort: [{ field: 'name', direction: 'asc' }],
  });

  if (isLoading) return <Text>Loading...</Text>;
  if (error instanceof BifrostAuthError) {
    return <Text>Session expired. Sign in again.</Text>;
  }
  if (error) return <Text>{error.message}</Text>;

  return (
    <FlatList
      data={data ?? []}
      keyExtractor={(item) => String(item.id)}
      renderItem={({ item }) => (
        <View>
          <Text>{item.name}</Text>
        </View>
      )}
    />
  );
}

export default function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BifrostProvider config={config}>
        <CustomerList />
      </BifrostProvider>
    </QueryClientProvider>
  );
}
```

Run `npm start` from the `shop` app folder, or `npm run android` or `npm run ios` (iOS builds need a Mac).

`useBifrostQuery` sends `{ customers(sort: [name_asc]) { total data { id name } } }`, with an `Authorization` header when `getToken` returns a token, and unwraps `data`:

```json
[
  { "id": 1, "name": "Ada Park" },
  { "id": 2, "name": "Ben Ortiz" },
  { "id": 3, "name": "Chloe Webb" }
]
```

With sign-in on and a missing or expired `'access_token'`, the host answers HTTP `401` and the hook puts a `BifrostAuthError` (`BifrostQL request failed: HTTP 401 Unauthorized`) in `error`. That covers callers who never signed in as well as expired tokens, even though the sample text says the session expired. A GraphQL error the server answers with arrives as a `BifrostGraphQLError`, and a dropped connection arrives as a plain `TypeError`; `CustomerList` renders `error.message` for both.

## Insert a customer

Save this component in `AddCustomerButton.tsx` to add writes with `useBifrostMutation` and `buildInsertMutation`. Passing `invalidateQueries: ['customers']` marks `customers` queries stale on success so `CustomerList` refetches:

```tsx
import { Button, Text, View } from 'react-native';
import { buildInsertMutation, useBifrostMutation } from '@bifrostql/react';

export function AddCustomerButton() {
  const insert = useBifrostMutation<
    { customers: number },
    { detail: { name: string; email: string } }
  >(buildInsertMutation('customers'), {
    invalidateQueries: ['customers'],
  });

  return (
    <View>
      <Button
        title="Add Dee"
        disabled={insert.isPending}
        onPress={() =>
          insert.mutate({ detail: { name: 'Dee', email: 'dee@example.com' } })
        }
      />
      {insert.error ? <Text>{insert.error.message}</Text> : null}
    </View>
  );
}
```

In `App.tsx`, add `import { AddCustomerButton } from './AddCustomerButton';` and render `<AddCustomerButton />` beside `<CustomerList />` inside `BifrostProvider`. Tapping it sends `mutation Insert($detail: Insert_customers) { customers(insert: $detail) }` with `{ "detail": { "name": "Dee", "email": "dee@example.com" } }`, an `Idempotency-Key` header, and an `Authorization` header when `getToken` returns a token. On the sample `shop` database, the host returned `{"customers": 4}` (the new key), and `customers` refetches so `Dee` appears.

## Refetch on focus and reconnect

TanStack Query's refetch on foreground and reconnect doesn't run on its own in React Native, because there are no browser `window` focus or `navigator.onLine` events. Install `expo-network`:

```bash
npx expo install expo-network -- --legacy-peer-deps
```

Save this file as `useRefetchOnFocus.tsx` to wire `AppState` to `focusManager.setFocused` and `expo-network` to `onlineManager` (NetInfo needs its own listener instead):

```tsx
import { useEffect } from 'react';
import { AppState, Platform } from 'react-native';
import type { AppStateStatus } from 'react-native';
import * as Network from 'expo-network';
import { focusManager, onlineManager } from '@tanstack/react-query';

onlineManager.setEventListener((setOnline) => {
  const subscription = Network.addNetworkStateListener((state) => {
    setOnline(!!state.isConnected);
  });
  return () => subscription.remove();
});

function onAppStateChange(status: AppStateStatus) {
  if (Platform.OS !== 'web') {
    focusManager.setFocused(status === 'active');
  }
}

export function useRefetchOnFocus() {
  useEffect(() => {
    const subscription = AppState.addEventListener('change', onAppStateChange);
    return () => subscription.remove();
  }, []);
}
```

Import `useRefetchOnFocus` at the top of `App.tsx` (`import { useRefetchOnFocus } from './useRefetchOnFocus';`), which registers `onlineManager` once at module load, and call `useRefetchOnFocus()` inside `App`.

## Session refresh and auth errors

Access tokens expire while an app stays open, so `BifrostConfig` provides `refreshToken` and `onSessionExpired`. Save this helper in `bifrostConfig.ts`:

```ts
import * as SecureStore from 'expo-secure-store';
import type { BifrostConfig } from '@bifrostql/react';

export function createBifrostConfig(
  requestNewToken: () => Promise<string>,
  goToLogin: () => void,
): BifrostConfig {
  const tokenStore = {
    get: () => SecureStore.getItemAsync('access_token'),
    refresh: async () => {
      const nextToken = await requestNewToken();
      await SecureStore.setItemAsync('access_token', nextToken);
      return nextToken;
    },
  };

  return {
    endpoint: 'https://api.example.com/graphql',
    getToken: () => tokenStore.get(),
    refreshToken: () => tokenStore.refresh(),
    onSessionExpired: (_error: Error) => goToLogin(),
  };
}
```

In `App.tsx`, add `import { createBifrostConfig } from './bifrostConfig';` and replace `const config` with `const config = createBifrostConfig(requestNewToken, goToLogin);`. `requestNewToken` calls your refresh endpoint, and `goToLogin` is a module-level function that opens sign-in (a component's navigation isn't reachable there).

Auth recovery runs only on HTTP (or [custom transport](/BifrostQL/guides/react-hooks/#custom-transport)) status `401`, or a GraphQL error whose `extensions.code` is `UNAUTHENTICATED` or `UNAUTHORIZED`. The transport never inspects error message text, so `{ "message": "unauthorized" }` without `extensions.code` produces a `BifrostGraphQLError` and skips both callbacks. `FORBIDDEN` and `ACCESS_DENIED` also produce a `BifrostGraphQLError`, even when their message says `unauthorized`.

Both callbacks are optional. When `refreshToken` resolves, the transport repeats the request once with the returned token, or calls `getToken()` again if `refreshToken` returns nothing. When that repeat succeeds with data, the caller never sees the `401`. An HTTP `200` whose GraphQL errors still carry an auth code counts as a failed repeat. When `refreshToken` isn't set, throws, or its repeat fails, the client creates a `BifrostAuthError` and passes it to `onSessionExpired` if set. Hooks return that error in `error` (`error instanceof BifrostAuthError`), while `executeGraphQL` and `mutateAsync` reject with it.

Under one `BifrostProvider`, auth recovery applies to reads and writes of all hooks:

- **Concurrent failures:** Requests refused together share one `refreshToken` call. If it succeeds, `onSessionExpired` never runs; if not, they share one `onSessionExpired` call.
- **In-flight requests:** A request sent before the refresh and refused after it reuses the new token.
- **Retries:** Once auth fails, refused reads aren't retried regardless of `retry`; other failures retry three times by default.
- **Later requests:** A later request starts a new refresh, so guard navigation in `onSessionExpired`.
- **Boundaries:** Two `BifrostProvider` instances don't share a refresh; direct `executeGraphQL` calls stay outside it.
- **On `0.4.1326`:** One expired session can call `refreshToken` and `onSessionExpired` up to four times per read.

## Idempotency keys

Mobile connections drop mid-request. If the server commits an insert and the reply is lost, retrying writes the row twice unless both ends deduplicate it. `useBifrostMutation` and `useBifrostClient().mutate` attach an `Idempotency-Key` header (a unique request ID) to every call, and enabling [operation ids](/BifrostQL/guides/mutations/#operation-ids) on the host records the first write and replays its result instead of inserting again. The header alone isn't enough: in our test against `customers` with operation ids off, retrying an insert for `Eli` resent the same key and wrote two rows (IDs `5` and `6`).

When a `useBifrostMutation` call fails without a GraphQL response (`TypeError: Network request failed` or a non-2xx HTTP status), that hook instance keeps and resends the same key until a GraphQL response arrives, `reset()` is called, or the component unmounts. `useBifrostBatch` and `useBifrostDiff` send no `Idempotency-Key`.

### Generating random keys on Hermes

Most apps can skip this step. Neither React Native's core setup nor Expo's runtime setup defines `globalThis.crypto` on Hermes (React Native's JavaScript engine) by default. `randomUuid()` builds each `Idempotency-Key` from `crypto.randomUUID()`, then `crypto.getRandomValues()`, and finally a unique but predictable ID from `Math.random` and a clock. Because the server scopes recorded operations by caller, that fallback is safe and no polyfill is required.

To generate unpredictable keys on Hermes, install `expo-crypto` and assign `randomUUID` at app startup (`expo-crypto`'s documentation doesn't promise to install `globalThis.crypto`):

```bash
npx expo install expo-crypto -- --legacy-peer-deps
```

```ts
import * as Crypto from 'expo-crypto';

if (typeof globalThis.crypto?.randomUUID !== 'function') {
  Object.assign(globalThis, {
    crypto: { ...globalThis.crypto, randomUUID: Crypto.randomUUID },
  });
}
```

If you prefer `react-native-get-random-values`, importing it at startup provides `crypto.getRandomValues`, which is enough for `randomUuid()`.

## Headless useBifrostTable

`useBifrostTable` manages sorting, filtering, paging, and search state without rendering HTML. It checks for `window.addEventListener` before adding its resize listener and turns URL sync off when `window` has no `location`, so sorting, filtering, paging, and search work with its defaults on React Native (just without a page address). On `0.4.1326`, pass `urlSync: false` to `useBifrostTable` or the hook throws `Cannot read properties of undefined (reading 'search')`.

```tsx
import { FlatList, Text } from 'react-native';
import { useBifrostTable } from '@bifrostql/react';

interface Order {
  id: number;
  status: string;
}

export function OrderList() {
  const table = useBifrostTable<Order>({
    table: 'orders',
    columns: [
      { field: 'id', header: 'Order' },
      { field: 'status', header: 'Status' },
    ],
  });

  if (table.loading) return <Text>Loading...</Text>;
  if (table.error) return <Text>{table.error.message}</Text>;

  return (
    <FlatList
      data={table.data}
      keyExtractor={(item) => String(item.id)}
      renderItem={({ item }) => <Text>#{item.id} {item.status}</Text>}
    />
  );
}
```

Against `shop` under a React Native-like global, `useBifrostTable` mounted and read the 5 rows in `orders`. Don't call `readFromUrl` or `writeToUrl`, and omit `localStorage` (it reads and writes `window.localStorage` for sort, filters, and presets).

To export rows on React Native, read them with `table.export.fetchAll()`, format them with `rowsToCsv(rows, fields, headers)`, and pass the CSV to your share or file module. Return `truncated` (`true` when more rows matched than were read):

```ts
import { rowsToCsv, type ExportState } from '@bifrostql/react';

export async function exportOrdersCsv(
  tableExport: ExportState,
  shareCsv: (csv: string) => Promise<void>,
): Promise<{ truncated: boolean }> {
  const { rows, truncated } = await tableExport.fetchAll();
  await shareCsv(rowsToCsv(rows, ['id', 'status'], ['Order', 'Status']));
  return { truncated };
}
```

Without a `document`, `export.exportCsv()`, `export.exportExcel()`, `export.exportJson()`, and `export.downloadFile()` reject with `Cannot write the export file: there is no document to download it with.`, and an all-pages export rejects before reading any page. `export.copyToClipboard()` rejects when `navigator.clipboard` is missing (a browser page on plain HTTP has none either), and the exported `triggerDownload` throws. On `0.4.1326`, `export.exportCsv()` resolves although no file is written, and `export.copyToClipboard()` resolves with `rows: 0`.

## API compatibility on React Native

| Area | API | Status | What to know |
| --- | --- | --- | --- |
| Provider | `BifrostProvider` | Works (Node test) | It uses a parent `QueryClientProvider`, a `queryClient` prop, or its own client; see [Session refresh](#session-refresh-and-auth-errors). |
| Direct client | `useBifrostClient`, `executeGraphQL` | Should work, not run | `useBifrostClient` uses the provider's transport and `executeGraphQL` sends with `fetch`; see [Session refresh](#session-refresh-and-auth-errors) and [Idempotency keys](#idempotency-keys). |
| Table query | `useBifrostQuery` | Works (Node test) | It unwraps `data` from the table response and returns request errors in `error`. |
| Other reads | `useBifrost`, `useBifrostInfinite`, `usePolicy` | Should work, not run | These hooks use the provider's transport; see [React Hooks and Tables](/BifrostQL/guides/react-hooks/) for their options. |
| Writes | `useBifrostMutation`, `useBifrostBatch`, `useBifrostDiff`, `buildInsertMutation` | Works (Node test) | These hooks send mutations; see [Idempotency keys](#idempotency-keys). |
| Helpers | Other query and mutation builders, diff engine, filter and sort serializers | Should work, not run | These helpers build GraphQL text, diff previews, and filter or sort arguments without browser APIs. |
| Headless table | `useBifrostTable` | Works (Node test) | It runs with its defaults; see [Headless useBifrostTable](#headless-usebifrosttable) for browser-only options to skip. |
| Table UI | `BifrostTable` and its parts | Browser only | These components render HTML DOM elements; use `FlatList` or `SectionList` instead. |
| File helpers | `uploadFile`, `fileContent` | Not tried | `uploadFile` skips `window.location` with an absolute `endpoint` (`0.4.1326` reads `window.location.href` anyway), and React Native provides `FileReader` for `fileContent`, though neither has run there. |
| Subscriptions | `useBifrostSubscription` | Not supported | This deprecated hook expects a GraphQL `Subscription` root, `graphql-transport-ws`, or SSE (`EventSource`, missing on React Native), none of which BifrostQL servers implement; poll with `refetchInterval` on `useBifrost` or `useBifrostQuery`. |

### Runtime, types, and bundling

The default HTTP transport uses only `fetch`, `AbortSignal`, and `JSON`, with no `window`, `localStorage`, or DOM dependencies. `getToken` accepts any sync or async function, so you can back it with `expo-secure-store`, memory, or another store. `@react-native-async-storage/async-storage` is a separate package and stores plain text, so keep bearer tokens in `expo-secure-store`.

Write TypeScript row interfaces like `Customer` by hand when installing from npm. `@bifrostql/codegen` isn't published to npm; it lives in the BifrostQL repository, runs in Node at build time, and emits plain TypeScript declarations that add nothing to your mobile bundle.

`@bifrostql/react` ships an ESM build (`dist/bifrost-react.js`) and a CommonJS build (`dist/bifrost-react.cjs`) behind its `exports` map. Metro (React Native's bundler) resolves the ESM build when exporting Hermes bytecode for Android and iOS.

## Related

- [React Hooks and Tables](/BifrostQL/guides/react-hooks/): the full hook API, batch mutations, and `BifrostGraphQLError` handling.
- [Authentication](/BifrostQL/guides/authentication/): local login, OIDC, and JWT bearer token setup on your host.
- [Mutations: Operation ids](/BifrostQL/guides/mutations/#operation-ids): server-side idempotency setup for `Idempotency-Key` retries.
- [Quickstart: SQL Database to GraphQL API](/BifrostQL/getting-started/): setup for the `shop` database and BifrostQL host used here.
