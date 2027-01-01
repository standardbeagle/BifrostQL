import { createContext, useCallback, useContext, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react';
import { ConfirmDialog } from '../components/confirm-dialog';

type Report = (id: string, dirty: boolean) => void;
const UnsavedEditsContext = createContext<Report | null>(null);

/**
 * Tells the host whether the editor holds work that unmounting it would lose
 * (staged grid edits, in any grid: the table's own or a detail panel's; or an
 * edited record form).
 * `onChange` fires on each change of the combined flag, never twice in a row
 * with the same value, and with `false` when the last dirty grid unmounts.
 * The editor's own navigation guard (`useNavigationBlocker`) covers moves
 * inside it; this is for the host's moves that remount or drop the editor.
 */
export function UnsavedEditsProvider({ onChange, children }: { onChange?: (dirty: boolean) => void; children: ReactNode }) {
    const onChangeRef = useRef(onChange);
    useLayoutEffect(() => { onChangeRef.current = onChange; }, [onChange]);
    const dirtyIds = useRef(new Set<string>());
    const last = useRef(false);
    const report = useCallback<Report>((id, dirty) => {
        if (dirty) dirtyIds.current.add(id);
        else dirtyIds.current.delete(id);
        const now = dirtyIds.current.size > 0;
        if (now === last.current) return;
        last.current = now;
        onChangeRef.current?.(now);
    }, []);
    return <UnsavedEditsContext.Provider value={report}>{children}</UnsavedEditsContext.Provider>;
}

/** Reports this component's staged edits while `dirty`; withdrawn on clean or unmount. */
export function useReportUnsavedEdits(dirty: boolean): void {
    const report = useContext(UnsavedEditsContext);
    const id = useId();
    useEffect(() => {
        if (!report) return;
        report(id, dirty);
        return () => report(id, false);
    }, [report, id, dirty]);
}

/**
 * Asks, in the record dialog's words, before a move that would drop unsaved
 * values. `ask` runs the move at once when nothing is `dirty`; otherwise it
 * runs it on Discard, after `onDiscard`, and never on Keep editing. Render
 * `dialog` where the moving component renders.
 */
export function useDiscardGuard(dirty: boolean) {
    const [pending, setPending] = useState<{ move: () => void; onDiscard?: (() => void) | undefined } | null>(null);
    const ask = (move: () => void, onDiscard?: () => void) => {
        if (dirty) setPending({ move, onDiscard });
        else move();
    };
    const dialog = (
        <ConfirmDialog
            open={pending !== null}
            onOpenChange={(open) => { if (!open) setPending(null); }}
            title="Discard unsaved changes?"
            description={<p>You have unsaved changes. Closing now will discard them.</p>}
            confirmLabel="Discard"
            cancelLabel="Keep editing"
            variant="destructive"
            onConfirm={() => { setPending(null); pending?.onDiscard?.(); pending?.move(); }}
        />
    );
    return { ask, dialog };
}
