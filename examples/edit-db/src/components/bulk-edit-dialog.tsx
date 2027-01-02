import { useMemo, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import {
    Dialog,
    DialogContent,
    DialogDescription,
    DialogFooter,
    DialogHeader,
    DialogTitle,
} from '@/components/ui/dialog';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import type { Column, Table } from '../types/schema';
import { pkColumnsOf, rowIdOf, type PkFilter } from '../lib/row-id';
import { buildRowsByPkQuery } from '../lib/query-builder';
import { buildBulkUpdatePayloads } from '../lib/mutation-payload';
import { isBinaryDbType } from '../lib/content-detect';
import { useDeltaMutation } from '../hooks/useDeltaMutation';
import { useFetcher } from '../common/fetcher';
import { useToast } from '../hooks/useToast';
import { isStaleRowError, tokenInput, tokenSelection, type ReadRow } from '../lib/concurrency-token';
import { rereadShownRows } from '../lib/invalidate';
import { useEditorCacheScope } from '../lib/query-keys';
import { StaleRowNotice } from './stale-row-notice';

interface BulkEditDialogProps {
    table: Table;
    /** Primary-key filters of the selected rows (composite-safe, from pkFilterFor). */
    pks: PkFilter[];
    /** The selected rows as the grid showed them, by row id: each update sends its row's version. */
    shownRows?: ReadonlyMap<string, ReadRow>;
    onClose: () => void;
}

interface FieldState {
    enabled: boolean;
    value: string;
    setNull: boolean;
}

/**
 * Jira-style bulk edit: apply one shared set of field changes to every selected
 * row, saved as ONE `delta: { updated }` document — one server transaction (a
 * failure anywhere applies nothing) that rides the set-based bulk fast path at
 * batch scale. Each payload is the chosen changes and the row's key, nothing
 * else (an update is sparse; echoing other columns wrote back what the grid
 * could not read exactly, H-34). Before saving, the selected keys are re-read
 * in one query, so a row deleted meanwhile refuses the whole save. That read
 * never supplies a row's version: the version is the one the grid showed.
 */
export function BulkEditDialog({ table, pks, shownRows, onClose }: BulkEditDialogProps) {
    const fetcher = useFetcher();
    const { toast } = useToast();
    const deltaMutation = useDeltaMutation(table);
    const [fields, setFields] = useState<Record<string, FieldState>>({});
    const [error, setError] = useState<string | null>(null);
    const [isFetching, setIsFetching] = useState(false);
    const queryClient = useQueryClient();
    const cacheScope = useEditorCacheScope();
    const [reads, setReads] = useState(shownRows);
    // The last save was refused because a row changed after the grid read it.
    const [isStale, setIsStale] = useState(false);

    // Binary columns take no typed value here, so they are not offered.
    const editableColumns = useMemo(
        () => table.columns.filter((c: Column) =>
            !c.isReadOnly && !c.isIdentity && !c.isPrimaryKey && !c.isConcurrencyToken && !isBinaryDbType(c.dbType)),
        [table],
    );
    const idColumns = useMemo(() => pkColumnsOf(table), [table]);

    const enabledColumns = editableColumns.filter((c) => fields[c.name]?.enabled);
    const isPending = isFetching || deltaMutation.isPending;

    const setField = (name: string, patch: Partial<FieldState>) =>
        setFields((prev) => {
            const current = prev[name] ?? { enabled: false, value: '', setNull: false };
            return { ...prev, [name]: { ...current, ...patch } };
        });

    const changeValue = (column: Column): unknown => {
        const state = fields[column.name]!;
        if (state.setNull) return null;
        if (column.paramType.startsWith('Boolean')) return state.value === 'true';
        return state.value;
    };

    const readSelected = async (fields: string[]) => {
        const rowsQuery = buildRowsByPkQuery(table, pks, fields);
        if (!rowsQuery) throw new Error('The selected rows have no resolvable primary keys.');
        const res = await fetcher.query<{ value: { data: Record<string, unknown>[] } }>(
            rowsQuery.query, rowsQuery.variables);
        const freshRows = res?.value?.data ?? [];
        if (freshRows.length !== pks.length)
            throw new Error(`Only ${freshRows.length} of ${pks.length} selected rows still exist. Refresh and retry.`);
        return freshRows;
    };

    // Asked for by the user after a refusal, never by the save itself.
    const loadCurrentRows = async () => {
        const current = await readSelected([...(table.primaryKeys ?? []), ...tokenSelection(table)]);
        await rereadShownRows(queryClient, cacheScope);
        setReads(new Map(current.map((row) => [rowIdOf(row, table, -1), row])));
        setIsStale(false);
    };

    const handleSave = async () => {
        setError(null);
        setIsStale(false);
        if (enabledColumns.length === 0) {
            setError('Choose at least one field to change.');
            return;
        }
        setIsFetching(true);
        try {
            const changes: Record<string, unknown> = {};
            for (const column of enabledColumns) changes[column.name] = changeValue(column);

            // The write set is the changed columns alone; the keys are read
            // back to confirm every selected row still exists.
            const writeColumns = enabledColumns;
            const freshRows = await readSelected([...(table.primaryKeys ?? [])]);

            const updated = buildBulkUpdatePayloads(table, writeColumns, idColumns, freshRows, changes,
                (row) => tokenInput(table, reads?.get(rowIdOf(row, table, -1))));
            await deltaMutation.saveDelta({ updated });
            onClose();
        } catch (e: unknown) {
            if (isStaleRowError(e)) {
                setIsStale(true);
                return;
            }
            const message = (e as Error).message ?? String(e);
            setError(message);
            toast(`Bulk edit failed: ${message}`, 'error');
        } finally {
            setIsFetching(false);
        }
    };

    return (
        <Dialog open onOpenChange={(open) => { if (!open && !isPending) onClose(); }}>
            <DialogContent showCloseButton={false} className="max-w-lg">
                <DialogHeader>
                    <DialogTitle>Edit {pks.length} {pks.length === 1 ? 'row' : 'rows'}</DialogTitle>
                    <DialogDescription>
                        Chosen fields are applied to every selected row and saved in one
                        transaction — if any row fails, nothing changes.
                    </DialogDescription>
                </DialogHeader>
                <div className="flex flex-col gap-2 max-h-80 overflow-y-auto py-1">
                    {editableColumns.map((column) => {
                        const state = fields[column.name] ?? { enabled: false, value: '', setNull: false };
                        const isBoolean = column.paramType.startsWith('Boolean');
                        return (
                            <div key={column.name} className="flex items-center gap-2">
                                <Checkbox
                                    id={`bulk-${column.name}`}
                                    checked={state.enabled}
                                    onCheckedChange={(checked) => setField(column.name, { enabled: checked === true })}
                                />
                                <Label htmlFor={`bulk-${column.name}`} className="w-40 truncate" title={column.label ?? column.name}>
                                    {column.label ?? column.name}
                                </Label>
                                {isBoolean ? (
                                    <select
                                        aria-label={`New value for ${column.label ?? column.name}`}
                                        className="h-8 rounded-md border bg-transparent px-2 text-sm flex-1"
                                        disabled={!state.enabled || state.setNull}
                                        value={state.value === 'true' ? 'true' : 'false'}
                                        onChange={(e) => setField(column.name, { value: e.target.value })}
                                    >
                                        <option value="true">true</option>
                                        <option value="false">false</option>
                                    </select>
                                ) : (
                                    <Input
                                        aria-label={`New value for ${column.label ?? column.name}`}
                                        className="h-8 flex-1"
                                        disabled={!state.enabled || state.setNull}
                                        value={state.value}
                                        onChange={(e) => setField(column.name, { value: e.target.value })}
                                    />
                                )}
                                {column.isNullable && (
                                    <label className="flex items-center gap-1 text-xs text-muted-foreground">
                                        <Checkbox
                                            checked={state.setNull}
                                            disabled={!state.enabled}
                                            onCheckedChange={(checked) => setField(column.name, { setNull: checked === true })}
                                        />
                                        null
                                    </label>
                                )}
                            </div>
                        );
                    })}
                </div>
                {isStale && (
                    <StaleRowNotice actionLabel="Load current rows" onLoad={loadCurrentRows}>
                        Someone else changed at least one of these rows after you opened it, so nothing was saved. What you
                        chose is still here. Load the current rows, check them in the table, then apply again.
                    </StaleRowNotice>
                )}
                {error && <p className="text-sm text-destructive">{error}</p>}
                <DialogFooter>
                    <Button variant="outline" onClick={onClose} disabled={isPending}>
                        Cancel
                    </Button>
                    <Button onClick={handleSave} disabled={isPending}>
                        {isPending ? 'Saving…' : `Apply to ${pks.length} ${pks.length === 1 ? 'row' : 'rows'}`}
                    </Button>
                </DialogFooter>
            </DialogContent>
        </Dialog>
    );
}
