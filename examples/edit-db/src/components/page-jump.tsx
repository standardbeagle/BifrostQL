import { useId, useState } from 'react';
import { Button } from '@/components/ui/button';

interface PageJumpProps {
    /** Current page, 0-based. */
    pageIndex: number;
    pageCount: number;
    onPageIndexChange: (pageIndex: number) => void;
    /** Reports the move ("Page 7 of 12") through the grid's live region. */
    announce?: (text: string) => void;
}

/**
 * "Go to page" in the pager (G-08): type a page number, Enter or Go. A number
 * outside 1..pageCount is refused with the valid range, in place, and focus
 * stays in the box.
 */
export function PageJump({ pageIndex, pageCount, onPageIndexChange, announce }: PageJumpProps) {
    const [text, setText] = useState('');
    const [error, setError] = useState<string | null>(null);
    const id = useId();
    const pages = Math.max(1, pageCount);
    const go = () => {
        const n = /^\s*\d+\s*$/.test(text) ? Number(text) : NaN;
        if (!Number.isInteger(n) || n < 1 || n > pages) {
            setError(`Enter a page from 1 to ${pages.toLocaleString()}.`);
            return;
        }
        setError(null);
        setText('');
        if (n - 1 !== pageIndex) onPageIndexChange(n - 1);
        announce?.(`Page ${n.toLocaleString()} of ${pages.toLocaleString()}`);
    };
    return (
        <form
            className="flex items-center gap-1 text-xs text-muted-foreground"
            onSubmit={(e) => { e.preventDefault(); go(); }}
        >
            <label htmlFor={`${id}-page`}>Go to page</label>
            <input
                id={`${id}-page`}
                inputMode="numeric"
                autoComplete="off"
                className="h-7 w-14 rounded-md border border-input bg-background px-1.5 text-xs text-foreground aria-[invalid=true]:border-destructive"
                placeholder={String(pageIndex + 1)}
                value={text}
                onChange={(e) => { setText(e.target.value); setError(null); }}
                aria-invalid={error ? true : undefined}
                aria-describedby={error ? `${id}-error` : undefined}
            />
            <Button type="submit" variant="outline" size="sm" className="h-7 px-2 text-xs" disabled={text.trim() === ''}>
                Go
            </Button>
            {error && <span id={`${id}-error`} role="alert" className="text-destructive">{error}</span>}
        </form>
    );
}
