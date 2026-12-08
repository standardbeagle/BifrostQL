import type { SortOption } from '../types';

/**
 * The sort after one click on a column header, the way spreadsheet grids
 * cycle it: ascending, then descending, then unsorted.
 *
 * - A plain click (`additive` false) makes `field` the only sort key, one step
 *   on from its current direction. When several keys were sorted, the others
 *   are dropped.
 * - An additive click (Shift+click) keeps the other keys in order. A new
 *   field is appended as the lowest-priority key, ascending; a sorted field
 *   flips to descending in place; a descending field is removed.
 *
 * The result is a new array; `sort` is not changed. Order is priority: the
 * first entry is the primary ORDER BY key.
 */
export function cycleSort(
  sort: readonly SortOption[],
  field: string,
  additive: boolean,
): SortOption[] {
  const existing = sort.find((s) => s.field === field);
  const next: SortOption['direction'] | null = !existing
    ? 'asc'
    : existing.direction === 'asc'
      ? 'desc'
      : null;
  if (!additive) return next ? [{ field, direction: next }] : [];
  if (!existing) return [...sort, { field, direction: 'asc' }];
  if (next === null) return sort.filter((s) => s.field !== field);
  return sort.map((s) => (s.field === field ? { field, direction: next } : s));
}
