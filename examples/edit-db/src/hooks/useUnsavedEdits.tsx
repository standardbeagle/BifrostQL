import { createContext, useCallback, useContext, useEffect, useId, useLayoutEffect, useRef, type ReactNode } from 'react';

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
