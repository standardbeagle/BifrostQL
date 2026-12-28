import { ConfirmDialog } from './confirm-dialog';
import { useBlockedNavigation } from '../lib/router';

/**
 * Asks before a navigation a blocker is holding (staged grid edits, UI-003). The router holds the
 * navigation, whichever side started it, the editor or a host router the editor has joined; this is the
 * question, and the answer goes or stays.
 */
export function NavigationGuard() {
    const held = useBlockedNavigation();
    return (
        <ConfirmDialog
            open={held !== null}
            onOpenChange={(open) => { if (!open) held?.cancel(); }}
            title="Discard unsaved changes?"
            description={<p>{held?.message}</p>}
            confirmLabel="Discard"
            cancelLabel="Keep editing"
            variant="destructive"
            onConfirm={() => held?.proceed()}
        />
    );
}
