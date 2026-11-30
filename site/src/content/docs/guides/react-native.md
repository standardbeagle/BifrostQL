---
title: "Using BifrostQL with React Native (@bifrostql/react)"
description: "Use @bifrostql/react on React Native: fetch transport compatibility, token refresh, BifrostAuthError handling, crypto polyfills, and mobile caveats."
---

`@bifrostql/react` is an experimental client package (not consumed by the shipped BifrostQL desktop app; see [React Hooks & Components](/BifrostQL/guides/react-hooks/)). Its GraphQL transport, query hooks, generated types, and builder utilities run on React Native, with two setup caveats: `useBifrostMutation` requires a global `crypto.randomUUID()` polyfill on Hermes, and the pre-built `BifrostTable` component is browser-only.

## Install and setup

Install `@bifrostql/react` alongside `@tanstack/react-query`. Because `package.json` declares `react-dom` (`^18.0.0 || ^19.0.0`) as a peer dependency for its browser table components, pass `--legacy-peer-deps` with npm (or ignore the unmet `react-dom` peer warning in pnpm or yarn) when `react-dom` is not in your React Native project:

```bash
npm install @bifrostql/react @tanstack/react-query --legacy-peer-deps
```

Wrap your app with `QueryClientProvider` and `BifrostProvider`, then query tables with `useBifrostQuery`:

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

interface User {
  id: number;
  name: string;
  email: string;
}

const queryClient = new QueryClient();

const config: BifrostConfig = {
  endpoint: 'https://api.example.com/graphql',
  getToken: () => SecureStore.getItemAsync('access_token'),
};

function UserList() {
  const { data, isLoading, error } = useBifrostQuery<User[]>('users', {
    fields: ['id', 'name', 'email'],
    sort: [{ field: 'name', direction: 'asc' }],
    pagination: { limit: 25 },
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
          <Text>{item.email}</Text>
        </View>
      )}
    />
  );
}

