import { createContext, useContext, useEffect, useId, type ReactNode } from 'react';

/**
 * The shell's one "is there unsaved work?" seam (UI-051). Each pane reports its
 * own dirty flag with `useReportUnsavedWork(label, dirty)`; whatever is about to
 * throw the panes away (Disconnect, leaving the editor for About) asks the store
 * with `pending()` and confirms only when something is listed. The header holds
 * no per-pane checks, and a pane that unmounts withdraws its report.
 *
 * It knows nothing about any pane's internals, so a pane that lives in another
 * package (edit-db's staged grid edits) reports into it through a callback prop
 * wired to this hook, without the shell reading that package's state.
 */
export interface UnsavedWorkStore {
  /** Sets (dirty) or clears (not dirty) one reporter's entry. */
  report(id: string, label: string, dirty: boolean): void;
  /** Labels of everything currently unsaved, in report order, de-duplicated. */
  pending(): string[];
}

export function createUnsavedWorkStore(): UnsavedWorkStore {
  const entries = new Map<string, string>();
  return {
    report(id, label, dirty) {
      if (dirty) entries.set(id, label);
      else entries.delete(id);
    },
    pending() {
      return [...new Set(entries.values())];
    },
  };
}

const UnsavedWorkContext = createContext<UnsavedWorkStore | null>(null);

export function UnsavedWorkProvider({ store, children }: { store: UnsavedWorkStore; children: ReactNode }) {
  return <UnsavedWorkContext.Provider value={store}>{children}</UnsavedWorkContext.Provider>;
}

/**
 * Reports this component's unsaved work under `label` (e.g. "SQL console text")
 * while `dirty` is true, and withdraws it when it turns false or the component
 * unmounts. A no-op outside an `UnsavedWorkProvider`, so a pane rendered alone
 * (a test, a story) needs no provider.
 */
export function useReportUnsavedWork(label: string, dirty: boolean): void {
  const store = useContext(UnsavedWorkContext);
  const id = useId();
  useEffect(() => {
    if (!store) return;
    store.report(id, label, dirty);
    return () => store.report(id, label, false);
  }, [store, id, label, dirty]);
}

/** The confirm text for discarding `pending` (non-empty). */
export function describeUnsavedWork(pending: string[]): string {
  return `This will discard unsaved work: ${pending.join(', ')}.`;
}
