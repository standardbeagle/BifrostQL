import { useEffect, useId, useRef, useState } from 'react';
import { BridgeError, bridgeErrorText } from '../../lib/native-bridge';
import { dbaPlan } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import type { DbaPlanResult, DbaSection } from '../types';
import { PlanView } from './PlanView';
import './plan.css';

/** What to show a plan for: a stored plan, or a statement to explain (estimated or run). */
export type PlanTarget =
  | { planRef: string; title?: string }
  | { statement: string; mode: 'estimated' | 'actual'; title?: string };

/** The host's refusal of an actual plan for a statement that changes data (mirrors `DbaBridgeHandlers.ConfirmExecuteMessage`). */
export const CONFIRM_EXECUTE_MESSAGE = 'This statement changes data. Confirm it to run it inside a transaction that is rolled back.';

function needsConfirmation(err: unknown): boolean {
  return err instanceof BridgeError && err.message.includes(CONFIRM_EXECUTE_MESSAGE);
}

/**
 * A modal plan viewer over `dba-plan` (spec 2c). An actual plan of a statement that changes
 * data is refused by the host until confirmed; the dialog then asks, says the statement runs
 * inside a transaction that is rolled back (and that effects outside it, such as sequences or
 * calls to other systems, are not undone), and retries with the confirmation. Escape or Close
 * dismisses it and cancels a request in flight on the host.
 */
export function PlanDialog({ target, onClose }: { target: PlanTarget | null; onClose: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const titleId = useId();
  const [result, setResult] = useState<DbaSection<DbaPlanResult> | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [confirm, setConfirm] = useState(false);
  // One attempt per target: a new target starts unconfirmed (set during render, so the
  // first request for it already carries the reset and none is sent twice).
  const [attempt, setAttempt] = useState<{ target: PlanTarget | null; confirmExecute: boolean; n: number }>({ target, confirmExecute: false, n: 0 });
  if (attempt.target !== target) {
    setAttempt({ target, confirmExecute: false, n: 0 });
    setConfirm(false);
  }

  useEffect(() => {
    const dialog = ref.current;
    if (!dialog || !target) return undefined;
    if (!dialog.open) {
      if (typeof dialog.showModal === 'function') dialog.showModal();
      else dialog.setAttribute('open', '');
    }
    return () => {
      if (dialog.open) {
        if (typeof dialog.close === 'function') dialog.close();
        else dialog.removeAttribute('open');
      }
    };
  }, [target]);

  useEffect(() => {
    const { target } = attempt;
    if (!target) return undefined;
    const controller = new AbortController();
    setLoading(true);
    setError(null);
    setResult(null);
    const req = 'planRef' in target
      ? { planRef: target.planRef }
      : { statement: target.statement, mode: target.mode, ...(attempt.confirmExecute ? { confirmExecute: true } : {}) };
    dbaPlan(req, { signal: controller.signal }).then(
      (section) => {
        if (controller.signal.aborted) return;
        setResult(section);
        setLoading(false);
      },
      (err: unknown) => {
        if (controller.signal.aborted || (err instanceof BridgeError && err.kind === 'aborted')) return;
        setLoading(false);
        if (needsConfirmation(err) && !attempt.confirmExecute) setConfirm(true);
        else setError(bridgeErrorText(err));
      },
    );
    return () => controller.abort();
  }, [attempt]);

  if (!target) return null;
  const title = target.title ?? ('planRef' in target ? 'Plan' : target.mode === 'actual' ? 'Actual plan' : 'Estimated plan');

  return (
    <dialog
      ref={ref}
      className="dba-plan-dialog"
      aria-labelledby={titleId}
      onCancel={(e) => { e.preventDefault(); onClose(); }}
    >
      <header className="dba-plan-dialog__header">
        <h2 id={titleId} className="dba-plan-dialog__title">{title}</h2>
        <button type="button" className="bifrost-btn" onClick={onClose}>Close</button>
      </header>
      <div className="dba-plan-dialog__body">
        {'statement' in target && (
          <pre className="dba-plan-dialog__statement" tabIndex={0} aria-label="Statement"><code>{target.statement}</code></pre>
        )}
        {confirm ? (
          <section className="dba-plan-dialog__confirm" role="note" aria-label="Run the statement?">
            <p>
              This statement changes data. To show its actual plan it runs inside a transaction that is then rolled back,
              so its changes to rows are undone. Effects outside the transaction, such as sequence values, are not.
            </p>
            <div className="dba-plan-dialog__confirm-actions">
              <button
                type="button"
                className="bifrost-btn dba-plan-dialog__run"
                onClick={() => { setConfirm(false); setAttempt((a) => ({ ...a, confirmExecute: true, n: a.n + 1 })); }}
              >
                Run it in a rolled-back transaction
              </button>
              <button type="button" className="bifrost-btn" onClick={onClose}>Cancel</button>
            </div>
          </section>
        ) : (
          <>
            <DbaRequestStatus loading={loading} error={error} onRetry={() => setAttempt((a) => ({ ...a, n: a.n + 1 }))} />
            {result && (
              <DbaSectionView section={result} title={title}>
                {(plan) => <PlanView result={plan} />}
              </DbaSectionView>
            )}
          </>
        )}
      </div>
    </dialog>
  );
}