export default function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BifrostProvider config={config}>
        <UserList />
      </BifrostProvider>
    </QueryClientProvider>
  );
}
```

## What works

### Transport

`executeGraphQL` — the function every hook calls to talk to the server — uses
only `fetch`, `AbortSignal`, and `JSON`. All three are part of the React Native
runtime, so there is no browser-only API on the transport path: no `window`,
no `localStorage`, no DOM access.

The same applies to `getToken` header injection on `BifrostConfig`. You supply
`getToken`, sync or async, and choose where the token is stored (React Native's
`AsyncStorage`, `expo-secure-store`, an in-memory store, or another store). The
transport never touches `localStorage` itself.

### Hooks and helpers

`BifrostProvider`, the TanStack Query hooks (`useBifrost`, `useBifrostQuery`,
`useBifrostInfinite`, `useBifrostMutation`, `useBifrostBatch`, `useBifrostDiff`,
`useBifrostTable`, `usePolicy`), the query/mutation builders, the diff engine,
and the filter/sort serializers have no DOM dependencies, subject to three
caveats on React Native:

- **`useBifrostMutation` requires `crypto.randomUUID()`.** Every mutation call
  generates an `Idempotency-Key` header via global `crypto.randomUUID()` with no
  built-in fallback. React Native's Hermes runtime does not provide
  `crypto.randomUUID()` by default, so install a polyfill (for example via
  `expo-crypto` or `react-native-get-random-values` with a UUID shim) at app
  startup before running mutations:

  ```ts
  import * as Crypto from 'expo-crypto';

  if (typeof globalThis.crypto?.randomUUID !== 'function') {
    Object.assign(globalThis, {
      crypto: { ...globalThis.crypto, randomUUID: Crypto.randomUUID },
    });
  }
  ```

  If a mutation fails without receiving a GraphQL response (network drop or
  non-2xx HTTP status), the hook instance retains that `Idempotency-Key` and
  repeats it on the next call until a GraphQL response arrives, `reset()` is
  called, or the component unmounts. Pair this with server-side
  [operation ids](/BifrostQL/guides/mutations/#operation-ids) to prevent
  duplicate writes across mobile retries.

- **`useBifrostTable` uses `window` and has browser-only options.** Whenever a
  `window` global exists it reads `window.innerWidth` and calls
  `window.addEventListener('resize', …)` on mount, with no option to turn that off,
  so a runtime whose `window` lacks `addEventListener` throws when the hook mounts.
  Its `urlSync` option defaults
  to enabled (`enabled: true`), which calls `readFromUrl` / `writeToUrl`
  (`window.location` and `window.history.replaceState`) and listens for
  `popstate`. On React Native, pass `urlSync: false` and do not call
  `readFromUrl` or `writeToUrl`. Omit the `localStorage` option (which reads and
  writes `window.localStorage` for sort, filters, and presets) and do not use
  `export.exportCsv`, `export.exportExcel`, `export.exportJson`,
  `export.downloadFile`, or `export.copyToClipboard` (which rely on `document`,
  `Blob`, `URL.createObjectURL`, and `navigator.clipboard`).

- **`BifrostTable` components are browser-only.** `BifrostTable` and its
  sub-components (`TableHeader`, `TableBody`, `TableRow`, `TableCell`,
  `TableFooter`, `TableToolbar`, `ExpandedRow`, `Pagination`, `ColumnSelector`,
  `FilterBuilder`, `ExportMenu`) render HTML DOM elements and do not run on
  React Native. Build native lists with `FlatList` or `SectionList` over
  `useBifrostQuery`, `useBifrostInfinite`, or headless `useBifrostTable`.

### Generated types

The codegen output is plain TypeScript type declarations. They are consumed at
build time and emit nothing into the bundle.

## Auth refresh / session-failure handling

`BifrostConfig` accepts two optional hooks that let the transport recover from
an expired session:

```ts
const config: BifrostConfig = {
  endpoint: 'https://api.example.com/graphql',
  getToken: () => tokenStore.get(),
  // Invoked on a 401 or a GraphQL auth error. Call your session/login
  // endpoints here (e.g. GET /auth/session, /auth/login) to mint a fresh
  // credential. Return the new token, or return nothing after updating the
  // token store out-of-band.
  refreshToken: async () => {
    await tokenStore.refresh();
    return tokenStore.get();
  },
  // Invoked with a typed BifrostAuthError when the failure could not be
  // recovered — no refreshToken hook, the refresh threw, or the retry still
  // failed authentication.
  onSessionExpired: (error) => {
    navigation.navigate('Login');
  },
};
```

Behavior:

- On HTTP `401` or a GraphQL auth error, the transport invokes `refreshToken`,
  then **retries the request exactly once** with the refreshed credential. A
  GraphQL error is an auth error when its `extensions.code` is `UNAUTHENTICATED`
  or `UNAUTHORIZED`, or, with no code, when its message says `unauthorized` or
  `unauthenticated`. Any other code is not, whatever the message says. A
  permission denial (`FORBIDDEN`, `ACCESS_DENIED`) never takes this flow.
- If the retry succeeds, the caller never sees the failure.
- If no `refreshToken` hook is configured, the refresh throws, or the retry
  still fails authentication, the transport throws a typed `BifrostAuthError`
  and invokes `onSessionExpired` with it.
- Both hooks are optional. With neither configured, an auth failure throws a
  `BifrostAuthError` and leaves `getToken` behavior unchanged.

`BifrostAuthError` is exported from `@bifrostql/react`, so consumers can
distinguish an unrecoverable session failure from ordinary request errors with
`error instanceof BifrostAuthError`.

## Known gaps

- **Subscriptions are unsupported.** `@bifrostql/react` still exports a
  deprecated `useBifrostSubscription` hook (with `graphql-transport-ws`
  WebSocket and `EventSource` SSE client paths; `EventSource` is not provided by
  React Native), but no BifrostQL server implements a GraphQL `Subscription`
  root, a `graphql-transport-ws` socket, or a subscription SSE stream. For fresh
  data on React Native, poll with `refetchInterval` on `useBifrost` or
  `useBifrostQuery`.
- **No React Native device test suite.** `@bifrostql/react`'s automated tests
  run in Vitest with `jsdom` rather than on Hermes or a React Native runtime, so
  mobile compatibility is inferred from the API surface rather than verified in
  CI on iOS or Android.
- **Codegen CLI is build-time only.** The codegen CLI runs on Node during your
  build. It is not bundled into a React Native app. Run codegen as part of your
  build pipeline; ship only its type output.
- **Bundler and polyfills.** The package ships an ESM build (`dist/bifrost-react.js`) and a CommonJS build
  (`dist/bifrost-react.cjs`) behind its `exports` map; Metro resolves either. Read queries through `executeGraphQL` need no
  polyfills; `useBifrostMutation` requires a global `crypto.randomUUID()`
  polyfill on Hermes.

## Related

- [React Hooks & Components](/BifrostQL/guides/react-hooks/) — full hook API, batch mutations, and `BifrostGraphQLError` handling
- [Authentication](/BifrostQL/guides/authentication/) — local login, OIDC, and JWT bearer tokens
- [Mutations: Operation ids](/BifrostQL/guides/mutations/#operation-ids) — server-side idempotency store for `Idempotency-Key` retries
