import { useRef, useState, type FocusEvent, type PointerEvent } from 'react';
import type { Column } from '../types/schema';
import { exactNumericEditText, exactNumericFieldText } from '../lib/format-value';

/**
 * What an exact numeric form field (`money`, `decimal`) shows: the grid's text
 * (`575.00`, `1,341.00`) while the reader is elsewhere, and the stored value,
 * ungrouped (`575.00`, `1341.00`; exactNumericEditText), once they focus it to
 * type, so editing starts from the exact value and never from grouped text.
 * Every form that edits a column (the record dialog, the form runner) goes
 * through here.
 *
 * Swapping the text resets the browser's selection, so the swap happens in the
 * focus handler itself, on the input, and then decides the selection:
 * - Focus from a pointer keeps a caret (at the end), as clicking into a field
 *   does.
 * - Any other focus (Tab, a script's focus() or select(), an autofill,
 *   dictation or assistive tool) selects the whole edit text, so what arrives
 *   next replaces the value.
 * The swap used to be a re-render after focus, which collapsed the selection
 * made in between: typing 600 over a tabbed-into 575.00 sent 575.0000600
 * (UI-001). Chromium's select() fires focus before it sets its range, and
 * Playwright's fill() (and autofill) is select() then insert, so a swap that
 * only re-selected a selection it saw at focus still appended: filling 575
 * over 10 saved 10575 (R1-03). Now the input already holds the edit text when
 * React renders it, React leaves the value and selection alone, and every
 * later change (typed, pasted, `insertReplacementText`, a programmatic set)
 * reaches the caller's onChange as the input's whole new value.
 *
 * Returns the text for the input's `value` and the handlers to put on it,
 * wrapping the caller's own focus handlers. A column that is not exact numeric
 * shows its value as it is.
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
    onPointerDown: (e: PointerEvent<HTMLInputElement>) => void;
} {
    const [editing, setEditing] = useState(false);
    // Set by a pointer press on the unfocused input, read by the focus it causes.
    const pointerFocus = useRef(false);
    const atRest = editing ? null : exactNumericFieldText(value, column);
    const editText = exactNumericEditText(value, column)
        ?? (value === null || value === undefined ? '' : String(value));
    return {
        text: atRest ?? editText,
        onPointerDown: (e) => {
            const input = e.currentTarget;
            pointerFocus.current = input.ownerDocument.activeElement !== input;
        },
        onFocus: (e) => {
            const input = e.currentTarget;
            const byPointer = pointerFocus.current;
            pointerFocus.current = false;
            if (atRest !== null && input.value !== editText) {
                input.value = editText;
                if (!byPointer) input.select();
            }
            setEditing(true);
            handlers.onFocus?.(e);
        },
        onBlur: (e) => {
            pointerFocus.current = false;
            setEditing(false);
            handlers.onBlur?.(e);
        },
    };
}
