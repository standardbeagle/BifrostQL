import { useCallback, useMemo, useState } from "react";
import { useBifrostMutation } from "@bifrostql/react";
import { toEditorError } from "../common/fetcher";
import { Table, Column } from "../types/schema";
import { parsePkRoute } from "../lib/row-id";
import { useToast } from "./useToast";
import { useNewVersions } from "./useNewVersions";
import { tokenInput, type ReadRow } from "../lib/concurrency-token";
import { assertGraphQlName } from "../lib/query-builder";
import { validateRowValues } from "../lib/field-validation";
import { coerceDetail, type ColumnJoin } from "../lib/mutation-payload";


export interface UseTableMutationResult {
    /**
     * Saves the changed fields. `read` is the row as the user was shown it: on a table with a
     * version column its version goes with the update, so a change made since is refused.
     */
    update: (detail: Record<string, unknown>, read?: ReadRow) => Promise<unknown>;
    insert: (detail: Record<string, unknown>) => Promise<unknown>;
    isPending: boolean;
    error: Error | null;
}

export function useTableMutation(
    table: Table,
    editColumns: ColumnJoin[],
    idColumns: Column[],
    editId?: string
): UseTableMutationResult {
    assertGraphQlName(table.name, 'table mutation table name');
    const { toast } = useToast();
    const isInsert = editId === undefined || editId === '';

    const updateQueryStr = useMemo(() =>
        `mutation updateSingle($detail: Update_${table.name}){
            ${table.name}(update: $detail)
        }`,
        [table]
    );

    const insertQueryStr = useMemo(() =>
        `mutation insertSingle($detail: Insert_${table.name}){
            ${table.name}(insert: $detail)
        }`,
        [table]
    );

    // `@bifrostql/react` sends each write with an `Idempotency-Key`; a save retried
    // after a call that got no answer (the request failed, the status was not 2xx)
    // repeats it, so a server recording operation ids applies the save once. A
    // write invalidates every data entry in the editor's cache scope (react's rule
    // for a table name; see lib/invalidate.ts for why).
    const updateMutation = useBifrostMutation<unknown, { detail: Record<string, unknown> }>(updateQueryStr, {
        invalidateQueries: [table.name],
        onSuccess: () => toast(`${table.label ?? table.name} saved`),
    });

    const insertMutation = useBifrostMutation<unknown, { detail: Record<string, unknown> }>(insertQueryStr, {
        invalidateQueries: [table.name],
        onSuccess: () => toast(`${table.label ?? table.name} created`),
    });

    const pkFilter = useMemo(() => {
        if (isInsert || !editId) return null;
        return parsePkRoute(editId, table);
    }, [isInsert, editId, table]);

    // Refusals raised BEFORE mutateAsync (no resolvable key, a value that cannot be
    // coerced) never reach react-query, so `updateMutation.error` stays null. Since
    // that is the only error surface the edit dialog renders, such a rejection was
    // completely invisible — Save just did nothing. Hold them here so they render
    // through exactly the same banner as a server error.
    const [preflightError, setPreflightError] = useState<Error | null>(null);

    const rejectPreflight = useCallback((e: unknown) => {
        const err = e instanceof Error ? e : new Error(String(e));
        setPreflightError(err);
        return Promise.reject(err);
    }, []);

    // mutateAsync is stable across renders; the mutation result objects are not.
    const { isWaiting, waitForNewVersions } = useNewVersions(table);
    const updateSend = updateMutation.mutateAsync;
    const insertSend = insertMutation.mutateAsync;
    const updateAsync = useCallback(
        async (detail: Record<string, unknown>) => {
            const data = await updateSend({ detail }).catch((e: unknown) => { throw toEditorError(e); });
            await waitForNewVersions();
            return data;
        },
        [updateSend, waitForNewVersions],
    );
    const insertAsync = useCallback(
        (detail: Record<string, unknown>) => insertSend({ detail }).catch((e: unknown) => { throw toEditorError(e); }),
        [insertSend],
    );

    // Stable for unchanged inputs, so memoized consumers of a save handler built
    // on these do not re-render on every parent render.
    const update = useCallback((detail: Record<string, unknown>, read?: ReadRow) => {
        setPreflightError(null);
        // An UPDATE with no primary-key columns has no WHERE clause — it would rewrite
        // every row. A null pkFilter (malformed/stale editId) or a table with no PK
        // columns must be refused client-side rather than sent.
        if (!pkFilter || idColumns.length === 0) {
            return rejectPreflight(
                new Error(`Cannot update ${table.label ?? table.name}: the record has no resolvable primary key.`),
            );
        }
        // Schema validation before the wire: every write path through this hook
        // is checked, not only fields a form attached validators to — so an
        // invalid value is a field-level refusal here, not an engine error.
        const validationErrors = validateRowValues(editColumns.map(c => c.column), detail);
        if (validationErrors.length > 0) {
            return rejectPreflight(new Error(validationErrors.join(' ')));
        }
        let coerced: Record<string, unknown>;
        try {
            coerced = { ...coerceDetail(detail, editColumns, idColumns, pkFilter, false), ...tokenInput(table, read) };
        } catch (e) {
            return rejectPreflight(e);
        }
        return updateAsync(coerced);
    }, [pkFilter, idColumns, table, editColumns, updateAsync, rejectPreflight]);

    const insert = useCallback((detail: Record<string, unknown>) => {
        setPreflightError(null);
        const validationErrors = validateRowValues(editColumns.map(c => c.column), detail);
        if (validationErrors.length > 0) {
            return rejectPreflight(new Error(validationErrors.join(' ')));
        }
        let coerced: Record<string, unknown>;
        try {
            coerced = coerceDetail(detail, editColumns, idColumns, null, true);
        } catch (e) {
            return rejectPreflight(e);
        }
        return insertAsync(coerced);
    }, [idColumns, editColumns, insertAsync, rejectPreflight]);

    // Pre-flight first: it is the reason no request was sent, so it describes the
    // current attempt while the react-query errors may still hold a previous one.
    const error = preflightError ?? toEditorError(updateMutation.error ?? insertMutation.error);

    return {
        update,
        insert,
        isPending: updateMutation.isPending || insertMutation.isPending || isWaiting,
        error: error as Error | null,
    };
}
