import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useFetcher } from '../common/fetcher';
import { useEditorQueryKey } from '../lib/query-keys';
import { buildNullProbeQuery } from '../lib/query-builder';
import { encodePkRoute, pkFilterFor, type PkFilter } from '../lib/row-id';
import { isDeferredGridColumn, isJsonColumn } from '../lib/content-detect';
import type { Column, Table } from '../types/schema';

/**
 * The columns of a row whose null is JSON `null`, not SQL NULL. A symbol key:
 * copy, export and JSON.stringify never see it, and the row's own values are
 * left as the server sent them.
 */
export const JSON_NULL_COLUMNS: unique symbol = Symbol('jsonNullColumns');

type Row = Record<string, unknown> & { [JSON_NULL_COLUMNS]?: ReadonlySet<string> };

/** Whether `row[column]` is a JSON `null` (the null probe found it is not SQL NULL). */
export function isJsonNullCell(row: unknown, column: string): boolean {
    return !!(row as Row | null)?.[JSON_NULL_COLUMNS]?.has(column);
}

/**
 * The page's rows with what the page read could not tell filled in from one
 * extra query (buildNullProbeQuery):
 * - a deferred large binary that is SQL NULL becomes `null`, so its cell says
 *   NULL; one with a value stays absent and keeps its "content" badge (H-37);
 * - a JSON column's null that is not SQL NULL is marked as JSON `null`
 *   (JSON_NULL_COLUMNS), so it no longer reads as NULL (H-34).
 * Until the probe answers, or when it fails, the rows are returned unchanged.
 */
export function useNullProbe<T extends Record<string, unknown>>(table: Table | null | undefined, rows: T[]): T[] {
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();
    const request = useMemo(() => {
        if (!table || rows.length === 0 || (table.primaryKeys ?? []).length === 0) return null;
        const deferred = table.columns.filter((c: Column) => !c.isPrimaryKey && isDeferredGridColumn(c));
        // A JSON column needs asking only where the page read null.
        const json = table.columns.filter((c: Column) => isJsonColumn(c) && !isDeferredGridColumn(c)
            && rows.some((r) => r[c.name] === null));
        const columns = [...deferred, ...json].map((c) => c.name);
        const pks = rows.map((r) => pkFilterFor(r, table)).filter((pk): pk is PkFilter => pk !== null);
        return buildNullProbeQuery(table, pks, columns);
    }, [table, rows]);

    const { data } = useQuery({
        queryKey: editorKey('nullProbe', request?.query, request?.variables),
        queryFn: ({ signal }) => fetcher.query<Record<string, { data?: Record<string, unknown>[] }>>(request!.query, request!.variables, { signal }),
        enabled: request !== null,
    });

    return useMemo(() => {
        if (!table || !request || !data) return rows;
        // Per column, the keys of the rows that hold SQL NULL.
        const sqlNull = new Map<string, Set<string>>();
        request.columns.forEach((column, i) => {
            const hits = data[`n${i}`]?.data ?? [];
            sqlNull.set(column, new Set(hits.map((hit) => encodePkRoute(hit, table))));
        });
        return rows.map((row) => {
            const pk = pkFilterFor(row, table);
            if (!pk) return row;
            const key = encodePkRoute(pk, table);
            let next: Row | null = null;
            const jsonNull = new Set<string>();
            for (const column of request.columns) {
                const isSqlNull = sqlNull.get(column)!.has(key);
                if (!(column in row)) {
                    if (isSqlNull) (next ??= { ...row } as Row)[column] = null;
                } else if (row[column] === null && !isSqlNull) {
                    jsonNull.add(column);
                }
            }
            if (jsonNull.size > 0) (next ??= { ...row } as Row)[JSON_NULL_COLUMNS] = jsonNull;
            return (next ?? row) as T;
        });
    }, [table, request, data, rows]);
}
