import { useLayoutEffect, useRef, useState, type FocusEvent } from 'react';
import type { Column } from '../types/schema';
import { exactNumericFieldText } from '../lib/format-value';

/**
 * What an exact numeric form field (`money`, `decimal`) shows: the grid's text
 * (`575.00`, `1,341.00`) while the reader is elsewhere, and the stored value
 * (`575.0000`) once they focus it to type, so editing starts from the exact
 * value and never from rounded or grouped text. Every form that edits a column
 * (the record dialog, the form runner) goes through here.
 *
 * Swapping the text on focus resets the browser's selection: Tab into a field
 * selects its whole text, and the swap collapsed that to a caret at the end,
 * so typing `600` over `575.00` sent `575.0000600` (stored as `575.0001`). A
 * focus that selected the whole text selects the whole new text again.
 *
 * Returns the text for the input's `value` and focus handlers that wrap the
 * caller's own. A column that is not exact numeric shows its value as it is.
 */
export function useExactNumberField(
    value: unknown,
    column: Column,
    handlers: {
        onFocus?: (e: FocusEvent<HTMLInputElement>) => void;
        onBlur?: (e: FocusEvent<HTMLInputElement>) => void;
    } = {},
): {
    text: string;
    onFocus: (e: FocusEvent<HTMLInputElement>) => void;
    onBlur: (e: FocusEvent<HTMLInputElement>) => void;
} {
    const [editing, setEditing] = useState(false);
    // The input whose whole text was selected when it took focus, re-selected
    // once the stored value has replaced the at-rest text.
    const reselect = useRef<HTMLInputElement | null>(null);
    useLayoutEffect(() => {
        const input = reselect.current;
        reselect.current = null;
        if (input && editing && input.ownerDocument.activeElement === input) input.select();
    }, [editing]);
    const atRest = editing ? null : exactNumericFieldText(value, column);
    return {
        text: atRest ?? (value === null || value === undefined ? '' : String(value)),
        onFocus: (e) => {
            const input = e.currentTarget;
            const length = input.value.length;
            if (atRest !== null && length > 0 && input.selectionStart === 0 && input.selectionEnd === length) {
                reselect.current = input;
            }
            setEditing(true);
            handlers.onFocus?.(e);
        },
        onBlur: (e) => {
            setEditing(false);
            handlers.onBlur?.(e);
        },
    };
}
