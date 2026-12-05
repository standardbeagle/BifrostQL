import { useCallback, useMemo } from 'react';
import {
  rowIdentity,
  rowKeyColumnList,
  sameRowKey,
  type RowKeyColumns,
} from '../../utils/row-identity';

export interface UseTableRowKeyOptions {
  table: string;
  /** The caller's `rowKey`, when it passed one. */
  explicit: RowKeyColumns | undefined;
  /**
   * The table's primary key from the schema (`usePolicy(table).primaryKeys`):
   * `[]` for a keyless table, `undefined` while it is being read or when the
   * server does not say.
   */
  schemaKeys: readonly string[] | undefined;
  /** The rows on screen, in order; a keyless row is identified by its index. */
  data: readonly unknown[];
}

export interface UseTableRowKeyResult {
  /**
   * The key columns rows are identified by: the caller's `rowKey`, else the
   * schema's primary key. `[]` while the key is unknown and for a keyless
   * table.
   */
  rowKey: RowKeyColumns;
  /** The table has no key, or its key is not known (yet). */
  keyless: boolean;
  /** The key is still being read from the schema. */
  keyPending: boolean;
  /**
   * A row's identity: its key (see `rowIdentity`), or `row-<index>` in the
   * rows on screen for a keyless table, as edit-db's `rowIdOf` does. A
   * keyless identity holds for one render's rows only.
   */
  rowId: (row: unknown) => string;
  /** Whether two rows are the same row: by key, or for a keyless table the same object. */
  sameRow: (a: unknown, b: unknown) => boolean;
  /**
   * Why a keyed write (update, delete) on a row must not be sent, or `null`
   * when the table has a key. A keyless table has nothing to target one
   * row with.
   */
  writeRefusal: string | null;
}

const NO_COLUMNS: readonly string[] = Object.freeze([]);
let detachedCounter = 0;
const detachedIds = new WeakMap<object, string>();

/** An identity for a keyless row that is not on screen; never `row-<n>`. */
function detachedId(row: unknown): string {
  if (typeof row !== 'object' || row === null) return 'row-detached';
  let id = detachedIds.get(row);
  if (id === undefined) {
    detachedCounter += 1;
    id = `row-detached-${detachedCounter}`;
    detachedIds.set(row, id);
  }
  return id;
}

/**
 * Resolves which columns identify the table's rows. The caller's `rowKey`
 * wins; without one the key comes from the schema. A table with no key (or
 * whose key is still being read) gets per-render index identities, and
 * keyed writes on it are refused: there is no `'id'` guess.
 */
export function useTableRowKey({
  table,
  explicit,
  schemaKeys,
  data,
}: UseTableRowKeyOptions): UseTableRowKeyResult {
  // Keyed on the contents: an inline `rowKey={['a', 'b']}` is a new array
  // every render, and the identities feed callbacks' dependency lists.
  const signature =
    explicit !== undefined
      ? `e:${rowKeyColumnList(explicit).join('\u0000')}`
      : schemaKeys !== undefined
        ? `s:${schemaKeys.join('\u0000')}`
        : 'pending';
  const rowKey = useMemo<RowKeyColumns>(
    () => {
      if (explicit !== undefined) return explicit;
      if (schemaKeys === undefined || schemaKeys.length === 0)
        return NO_COLUMNS;
      return schemaKeys.length === 1 ? schemaKeys[0] : [...schemaKeys];
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [signature],
  );
  const keyless = rowKeyColumnList(rowKey).length === 0;
  const keyPending = explicit === undefined && schemaKeys === undefined;

  const positions = useMemo(() => {
    if (!keyless) return null;
    const map = new Map<unknown, string>();
    data.forEach((row, index) => {
      if (!map.has(row)) map.set(row, `row-${index}`);
    });
    return map;
  }, [keyless, data]);

  const rowId = useCallback(
    (row: unknown): string =>
      positions
        ? (positions.get(row) ?? detachedId(row))
        : rowIdentity(row as Record<string, unknown>, rowKey),
    [positions, rowKey],
  );
  const sameRow = useCallback(
    (a: unknown, b: unknown): boolean =>
      keyless
        ? a === b
        : sameRowKey(
            a as Record<string, unknown>,
            b as Record<string, unknown>,
            rowKey,
          ),
    [keyless, rowKey],
  );
  const writeRefusal = !keyless
    ? null
    : keyPending
      ? `Cannot write a row of "${table}" yet: its primary key is still being read.`
      : `Cannot write a row of "${table}": the table has no primary key, so no write can target one row. Pass rowKey if a unique column identifies its rows.`;

  return { rowKey, keyless, keyPending, rowId, sameRow, writeRefusal };
}
