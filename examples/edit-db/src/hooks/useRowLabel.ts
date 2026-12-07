import type { SchemaContextValue, Table } from '../types/schema';
import { decodeRouteParts, pkColumnsOf } from '../lib/row-id';
import { hasOwnLabel } from '../lib/row-label';
import { useTableRefValue } from './useTableRef';

/**
 * The display label of one row of `table`, given its route-encoded id, for a
 * surface that holds only the id (the detail panel's selected row). Read with
 * the same reference lookup the forms' foreign-key fields use, so it names the
 * row as they and the grid do. Undefined while loading, when the table has no
 * label of its own (the caller shows `#key`), or for a composite key, which the
 * single-key lookup cannot address.
 */
export function useRowLabel(schema: SchemaContextValue, table: Table | undefined, routeId: string | null | undefined): string | undefined {
    const keys = table ? pkColumnsOf(table) : [];
    const single = keys.length === 1 && hasOwnLabel(table);
    let key: string | null = null;
    if (single && routeId) {
        try {
            key = decodeRouteParts(routeId, 1).at(0) ?? null;
        } catch {
            key = null;
        }
    }
    const lookup = useTableRefValue(schema, table?.name ?? '', keys.at(0)?.name ?? '', key);
    const label = lookup.value?.label;
    return single && label !== null && label !== undefined && String(label) !== '' ? String(label) : undefined;
}
