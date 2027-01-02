import { useState, type ReactNode } from 'react';
import { AlertCircle } from 'lucide-react';
import { Button } from '@/components/ui/button';

interface StaleRowNoticeProps {
    children?: ReactNode;
    actionLabel?: string;
    /** Reads the row again. A rejection is shown here and leaves everything as it was. */
    onLoad: () => Promise<unknown>;
}

/** A save refused because the row changed since it was read: what happened, and the way on. */
export function StaleRowNotice({ children, actionLabel = 'Load current row', onLoad }: StaleRowNoticeProps) {
    const [loading, setLoading] = useState(false);
    const [failure, setFailure] = useState<string | null>(null);
    const load = async () => {
        setLoading(true);
        setFailure(null);
        try {
            await onLoad();
        } catch (e) {
            setFailure(e instanceof Error ? e.message : String(e));
        } finally {
            setLoading(false);
        }
    };
    return (
        <div role="alert" className="flex items-start gap-2 rounded-md border border-destructive/20 bg-destructive/10 px-3 py-2 text-sm text-destructive">
            <AlertCircle className="size-3.5 shrink-0 mt-0.5" aria-hidden="true" />
            <div className="min-w-0 flex-1 break-words">
                {children ?? 'Someone else changed or deleted this row after you opened it, so your changes were not saved. '
                    + 'What you typed is still here. Loading the current row replaces it.'}
                {failure && <p className="mt-1">Could not load: {failure}</p>}
            </div>
            <Button type="button" variant="outline" size="sm" className="shrink-0" disabled={loading} onClick={() => void load()}>
                {loading ? 'Loading…' : actionLabel}
            </Button>
        </div>
    );
}
