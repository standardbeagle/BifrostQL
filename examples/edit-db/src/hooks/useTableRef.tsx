import { useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import { SchemaContextValue, Table } from "../types/schema";
import { useFetcher } from "../common/fetcher";
import { useEditorQueryKey } from '../lib/query-keys';
import {
    TABLE_REF_LIMIT,
    TABLE_REF_SEARCH_LIMIT,
    tableRefPlan,
    tableRefLookupPlan,
    coerceKeyValue,
    isListCut,
} from "../lib/table-ref";
import { unmatchedKeyText } from "../lib/row-label";

export interface TableRefValue {
    key: string;
    label: string;
}

export interface TableRef {
    loading: boolean;
    error: unknown;
    data: TableRefValue[];
    /** True when `search` narrows server-side (String label column, `_contains`);
     *  false means the caller must filter the fetched window client-side. */
    serverSearch: boolean;
    /** The list stopped at its limit, so the linked table may hold more rows. */
    truncated: boolean;
}

function findTable(schema: SchemaContextValue, tableName: string): Table | undefined {
    return schema?.data?.find((x: { graphQlName: string }) => x.graphQlName === tableName);
}

/**
 * Fetch the option rows for an FK dropdown (key + label per parent row).
 * When `search` is non-empty and the parent's label column is String-typed the
 * list is narrowed server-side, so parents beyond the fetch window stay
 * findable; otherwise one window is fetched and the caller filters it.
 */
export function useTableRef(schema: SchemaContextValue, tableName: string, columnName: string, search = '', enabled = true): TableRef {
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();

    const table = useMemo(() => findTable(schema, tableName), [schema, tableName]);
    const term = search.trim();

    const plan = useMemo(() => {
        if (schema.loading || schema.error || !table) return null;
        return tableRefPlan(table, columnName, term);
    }, [columnName, table, schema.loading, schema.error, term]);

    // Only vary the cache (and the request) by term when the server actually
    // filters; otherwise one fetch is reused and filtering happens client-side.
    const effectiveTerm = plan?.serverSearch ? term : '';
    const { isLoading, error, data } = useQuery({
        queryKey: editorKey('tableRef', plan?.query, effectiveTerm
            ? { limit: TABLE_REF_SEARCH_LIMIT, search: effectiveTerm }
            : { limit: TABLE_REF_LIMIT }),
        queryFn: ({ signal }) => fetcher.query<{ values: { data: TableRefValue[] } }>(
            plan!.query,
            effectiveTerm
                ? { limit: TABLE_REF_SEARCH_LIMIT, search: effectiveTerm }
                : { limit: TABLE_REF_LIMIT },
            { signal },
        ),
        // `enabled` lets a caller defer the (up to TABLE_REF_LIMIT-row) option fetch
        // until the dropdown is actually opened — every edit dialog would otherwise
        // fire one such query per FK field on mount. The cheap current-value lookup
        // (useTableRefValue) stays live so the closed Select still shows its label.
        enabled: !!plan && enabled,
    });

    return {
        loading: isLoading || schema.loading,
        error: error || schema.error,
        data: data?.values?.data ?? [],
        serverSearch: plan?.serverSearch ?? false,
        truncated: isListCut(data?.values?.data?.length ?? 0, effectiveTerm ? TABLE_REF_SEARCH_LIMIT : TABLE_REF_LIMIT, schema.maxQueryRows),
    };
}

export interface TableRefLookup {
    loading: boolean;
    error: unknown;
    value: TableRefValue | null;
    /** The lookup ran and no row of the linked table has the key (an orphan). */
    unmatched: boolean;
}

/**
 * Resolve key + label for a single parent row by its key value. Used when the
 * currently stored FK value falls outside the fetched dropdown window, so the
 * Select can still display the stored value instead of a misleading
 * placeholder. Pass `key` as null/'' to disable the lookup.
 */
export function useTableRefValue(schema: SchemaContextValue, tableName: string, columnName: string, key: unknown): TableRefLookup {
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();

    const table = useMemo(() => findTable(schema, tableName), [schema, tableName]);
    const enabled = !schema.loading && !schema.error && !!table && key != null && key !== '';

    const plan = useMemo(
        () => (enabled ? tableRefLookupPlan(table!, columnName) : null),
        [enabled, table, columnName],
    );

    const { isLoading, error, data } = useQuery({
        queryKey: editorKey('tableRefValue', plan?.query, plan ? { key: coerceKeyValue(plan.keyType, key) } : null),
        queryFn: ({ signal }) => fetcher.query<{ values: { data: TableRefValue[] } }>(
            plan!.query,
            { key: coerceKeyValue(plan!.keyType, key) },
            { signal },
        ),
        enabled: !!plan,
    });

    const value = data?.values?.data?.at(0) ?? null;
    return {
        loading: isLoading,
        error: error || schema.error,
        value,
        // The lookup answered and found no row: the key is an orphan.
        unmatched: !!plan && !isLoading && !error && data !== undefined && value === null,
    };
}

/**
 * What a field or chip shows for a stored single-column foreign key: the
 * linked row's label, else the key, and when the lookup found no row the key
 * marked as matching nothing (row-label.ts's unmatchedKeyText), so an orphan
 * never passes for a real row or for NULL.
 */
export function storedRefText(key: unknown, lookup: Pick<TableRefLookup, 'value' | 'unmatched'>, tableLabel: string, keyType: string | undefined): string {
    const label = lookup.value?.label;
    if (label !== null && label !== undefined && String(label) !== '') return String(label);
    return lookup.unmatched ? unmatchedKeyText(key, tableLabel, keyType) : String(key);
}
