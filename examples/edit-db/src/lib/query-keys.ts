/**
 * @module lib/query-keys
 *
 * The editor's query-cache keys are `@bifrostql/react`'s:
 * `['bifrost', scope, query, variables, family]` from `bifrostQueryKey`, where
 * `scope` is the provider's cache scope and `family` names the editor view the
 * entry serves (`tableData`, `editRecord`, …). Keying on the request itself
 * (text plus variables) means two views that send the same request share one
 * entry, and a write's invalidation (react's rule, see lib/invalidate.ts)
 * reaches every one of them.
 */

import { useCallback, useContext } from 'react';
import type { QueryKey } from '@tanstack/react-query';
import { BifrostContext, bifrostCacheScope, bifrostQueryKey } from '@bifrostql/react';

/** The editor view a cache entry serves; the key's last element. */
export type EditorQueryFamily =
    | 'tableData'
    | 'tableGrouping'
    | 'groupMembers'
    | 'editRecord'
    | 'contentPanelValue'
    | 'formRunner'
    | 'formSubform'
    | 'tableRef'
    | 'tableRefValue'
    | 'compositeTableRef'
    | 'compositeTableRefValue'
    | 'fkPreview'
    | 'fkLookup'
    | 'fkTupleLookup'
    | 'm2mRows'
    | 'm2mTargets'
    | 'tableRowCounts'
    | 'deleteDependents'
    | 'deleteRules'
    | 'dbSchema'
    | 'sortMembers'
    | 'nullProbe';

/** The cache scope of a provider fed by a host fetcher (it has no endpoint URL). */
export const FETCHER_CACHE_SCOPE = 'edit-db';

/**
 * The cache scope of the surrounding editor data provider. Outside one (a
 * component rendered with a stubbed fetcher) it is the fetcher scope; any
 * request there fails in `useFetcher` anyway.
 */
export function useEditorCacheScope(): string {
    const config = useContext(BifrostContext);
    return config ? bifrostCacheScope(config) : FETCHER_CACHE_SCOPE;
}

/** The key of one editor request: react's key, with the view's family as suffix. */
export function editorQueryKey(
    scope: string,
    family: EditorQueryFamily,
    query: string | null | undefined,
    variables?: Record<string, unknown> | null,
): QueryKey {
    return bifrostQueryKey(scope, query ?? '', variables ?? {}, family);
}

/** {@link editorQueryKey} bound to the surrounding provider's scope. */
export function useEditorQueryKey(): (
    family: EditorQueryFamily,
    query: string | null | undefined,
    variables?: Record<string, unknown> | null,
) => QueryKey {
    const scope = useEditorCacheScope();
    return useCallback((family, query, variables) => editorQueryKey(scope, family, query, variables), [scope]);
}
