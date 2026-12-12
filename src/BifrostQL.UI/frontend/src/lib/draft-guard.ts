import { useCallback, useState } from "react";
import type { ConfirmOptions } from "./dialogs";
import { useReportUnsavedWork } from "./unsaved-work";

/** A design as text, for comparing it with the one last opened or saved. */
const snapshot = (value: unknown) => JSON.stringify(value);

export interface DraftGuard<T> {
  /** True while the design differs from the one last opened, started or saved. */
  dirty: boolean;
  /** Takes `value` as the design on record: call it with what was just opened, started or saved. */
  settle: (value: T) => void;
  /**
   * Runs `replace` (New, Open, an incoming definition) at once when nothing is
   * unsaved; otherwise asks first, and runs it only when the user discards.
   * Resolves true when `replace` ran.
   */
  replaceDraft: (replace: () => void, prompt: { action: string; confirmLabel: string }) => Promise<boolean>;
}

/**
 * The analysis panes' unsaved-design guard (A-20): a dashboard, chart, pivot or
 * report being built is compared with the one last opened or saved, and
 * replacing it (New, Open saved, a definition handed in by another pane) asks
 * "Discard unsaved changes?" first instead of dropping the work on the click.
 * The dirty flag also reaches the shell's unsaved-work store under `label`, so
 * Disconnect and leaving the editor list it too.
 */
export function useDraftGuard<T>(current: T, initial: T, label: string, confirm: (options: ConfirmOptions) => Promise<boolean>, describe: string): DraftGuard<T> {
  const [baseline, setBaseline] = useState(() => snapshot(initial));
  const dirty = snapshot(current) !== baseline;
  useReportUnsavedWork(label, dirty);
  const settle = useCallback((value: T) => setBaseline(snapshot(value)), []);
  const replaceDraft = useCallback(async (replace: () => void, prompt: { action: string; confirmLabel: string }) => {
    if (dirty && !(await confirm({ title: "Discard unsaved changes?", description: `${describe} has unsaved changes. Discard them and ${prompt.action}?`, confirmLabel: prompt.confirmLabel, destructive: true }))) return false;
    replace();
    return true;
  }, [dirty, confirm, describe]);
  return { dirty, settle, replaceDraft };
}
