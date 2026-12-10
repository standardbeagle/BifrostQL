import { useEffect, useId, useState } from 'react';
import { ConfirmDialog } from '@standardbeagle/edit-db';
import { bridgeErrorText } from '../../lib/native-bridge';
import { dbaDdlApply } from '../dba-bridge';
import type { DbaDdlApplyResponse, DbaDdlPreviewResponse } from '../types';

export interface DdlPreviewDialogProps {
  /** The preview to confirm; null closes the dialog. */
  preview: DbaDdlPreviewResponse | null;
  /** Names the action on the confirm button ("Create index", "Rebuild 3 indexes"). */
  actionLabel: string;
  /** Dropping is destructive and styled as such. */
  destructive?: boolean;
  onClose: () => void;
  /** Called after the host applied the preview. */
  onApplied?: (result: DbaDdlApplyResponse) => void;
}

/**
 * The one confirm step before any DBA write (spec 2f, 3.7). It shows the exact statements
 * the host will run, verbatim and copyable, with the host's warnings. When the host says
 * the login cannot apply them, the confirm button stays focusable but aria-disabled,
 * described by the reason, so a read-only user can still read and copy the DDL. The
 * dialog is edit-db's focus-trapped `ConfirmDialog`; Apply sends only the preview token,
 * never the text.
 */
export function DdlPreviewDialog({ preview, actionLabel, destructive, onClose, onApplied }: DdlPreviewDialogProps) {
  const reasonId = useId();
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);

  useEffect(() => {
    setPending(false);
    setError(null);
    setCopied(false);
  }, [preview]);

  if (!preview) return null;
  const ddl = preview.statements.join(';\n\n') + (preview.statements.length > 0 ? ';' : '');
  const blockedReason = preview.canApply ? null : (preview.cannotApplyReason ?? 'This login cannot apply this change.');

  const apply = async () => {
    setPending(true);
    setError(null);
    try {
      const result = await dbaDdlApply({ previewToken: preview.previewToken });
      setPending(false);
      onApplied?.(result);
      onClose();
    } catch (err) {
      setPending(false);
      setError(bridgeErrorText(err));
    }
  };

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(ddl);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  };

  return (
    <ConfirmDialog
      open
      onOpenChange={(open) => { if (!open && !pending) onClose(); }}
      title={`${actionLabel}?`}
      confirmLabel={actionLabel}
      variant={destructive ? 'destructive' : 'default'}
      isPending={pending}
      blockedReasonId={blockedReason ? reasonId : undefined}
      onConfirm={() => void apply()}
      description={
        <div className="dba-ddl-preview">
          <p>
            {preview.statements.length === 1 ? 'This statement runs' : `These ${preview.statements.length} statements run`}
            {preview.runsInTransaction ? ' in one transaction.' : ' one by one, outside a transaction.'}
            {preview.estimate.sizeBytes !== null ? ` Estimated size: ${formatBytes(preview.estimate.sizeBytes)}.` : ''}
            {` Expected time: ${preview.estimate.buildClass}.`}
          </p>
          <pre className="dba-ddl-preview__sql" tabIndex={0} aria-label="Statements to run"><code>{ddl}</code></pre>
          <button type="button" className="dba-link-button" onClick={() => void copy()}>
            {copied ? 'Copied' : 'Copy statements'}
          </button>
          {preview.warnings.length > 0 && (
            <ul className="dba-ddl-preview__warnings" aria-label="Warnings">
              {preview.warnings.map((w) => <li key={w}>{w}</li>)}
            </ul>
          )}
          {blockedReason && <p id={reasonId} className="dba-ddl-preview__blocked">{blockedReason}</p>}
          {error && <p className="dba-ddl-preview__error" role="alert">{error}</p>}
        </div>
      }
    />
  );
}

export function formatBytes(bytes: number): string {
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${unit === 0 ? value : value.toFixed(1)} ${units[unit]}`;
}
