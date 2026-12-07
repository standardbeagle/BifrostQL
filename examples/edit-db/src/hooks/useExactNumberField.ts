import { useState, type FocusEvent } from 'react';
import type { Column } from '../types/schema';
import { exactNumericFieldText } from '../lib/format-value';

/**
 * What an exact numeric form field (`money`, `decimal`) shows: the grid's text
 * (`575.00`, `1,341.00`) while the reader is elsewhere, and the stored value
 * (`575.0000`) once they focus it to type, so editing starts from the exact
 * value and never from rounded or grouped text. Every form that edits a column
 * (the record dialog, the form runner) goes through here.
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
    const atRest = editing ? null : exactNumericFieldText(value, column);
    return {
        text: atRest ?? (value === null || value === undefined ? '' : String(value)),
        onFocus: (e) => {
            setEditing(true);
            handlers.onFocus?.(e);
        },
        onBlur: (e) => {
            setEditing(false);
            handlers.onBlur?.(e);
        },
    };
}
