import type { ReactNode } from 'react';
import { isNoLinkKey, unmatchedRowPhrase } from '../lib/row-label';

/**
 * Renders a muted placeholder so empty grid/detail cells are visibly distinct
 * from cells that merely failed to render. In a DB editor the difference between
 * a missing value and a blank string is meaningful, so the two are labelled
 * differently:
 *   - `null` / `undefined`  -> `NULL`
 *   - empty string `""`     -> `empty`
 *
 * A stored date is always shown as the date it is: 0001-01-01 and 1970-01-01
 * are real values a row can hold, and reading them as "unset" hid real data
 * (H-29).
 */
export function EmptyValue({ kind, title }: { kind: 'null' | 'empty'; title?: string }) {
    return (
        <span className="text-muted-foreground italic select-none" title={title}>
            {kind === 'null' ? 'NULL' : kind}
        </span>
    );
}

/**
 * A foreign key whose value names no row of the linked table (an orphan): the
 * stored key, then a "no match" badge. A screen reader hears the key and
 * "no matching <table> row" (the badge's visible word is hidden from it), and
 * the tooltip says the same, so the cell never reads as NULL, which it is not.
 * A 0 that stands for "no link" (isNoLinkKey) is no data issue: it shows muted,
 * without the badge. Text-only surfaces use row-label.ts's unmatchedKeyText.
 */
export function UnmatchedKey({ value, paramType, children, tableLabel }: { value: unknown; paramType: string | undefined; children: ReactNode; tableLabel: string }) {
    if (isNoLinkKey(value, paramType)) {
        return (
            <span className="text-muted-foreground" data-no-link="" title={`links to no ${tableLabel} row`}>
                {children}
                <span className="sr-only"> (none)</span>
            </span>
        );
    }
    const phrase = unmatchedRowPhrase(tableLabel);
    return (
        <span className="inline-flex items-center gap-1" data-unmatched-key="" title={phrase}>
            <span>{children}</span>
            <span aria-hidden="true" className="rounded border border-destructive/40 px-1 text-[10px] font-medium leading-4 text-destructive">no match</span>
            <span className="sr-only">{` (${phrase})`}</span>
        </span>
    );
}

/**
 * Returns true when `value` should render as an EmptyValue placeholder rather
 * than its stringified form.
 */
export function isEmptyValue(value: unknown): boolean {
    return value === null || value === undefined || value === '';
}
