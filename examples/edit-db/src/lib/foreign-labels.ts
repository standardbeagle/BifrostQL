/**
 * @module lib/foreign-labels
 *
 * Linked-row labels for surfaces that hold only a foreign key's value: a
 * grouped grid's buckets, and the desktop UI's pivot row keys and headers,
 * chart categories and sankey nodes. The grid's FK cell selects its linked row
 * (`link { label }`) beside the key; a GROUP BY result, a pivot or a chart
 * aggregate has the key alone, so these surfaces printed customer ids where
 * the grid printed customer names. They look the labels up by key here,
 * through the same label column the cell reads (row-label.ts).
 */
import { formatCellForDisplay } from '@bifrostql/react';
import type { GraphQLFetcher } from '../common/fetcher';
import type { SchemaContextValue, Table } from '../types/schema';
import { anchorJoinFor, fkDestinationColumnFor, isComposite } from './fk';
import { hasOwnLabel, labelColumnOf, unmatchedKeyText } from './row-label';
import { tableFilterTypeName } from './query-builder';

/** Where a foreign key's labels are read: the linked table's root field, its filter type, the referenced column and the label column. */
export interface ForeignLabelLookup {
    field: string;
    filterType: string;
    keyColumn: string;
    labelColumn: string;
    /** The linked table's display label, for a key no row has (unmatchedKeyText). Defaults to `field`. */
    tableLabel?: string;
    /** The GraphQL type of the column that holds the keys: says whether a 0 no row has means "none". */
    keyType?: string;
}

/** Labels by the key's text (`String(value)`). */
export type ForeignLabelMap = ReadonlyMap<string, string>;

/** Keys looked up per request: `_in` binds one parameter per key, and SQL Server takes at most 2100. */
export const FOREIGN_LABEL_BATCH = 500;

const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;

/**
 * The lookup for a grid column that shows a linked row: the column anchors a
 * single-column to-one join (anchorJoinFor, the cell's own rule). It reads the
 * linked table's own label (hasOwnLabel), else the key itself, which only
 * tells a key no row has apart. Null for any other column, including a
 * composite FK's, whose value alone names no row.
 */
export function gridForeignLabelLookup(table: Table | null | undefined, schema: Pick<SchemaContextValue, 'findTable'>, columnName: string): ForeignLabelLookup | null {
    const join = anchorJoinFor(table?.singleJoins, columnName);
    if (!join || isComposite(join)) return null;
    const destination = schema.findTable(join.destinationTable);
    if (!destination) return null;
    const keyColumn = fkDestinationColumnFor(join, columnName);
    // A target labelled by its key looks up the key itself: buckets keep
    // showing keys, and a key no row has reads marked (T-07).
    const labelColumn = hasOwnLabel(destination) ? labelColumnOf(destination) : keyColumn;
    if (!keyColumn || !labelColumn) return null;
    return { field: destination.name, filterType: tableFilterTypeName(destination), keyColumn, labelColumn, tableLabel: destination.label, keyType: table?.columns?.find((c) => c.name === columnName)?.paramType };
}

/**
 * The labels of the rows `lookup` names for `keys`, read in batches by key
 * (the keys travel in `$filter`, never in the document). Two keys whose labels
 * coincide each get their key appended (`Ada (#7)`, `Ada (#9)`), so a bucket,
 * pivot row, bar or node never merges two linked rows under one name. A key
 * no row has (an orphan, T-07) maps to the key marked as matching nothing
 * (unmatchedKeyText), so it never passes for a linked row; a key whose row
 * leaves its label empty is left out: the caller shows the key, as it does
 * for every found key when `labelColumn` is the key column itself (a target
 * labelled by its key: the lookup only tells orphans apart).
 */
export async function fetchForeignLabels(fetcher: GraphQLFetcher, lookup: ForeignLabelLookup, keys: readonly unknown[], signal?: AbortSignal): Promise<Map<string, string>> {
    const { field, filterType, keyColumn, labelColumn } = lookup;
    if (![field, filterType, keyColumn, labelColumn].every((name) => GRAPHQL_NAME.test(name))) return new Map();
    const distinct = [...new Map(keys
        .filter((key) => key !== null && key !== undefined && key !== '')
        .map((key) => [String(key), key] as const)).values()];
    const query = `query ForeignLabels($filter: ${filterType}, $limit: Int) { ${field}(filter: $filter, limit: $limit) { data { key: ${keyColumn} label: ${labelColumn} } } }`;
    const found = new Map<string, string>();
    const matched = new Set<string>();
    const asked = new Set<string>();
    for (let start = 0; start < distinct.length; start += FOREIGN_LABEL_BATCH) {
        const batch = distinct.slice(start, start + FOREIGN_LABEL_BATCH);
        const data = await fetcher.query<Record<string, { data?: Array<{ key?: unknown; label?: unknown }> } | undefined>>(
            query, { filter: { [keyColumn]: { _in: batch } }, limit: batch.length }, { signal });
        const rows = data?.[field]?.data;
        // Only an answered batch can say a key has no row.
        if (Array.isArray(rows)) for (const key of batch) asked.add(String(key));
        for (const row of rows ?? []) {
            // Case-folded: a GUID or a case-insensitive collation matches the key in another case.
            if (row.key !== null && row.key !== undefined) matched.add(String(row.key).toLowerCase());
            // A target labelled by its key (labelColumn is the key) names
            // nothing new: the caller shows the key; only orphans are marked.
            if (keyColumn === labelColumn) continue;
            if (row.key === null || row.key === undefined || row.label === null || row.label === undefined || row.label === '') continue;
            found.set(String(row.key), formatCellForDisplay(row.label));
        }
    }
    const uses = new Map<string, number>();
    for (const label of found.values()) uses.set(label, (uses.get(label) ?? 0) + 1);
    for (const [key, label] of found) if ((uses.get(label) ?? 0) > 1) found.set(key, `${label} (#${key})`);
    for (const [text, key] of distinct.map((key) => [String(key), key] as const)) {
        if (asked.has(text) && !matched.has(text.toLowerCase())) found.set(text, unmatchedKeyText(key, lookup.tableLabel ?? field, lookup.keyType));
    }
    return found;
}
