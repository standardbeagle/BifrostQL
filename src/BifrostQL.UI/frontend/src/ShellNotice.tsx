import { useToastInset } from '@standardbeagle/edit-db';

/**
 * The shell's transient notice (Copy DDL, native saves), fixed to the window's
 * bottom-right corner. It sits above the data grid's pager, as the editor's
 * own toasts do: at a fixed bottom 16 px it covered the pager's buttons and
 * page count for its four seconds (R2-18).
 */
export function ShellNotice({ message }: { message: string }) {
  const bottom = useToastInset();
  return (
    <div
      role="status"
      data-testid="shell-notice"
      style={{ position: 'fixed', right: 16, bottom, zIndex: 50, background: 'var(--ui-card)', color: 'var(--ui-card-foreground)', border: '1px solid var(--ui-border)', borderRadius: 8, padding: '8px 12px', fontSize: 13, boxShadow: 'var(--shadow-popover)' }}
    >
      {message}
    </div>
  );
}
