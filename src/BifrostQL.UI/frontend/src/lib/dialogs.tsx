import { useEffect, useCallback, useRef, useState, type ReactNode } from 'react';
import { ConfirmDialog, PromptDialog } from '@standardbeagle/edit-db';

export interface ConfirmOptions {
  title: string;
  description: string;
  confirmLabel?: string;
  destructive?: boolean;
}

export interface PromptOptions {
  title: string;
  label: string;
  initialValue?: string;
  confirmLabel?: string;
}

type Pending =
  | { kind: 'confirm'; options: ConfirmOptions; resolve: (ok: boolean) => void }
  | { kind: 'prompt'; options: PromptOptions; resolve: (value: string | null) => void };

/**
 * The shell's in-app confirm and prompt, as promises: `await confirm(...)` and
 * `await prompt(...)` read like the window.confirm / window.prompt they replace
 * (UI-040), but render edit-db's themed dialogs, so they are styled, labelled,
 * keyboard-trapped and testable. Render `dialogs` once in the component.
 */
export function useDialogs(): {
  confirm: (options: ConfirmOptions) => Promise<boolean>;
  prompt: (options: PromptOptions) => Promise<string | null>;
  dialogs: ReactNode;
} {
  const [pending, setPending] = useState<Pending | null>(null);
  // A second request while one is open answers the first as cancelled rather
  // than leaving its promise hanging.
  const current = useRef<Pending | null>(null);
  const open = useCallback((next: Pending) => {
    const previous = current.current;
    if (previous) {
      if (previous.kind === 'confirm') previous.resolve(false);
      else previous.resolve(null);
    }
    current.current = next;
    setPending(next);
  }, []);
  const settle = useCallback(() => { current.current = null; setPending(null); }, []);
  // A dialog open when its host unmounts answers as cancelled: its caller's await otherwise never ended.
  useEffect(() => () => {
    const open = current.current;
    current.current = null;
    if (open?.kind === 'confirm') open.resolve(false);
    else if (open) open.resolve(null);
  }, []);
  const confirm = useCallback((options: ConfirmOptions) => new Promise<boolean>((resolve) => open({ kind: 'confirm', options, resolve })), [open]);
  const prompt = useCallback((options: PromptOptions) => new Promise<string | null>((resolve) => open({ kind: 'prompt', options, resolve })), [open]);

  const dialogs = (
    <>
      <ConfirmDialog
        open={pending?.kind === 'confirm'}
        onOpenChange={(isOpen) => { if (!isOpen && pending?.kind === 'confirm') { pending.resolve(false); settle(); } }}
        title={pending?.kind === 'confirm' ? pending.options.title : ''}
        description={pending?.kind === 'confirm' ? pending.options.description : ''}
        confirmLabel={pending?.kind === 'confirm' ? pending.options.confirmLabel : undefined}
        variant={pending?.kind === 'confirm' && pending.options.destructive ? 'destructive' : 'default'}
        onConfirm={() => { if (pending?.kind === 'confirm') { pending.resolve(true); settle(); } }}
      />
      <PromptDialog
        open={pending?.kind === 'prompt'}
        onOpenChange={(isOpen) => { if (!isOpen && pending?.kind === 'prompt') { pending.resolve(null); settle(); } }}
        title={pending?.kind === 'prompt' ? pending.options.title : ''}
        label={pending?.kind === 'prompt' ? pending.options.label : ''}
        initialValue={pending?.kind === 'prompt' ? pending.options.initialValue : ''}
        confirmLabel={pending?.kind === 'prompt' ? pending.options.confirmLabel : undefined}
        onSubmit={(value) => { if (pending?.kind === 'prompt') { pending.resolve(value); settle(); } }}
      />
    </>
  );
  return { confirm, prompt, dialogs };
}
