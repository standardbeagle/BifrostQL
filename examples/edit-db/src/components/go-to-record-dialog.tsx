import { useId, useRef, useState } from 'react';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { useFetcher } from '@/common/fetcher';
import { buildPkEqFilter, pkColumnsOf, type PkFilter } from '@/lib/row-id';
import { buildSingleRowQuery } from '@/lib/query-builder';
import { describeRecordKey, lookupFailure, parseRecordKey } from '@/lib/record-key';
import { isNumericScalar } from '@/lib/scalar-types';
import type { Table } from '@/types/schema';

interface GoToRecordDialogProps {
    table: Table;
    open: boolean;
    onOpenChange: (open: boolean) => void;
    /** Called with the key of a row that exists; the caller opens it. */
    onFound: (pk: PkFilter) => void;
}

/**
 * "Go to record" (N-04, Ctrl+G): one box per primary-key column, composite
 * keys included. The key is checked against the column types, then looked up;
 * a key with no row says so in the dialog, which stays open to correct it.
 */
export function GoToRecordDialog({ table, open, onOpenChange, onFound }: GoToRecordDialogProps) {
    const fetcher = useFetcher();
    const columns = pkColumnsOf(table);
    const [texts, setTexts] = useState<Record<string, string>>({});
    const [error, setError] = useState<{ column?: string; message: string } | null>(null);
    const [looking, setLooking] = useState(false);
    const id = useId();
    const inputs = useRef(new Map<string, HTMLInputElement>());

    const reset = (next: boolean) => {
        if (!next) { setTexts({}); setError(null); setLooking(false); }
        onOpenChange(next);
    };

    const submit = async () => {
        const parsed = parseRecordKey(table, texts);
        if (!parsed.ok) {
            setError({ column: parsed.column.name, message: parsed.message });
            inputs.current.get(parsed.column.name)?.focus();
            return;
        }
        const pkEq = buildPkEqFilter(parsed.pk, table);
        if (!pkEq) return;
        setLooking(true);
        setError(null);
        try {
            const res = await fetcher.query<{ value: { data: Record<string, unknown>[] } }>(
                buildSingleRowQuery(table, pkEq, columns.map((c) => c.name)),
                pkEq.variables,
            );
            if (!res?.value?.data?.length) {
                setError({ message: `No ${table.label} row has ${describeRecordKey(table, parsed.pk)}.` });
                return;
            }
            onFound(parsed.pk);
            reset(false);
        } catch (e) {
            const failure = lookupFailure(e, columns);
            setError(failure);
            if (failure.column) inputs.current.get(failure.column)?.focus();
        } finally {
            setLooking(false);
        }
    };

    const errorId = `${id}-error`;
    return (
        <Dialog open={open} onOpenChange={reset}>
            <DialogContent className="sm:max-w-sm">
                <DialogHeader>
                    <DialogTitle>Go to record</DialogTitle>
                    <DialogDescription>
                        {/* "a row in", not "a {label} row": the label decides a/an (R2-03). */}
                        Open a row in {table.label} by its {columns.length > 1 ? 'key columns' : columns[0]?.label ?? 'key'}.
                    </DialogDescription>
                </DialogHeader>
                <form
                    className="grid gap-3"
                    onSubmit={(e) => { e.preventDefault(); void submit(); }}
                    aria-busy={looking}
                >
                    {columns.map((column, index) => (
                        <div key={column.name} className="grid gap-1">
                            <Label htmlFor={`${id}-${column.name}`}>{column.label}</Label>
                            <Input
                                id={`${id}-${column.name}`}
                                ref={(el) => { if (el) inputs.current.set(column.name, el); else inputs.current.delete(column.name); }}
                                autoFocus={index === 0}
                                autoComplete="off"
                                inputMode={isNumericScalar(column.paramType) ? 'decimal' : undefined}
                                value={texts[column.name] ?? ''}
                                onChange={(e) => { setTexts((t) => ({ ...t, [column.name]: e.target.value })); setError(null); }}
                                aria-invalid={error && (error.column === column.name || !error.column) ? true : undefined}
                                aria-describedby={error && (error.column === column.name || !error.column) ? errorId : undefined}
                            />
                        </div>
                    ))}
                    {error && <p id={errorId} role="alert" className="text-sm text-destructive">{error.message}</p>}
                    <DialogFooter>
                        <Button type="button" variant="outline" onClick={() => reset(false)}>Cancel</Button>
                        <Button type="submit" disabled={looking}>{looking ? 'Looking…' : 'Go'}</Button>
                    </DialogFooter>
                </form>
            </DialogContent>
        </Dialog>
    );
}
