import { Lock } from 'lucide-react';
import type { TableWriteAccess } from '../lib/table-access';

/**
 * The grid's "Read-only" / "Limited" notice: shown on a table whose writes the
 * caller's login cannot make, before anyone starts typing. Renders nothing when
 * every write is allowed.
 */
export function TableAccessNotice({ access }: { access: TableWriteAccess }) {
    if (!access.notice) return null;
    return (
        <span
            role="note"
            data-testid="table-access-notice"
            className="inline-flex items-center gap-1 rounded-full border border-border bg-muted/40 px-2 py-0.5 text-xs text-muted-foreground"
        >
            <Lock className="size-3" aria-hidden="true" />
            {access.notice}
        </span>
    );
}
