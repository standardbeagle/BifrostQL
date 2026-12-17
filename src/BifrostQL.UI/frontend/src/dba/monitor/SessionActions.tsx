import { useCallback, useState, type ReactNode, useEffect, useRef } from 'react';
import { bridgeErrorText } from '../../lib/native-bridge';
import { dbaSessionPreview } from '../dba-bridge';
import { DdlPreviewDialog } from '../ddl/DdlPreviewDialog';
import type { DbaDdlPreviewResponse, DbaSessionAction } from '../types';

/** What a tile needs to offer cancel / end on a session row. */
export interface SessionActionsApi {
  /** The engine can cancel a statement without ending its session (not SQL Server). */
  canCancel: boolean;
  request: (action: DbaSessionAction, sessionId: number) => void;
  busy: string | null;
}

/** The session id of a monitor row, when it is one the pane can act on. */
export function sessionIdOf(value: unknown): number | null {
  const n = typeof value === 'number' ? value : typeof value === 'string' && /^\d+$/.test(value) ? Number(value) : NaN;
  return Number.isSafeInteger(n) && n > 0 ? n : null;
}

/**
 * Cancel a session's statement or end the session (H-23). Each asks the host for a preview
 * first; the preview dialog shows the one statement (KILL, pg_terminate_backend, …), names the
 * session and what ending it does, and applies only on confirm. The host refuses bifrostui's own
 * sessions and says which permission a login lacks.
 */
export function useSessionActions(engine: string): { api: SessionActionsApi | null; dialog: ReactNode; note: ReactNode } {
  const [preview, setPreview] = useState<{ response: DbaDdlPreviewResponse; action: DbaSessionAction; id: number } | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null);

  // Only the latest call's answer counts: an earlier preview answering last opened the dialog on the
  // session asked about before (an "End session" for the wrong one) and cleared busy too soon.
  const latest = useRef(0);
  useEffect(() => () => { latest.current++; }, []);
  const request = useCallback((action: DbaSessionAction, sessionId: number) => {
    const call = ++latest.current;
    setBusy(`${action}:${sessionId}`);
    setMessage(null);
    dbaSessionPreview(action, sessionId).then(
      (section) => {
        if (call !== latest.current) return;
        setBusy(null);
        if (section.data) setPreview({ response: section.data, action, id: sessionId });
        else setMessage({ text: section.unavailable?.sentence ?? 'The session could not be previewed.', error: true });
      },
      (err: unknown) => {
        if (call !== latest.current) return;
        setBusy(null);
        setMessage({ text: bridgeErrorText(err), error: true });
      },
    );
  }, []);

  const supported = engine !== '' && engine !== 'sqlite';
  return {
    api: supported ? { canCancel: engine !== 'sqlserver', request, busy } : null,
    dialog: (
      <DdlPreviewDialog
        preview={preview?.response ?? null}
        actionLabel={preview ? (preview.action === 'session-kill' ? `End session ${preview.id}` : `Cancel session ${preview.id}'s statement`) : ''}
        destructive={preview?.action === 'session-kill'}
        onClose={() => setPreview(null)}
        onApplied={(result) => setMessage({ text: result.messages.join(' '), error: false })}
      />
    ),
    note: message
      ? <p className={message.error ? 'dba-request-error' : 'dba-status-line'} role={message.error ? 'alert' : 'status'}>{message.text}</p>
      : null,
  };
}

/** The buttons on one session: "Cancel statement" where the engine can, and "End session". */
export function SessionActionButtons({ api, sessionId }: { api: SessionActionsApi | null; sessionId: unknown }) {
  const id = sessionIdOf(sessionId);
  if (!api || id === null) return null;
  return (
    <span className="dba-mon-session-actions">
      {api.canCancel && (
        <button type="button" className="dba-dt-button" aria-label={`Cancel the statement of session ${id}`}
          disabled={api.busy === `session-cancel:${id}`} onClick={() => api.request('session-cancel', id)}>
          Cancel statement
        </button>
      )}
      <button type="button" className="dba-dt-button" aria-label={`End session ${id}`}
        disabled={api.busy === `session-kill:${id}`} onClick={() => api.request('session-kill', id)}>
        End session
      </button>
    </span>
  );
}
