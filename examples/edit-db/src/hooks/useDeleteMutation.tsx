import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useMemo } from "react";
import { useFetcher } from "../common/fetcher";
import { Table } from "../types/schema";
import type { PkFilter } from "../lib/row-id";
import { invalidateAfterTableWrite } from "../lib/invalidate";
import { useEditorCacheScope } from "../lib/query-keys";
import { useToast } from "./useToast";
import { assertGraphQlName } from "../lib/query-builder";
import { coerceForGql } from "../lib/fk";

export type DeleteInput = PkFilter | string | number;

export interface UseDeleteMutationResult {
    deleteRow: (detail: DeleteInput) => Promise<unknown>;
    deleteRows: (details: DeleteInput[]) => Promise<unknown>;
    isPending: boolean;
    error: Error | null;
}

function isPkFilter(value: DeleteInput): value is PkFilter {
    return typeof value === 'object' && value !== null;
}

/**
 * A key value as its column's GraphQL scalar wants it; a column of unknown type
 * passes through. A value the scalar cannot hold (a Boolean key of 'no') refuses
 * the delete, naming the column, rather than targeting whatever row it coerces to.
 */
function coerceKeyValue(value: unknown, paramType: string | undefined, column: string): unknown {
    if (!paramType) return value ?? null;
    try {
        return coerceForGql(value, paramType);
    } catch (e) {
        throw new Error(`Cannot delete row: primary-key column '${column}': ${(e as Error).message}`, { cause: e });
    }
}

export function useDeleteMutation(table: Table): UseDeleteMutationResult {
    assertGraphQlName(table.name, 'delete mutation table name');
    const fetcher = useFetcher();
    const queryClient = useQueryClient();
    const cacheScope = useEditorCacheScope();
    const { toast } = useToast();

    const columnParamType = useMemo(() => {
        const map = new Map<string, string>();
        for (const c of table.columns) map.set(c.name, c.paramType);
        return map;
    }, [table]);

    // No fallback to ['id']: a table with no declared primary key cannot be safely
    // targeted for a single-row delete. Guessing 'id' produced a `{id: null}` delete
    // when the column didn't exist or the value was missing.
    const pkColumns = useMemo(() => table.primaryKeys ?? [], [table]);

    const buildPayload = (input: DeleteInput): PkFilter => {
        if (pkColumns.length === 0) {
            throw new Error(`Cannot delete from '${table.name}': the table has no primary key.`);
        }
        const payload: PkFilter = {};
        if (isPkFilter(input)) {
            for (const col of pkColumns) {
                const raw = input[col];
                // Refuse a missing key value rather than coercing it to null and firing
                // a `{col: null}` delete (mirrors the m2m attach guard). null never
                // identifies a row and would either match nothing or, worse, a row whose
                // key is genuinely null.
                if (raw === undefined || raw === null) {
                    throw new Error(`Cannot delete row: missing value for primary-key column '${col}'.`);
                }
                payload[col] = coerceKeyValue(raw, columnParamType.get(col), col);
            }
            return payload;
        }
        // Legacy scalar form — only valid for a single-column PK.
        if (pkColumns.length !== 1) {
            throw new Error(
                `Cannot delete from '${table.name}': composite primary key requires an object key, not a scalar.`,
            );
        }
        if (input === undefined || input === null) {
            throw new Error(`Cannot delete row: missing value for primary-key column '${pkColumns[0]}'.`);
        }
        const firstPk = pkColumns[0];
        payload[firstPk] = coerceKeyValue(input, columnParamType.get(firstPk), firstPk);
        return payload;
    };

    const deleteQueryStr = useMemo(() =>
        `mutation deleteSingle($detail: Delete_${table.name}){
            ${table.name}(delete: $detail)
        }`,
        [table]
    );

    // Multi-key deletes ride the collection-diff document (`delta: { deleted }`):
    // the SAME one-transaction batch pipeline as `_batch`, but at or above the
    // table's bulk-batch-threshold the server applies it as ONE set-based
    // DELETE..JOIN instead of a statement per row.
    const batchQueryStr = useMemo(() =>
        `mutation deleteMany($delta: ${table.name}_delta){
            ${table.name}(delta: $delta)
        }`,
        [table]
    );

    const deleteMutation = useMutation({
        mutationFn: (detail: PkFilter) => fetcher.query(deleteQueryStr, { detail }),
        onSuccess: () => {
            invalidateAfterTableWrite(queryClient, cacheScope, table.name);
            toast('Row deleted');
        },
    });

    const batchMutation = useMutation({
        mutationFn: (deleted: PkFilter[]) => fetcher.query(batchQueryStr, { delta: { deleted } }),
        onSuccess: (_data, deleted) => {
            invalidateAfterTableWrite(queryClient, cacheScope, table.name);
            const n = deleted.length;
            toast(`${n} ${n === 1 ? 'row' : 'rows'} deleted`);
        },
    });

    const deleteRow = (detail: DeleteInput) => {
        let payload: PkFilter;
        try {
            payload = buildPayload(detail);
        } catch (e) {
            return Promise.reject(e);
        }
        return deleteMutation.mutateAsync(payload);
    };

    const deleteRows = (details: DeleteInput[]) => {
        let deleted: PkFilter[];
        try {
            deleted = details.map((d) => buildPayload(d));
        } catch (e) {
            return Promise.reject(e);
        }
        return batchMutation.mutateAsync(deleted);
    };

    const error = deleteMutation.error ?? batchMutation.error;

    return {
        deleteRow,
        deleteRows,
        isPending: deleteMutation.isPending || batchMutation.isPending,
        error: error as Error | null,
    };
}
