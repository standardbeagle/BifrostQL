/**
 * Pure record-cursor math for the form runner's first/prev/next/last navigation.
 *
 * The runner browses a table one record at a time by absolute offset (a
 * `limit: 1 offset: <index>` fetch), so the only stateful arithmetic is moving a
 * bounded index across `[0, total)`. Keeping it here makes it unit-testable
 * without a fetcher or DOM, and keeps the component thin.
 */

import { parsePkRoute } from './row-id';
import type { Table } from '../types/schema';

export type NavDirection = 'first' | 'prev' | 'next' | 'last';

/**
 * Resolves the target absolute index for a navigation step, clamped into the
 * valid range. `total <= 0` (empty table) always resolves to 0 so callers show
 * the "no records" state rather than a negative offset.
 */
export function nextIndex(current: number, total: number, direction: NavDirection): number {
  const last = Math.max(0, total - 1);
  switch (direction) {
    case 'first':
      return 0;
    case 'last':
      return last;
    case 'prev':
      return Math.max(0, Math.min(last, current - 1));
    case 'next':
      return Math.max(0, Math.min(last, current + 1));
  }
}

/**
 * Whether a navigation step from `current` would actually move (false at a
 * bound). `current` is null while the runner sits on a pinned key (a Jump or a
 * subform Edit): its offset and the total are unknown, so only First has a
 * well-defined target — any relative step would land on an arbitrary row.
 */
export function canNavigate(current: number | null, total: number, direction: NavDirection): boolean {
  if (current === null) return direction === 'first';
  return nextIndex(current, total, direction) !== current;
}

/** Human 1-based position label, e.g. "Record 3 of 12". Empty table reads "No records". */
export function positionLabel(index: number, total: number): string {
  if (total <= 0) return 'No records';
  return `Record ${index + 1} of ${total}`;
}

/**
 * The label for a record opened by key (Jump to key, or the record just
 * created): "Record with key 62", composite parts joined ("Record with key
 * 10, 3"). It used to read "key 62" — or the raw route "key 10::3" — next to
 * the browse label "1 of 60", so the same counter switched vocabularies
 * (UI-041).
 */
export function keyPositionLabel(route: string, table: Pick<Table, 'primaryKeys'>): string {
  const filter = parsePkRoute(route, table);
  const keys = table.primaryKeys ?? [];
  const shown = filter ? keys.map((key) => String(filter[key])).join(', ') : route;
  return `Record with key ${shown}`;
}
