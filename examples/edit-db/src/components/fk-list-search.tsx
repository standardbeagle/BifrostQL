import { Input } from '@/components/ui/input';

/** The search box at the top of an FK dropdown's list. */
export function FkSearchBox({ label, value, onChange }: { label: string; value: string; onChange: (value: string) => void }) {
    return (
        // Stop propagation only for typing keys so Radix's typeahead doesn't
        // hijack them; Escape (close) and Arrow/Enter (move into the list) still
        // pass through.
        <div className="px-1 pb-1 sticky top-0 bg-popover z-10">
            <Input
                aria-label={`Search ${label}`}
                value={value}
                onChange={(e) => onChange(e.target.value)}
                onKeyDown={(e) => {
                    if (e.key.length === 1 || e.key === 'Backspace' || e.key === 'Delete') {
                        e.stopPropagation();
                    }
                }}
                placeholder="Search…"
                className="h-7 text-xs"
            />
        </div>
    );
}

/** What an FK list says when the linked table has more rows than it holds. */
export function cutListText(count: number, searchable: boolean): string {
    return `Only the first ${count} are listed.${searchable ? ' Search to find others.' : ''}`;
}

interface FkListStatusProps {
    loading: boolean;
    error: unknown;
    /** Options shown. */
    count: number;
    /** The read stopped at its limit, at `listed` rows. */
    cut: boolean;
    listed: number;
    searchable: boolean;
}

/** The line under an FK list: a failed read, no match, or a cut list. */
export function FkListStatus({ loading, error, count, cut, listed, searchable }: FkListStatusProps) {
    const text = error != null
        ? `Failed to load the list: ${String((error as Error)?.message ?? error)}`
        : loading ? null
            : cut ? cutListText(listed, searchable)
                : count === 0 ? 'No matches.' : null;
    return text ? <div className="px-2 py-1.5 text-xs text-muted-foreground">{text}</div> : null;
}
