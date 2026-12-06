---
paths:
  - "src/BifrostQL.UI/frontend/**"
  - "examples/**"
  - "packages/**"
  - "samples/HostedSpa/spa/**"
---

# Client rules

- The shipped chain is `src/BifrostQL.UI/frontend` → `@standardbeagle/edit-db` → `@bifrostql/react`. `@bifrostql/react` is the supported low-level hook and client layer; edit-db's data layer is react (#88): its requests, cache keys, write hooks, validation and schema read are react's, so a breaking change in react is a breaking change for the shipped UI. `@bifrostql/app-shell` is experimental. edit-db `fetcher.ts` is an adapter onto react's client (`HttpGraphQLFetcher` calls `executeGraphQL`; `fetcherTransport` turns a host fetcher into a `BifrostTransport`), not a third fetch client. The two that remain, react's `graphql-client.ts` and the UI's `HttpTransport`, are known duplicates; don't merge them ad hoc. Unification targets `QueryTransport` in `frontend/src/lib/transport.ts`.
- `@bifrostql/types` + `@bifrostql/react` publish as a matched pair. Breaking changes go under `### Breaking changes` in the react CHANGELOG.
- Editor data paths go through `useFetcher()` (reads) and react's hooks under the editor's `BifrostProvider` (writes, schema); with a host fetcher both route through `fetcherTransport`, so the transport toggle reaches them via `TransportGraphQLFetcher`. Editor `useQuery` keys come from `lib/query-keys.ts` (react's `bifrostQueryKey`); writes invalidate through `invalidateAfterTableWrite`. Don't bump `editorKey` on a profile change.
- New state in `use-bifrost-table` goes in a focused hook under `hooks/internal/`.
- GraphQL text: never interpolate user-provided names. Filter input type names come from `tableFilterTypeName(table)`; sort enums are `<GraphQlName>SortEnum`. Composite keys: `.claude/rules/composite-pk-compliance.md`.
