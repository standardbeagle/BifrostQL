/**
 * @module lib/invalidate
 *
 * Cache invalidation after a table write (insert/update/delete).
 *
 * Written rows reach the cache through more than the written table's grid:
 * grids embed joined labels from other tables through relationship fields
 * (`billing_address { label }` shows `addresses` rows in a `customers` grid),
 * the edit dialog caches the row (a stale re-save echoes old values back,
 * silently reverting the first save), FK popovers, dropdowns, lookups, m2m
 * panels, form runners, grouped grids and content panels cache snapshots. A
 * query's text cannot tell a relationship field from a column without the
 * schema, so a write invalidates every data entry in the editor's cache scope
 * (react's rule for a table name): only schema reads (`_dbSchema`,
 * `_maxQueryRows`) are kept. Correctness over refetch thrift: only queries on
 * screen refetch at once; the rest refetch on their next mount.
 */

import type { QueryClient } from '@tanstack/react-query';
import { invalidateBifrostQueries } from '@bifrostql/react';

/**
 * Invalidate every cached entry in `scope` that can serve rows affected by a
 * write to `tableName` (every entry but schema reads). Entries are marked
 * invalidated synchronously; the ones on screen refetch.
 */
export function invalidateAfterTableWrite(queryClient: QueryClient, scope: string, tableName: string): void {
    invalidateBifrostQueries(queryClient, scope, [tableName]);
}
