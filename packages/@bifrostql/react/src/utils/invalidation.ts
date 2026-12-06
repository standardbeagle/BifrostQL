import type { QueryClient, QueryKey } from '@tanstack/react-query';

/**
 * The cache scope of a config: `cacheScope` when set, else the endpoint.
 * Every bifrost key starts `['bifrost', scope]`.
 */
export function bifrostCacheScope(config: {
  endpoint: string;
  cacheScope?: string;
}): string {
  return config.cacheScope ?? config.endpoint;
}

/**
 * The one producer of bifrost query-cache keys:
 * `['bifrost', scope, <full query string>, vars, suffix?]`, where `scope` is
 * {@link bifrostCacheScope} (the endpoint unless `cacheScope` is set).
 *
 * The scope is part of the key because a `BifrostProvider` reuses a parent
 * `QueryClient`: two providers pointed at different servers (tenants) that
 * run the same query text would otherwise serve each other's rows.
 * `useBifrost`, `fetchBifrostQuery` (SSR prefetch) and the invalidation
 * helper below all build keys here so the shapes cannot drift.
 */
export function bifrostQueryKey(
  scope: string,
  query: string,
  variables?: Record<string, unknown>,
  suffix?: string,
): QueryKey {
  return suffix === undefined
    ? ['bifrost', scope, query, variables ?? {}]
    : ['bifrost', scope, query, variables ?? {}, suffix];
}

/**
 * Invalidate cached bifrost queries in `scope` for the given entries.
 *
 * Keys come from {@link bifrostQueryKey} (infinite queries share the
 * `['bifrost', scope, query]` prefix), so the two entry forms are matched
 * differently:
 *
 * - An entry containing `{` is treated as a full query string and matched as
 *   an exact key prefix.
 * - Anything else is treated as a TABLE NAME and invalidates every bifrost
 *   query in the scope except the ones that read only schema metadata (see
 *   {@link readsOnlySchema}). A query need not name the table to show its
 *   rows: a grid of `customers` selecting `billing_address { street }` reads
 *   `addresses` through a relationship field, and the query text cannot tell
 *   a relationship field from a column without the schema. Over-invalidating
 *   costs a refetch of the queries on screen (the rest are only marked
 *   stale); under-invalidating would show stale rows with no sign.
 *
 * Shared by `useBifrostMutation`, `useBifrostDiff`, `useBifrostBatch` and
 * `useBifrostClient` so the matching rules cannot drift between the writes.
 */
export function invalidateBifrostQueries(
  queryClient: QueryClient,
  scope: string,
  entries: readonly string[],
): void {
  for (const key of entries) {
    if (key.includes('{')) {
      queryClient.invalidateQueries({ queryKey: ['bifrost', scope, key] });
    } else {
      queryClient.invalidateQueries({
        predicate: (q) =>
          q.queryKey[0] === 'bifrost' &&
          q.queryKey[1] === scope &&
          !(
            typeof q.queryKey[2] === 'string' && readsOnlySchema(q.queryKey[2])
          ),
      });
    }
  }
}

/** Root fields that describe the schema and the caller, never table rows. */
const SCHEMA_ROOT_FIELDS: ReadonlySet<string> = new Set([
  '_dbSchema',
  '_grants',
  '_maxQueryRows',
  '__schema',
  '__type',
  '__typename',
]);

/**
 * Whether a GraphQL document provably reads no table rows: every root field
 * of every top-level selection set is schema metadata (`_dbSchema`,
 * `_grants`, `_maxQueryRows`, introspection). A fragment spread at the root,
 * or text that does not scan, counts as reading rows.
 */
export function readsOnlySchema(text: string): boolean {
  let depth = 0;
  let parens = 0;
  let sawRoot = false;
  let i = 0;
  const n = text.length;
  while (i < n) {
    const c = text[i];
    if (c === '#') {
      while (i < n && text[i] !== '\n') i++;
      continue;
    }
    if (c === '"') {
      // A block string ("""…""") or a plain one; skip it whole.
      if (text.startsWith('"""', i)) {
        const close = text.indexOf('"""', i + 3);
        if (close < 0) return false;
        i = close + 3;
      } else {
        i++;
        while (i < n && text[i] !== '"') i += text[i] === '\\' ? 2 : 1;
        i++;
      }
      continue;
    }
    if (c === '(') parens++;
    else if (c === ')') parens--;
    else if (parens === 0 && c === '{') depth++;
    else if (parens === 0 && c === '}') depth--;
    else if (parens === 0 && depth === 1) {
      if (text.startsWith('...', i)) return false;
      const name = /^[_A-Za-z][_0-9A-Za-z]*/.exec(text.slice(i))?.[0];
      if (name) {
        i += name.length;
        const after = /^\s*/.exec(text.slice(i))?.[0].length ?? 0;
        const isAlias = text[i + after] === ':';
        const isDirective = text[i - name.length - 1] === '@';
        if (!isAlias && !isDirective) {
          if (!SCHEMA_ROOT_FIELDS.has(name)) return false;
          sawRoot = true;
        }
        continue;
      }
    }
    i++;
  }
  return sawRoot && depth === 0 && parens === 0;
}
