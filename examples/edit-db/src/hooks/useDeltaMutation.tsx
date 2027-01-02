import { useMemo } from "react";
import { useBifrostDelta } from "@bifrostql/react";
import { toEditorError } from "../common/fetcher";
import { Table } from "../types/schema";
import { useToast } from "./useToast";
import { useNewVersions } from "./useNewVersions";
import { assertGraphQlName } from "../lib/query-builder";

/**
 * The server's collection-diff save shape (`<t>_delta`): three optional lists
 * that apply in inserted → updated → deleted order inside ONE transaction — a
 * failure anywhere applies nothing — and ride the server's set-based bulk fast
 * path at batch scale. Payloads must already be wire-ready (coerceDetail /
 * delete key payloads); this hook only carries the document.
 */
export interface DeltaDocument {
    inserted?: Record<string, unknown>[];
    updated?: Record<string, unknown>[];
    deleted?: Record<string, unknown>[];
}

export interface UseDeltaMutationResult {
    saveDelta: (delta: DeltaDocument) => Promise<unknown>;
    isPending: boolean;
    error: Error | null;
}

export function deltaChangeCount(delta: DeltaDocument): number {
    return (delta.inserted?.length ?? 0) + (delta.updated?.length ?? 0) + (delta.deleted?.length ?? 0);
}

export function useDeltaMutation(table: Table): UseDeltaMutationResult {
    assertGraphQlName(table.name, 'delta mutation table name');
    const { toast } = useToast();
    const primaryKeys = useMemo(() => table.primaryKeys ?? [], [table]);

    // `@bifrostql/react`'s delta save: an `Idempotency-Key` per call (repeated on
    // a retry of an unanswered call), a refusal of an updated or deleted row that
    // misses a key column before anything is sent, and invalidation of every data
    // entry in the editor's cache scope.
    const deltaMutation = useBifrostDelta(table.name, { primaryKeys });

    const { isWaiting, waitForNewVersions } = useNewVersions(table);

    return {
        saveDelta: (delta: DeltaDocument) =>
            deltaMutation.mutateAsync(delta).then(
                async (data) => {
                    await waitForNewVersions();
                    const n = deltaChangeCount(delta);
                    toast(`${n} ${n === 1 ? 'change' : 'changes'} saved`);
                    return data;
                },
                (e: unknown) => { throw toEditorError(e); },
            ),
        isPending: deltaMutation.isPending || isWaiting,
        error: toEditorError(deltaMutation.error) as Error | null,
    };
}
