import { describe, it, expect } from 'vitest';
import { useState } from 'react';
import { render, screen, act, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { Column } from '../types/schema';
import { useExactNumberField } from './useExactNumberField';

const money = {
    dbName: 'price', graphQlName: 'price', name: 'price', label: 'Price',
    paramType: 'Decimal', dbType: 'money', isPrimaryKey: false, isIdentity: false,
    isNullable: true, isReadOnly: false, metadata: {},
} as Column;

/** A form field as the record dialog and the Run form wire it; `stored` is what Save would send. */
function Field({ initial, onStore }: { initial: unknown; onStore: (value: string) => void }) {
    const [value, setValue] = useState<unknown>(initial);
    const field = useExactNumberField(value, money);
    return (
        <input
            aria-label="Price"
            type="text"
            value={field.text}
            onFocus={field.onFocus}
            onBlur={field.onBlur}
            onPointerDown={field.onPointerDown}
            onChange={(e) => { onStore(e.target.value); setValue(e.target.value); }}
        />
    );
}

function setup(initial: unknown) {
    const stored = { value: initial as unknown };
    render(<Field initial={initial} onStore={(v) => { stored.value = v; }} />);
    return { input: screen.getByLabelText('Price') as HTMLInputElement, stored };
}

/** React's value tracker ignores the instance setter; a browser fill goes through the native one. */
function nativeSet(input: HTMLInputElement, value: string) {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value);
}

/** What the browser does for an insert over the current selection, as one input event. */
function insert(input: HTMLInputElement, text: string, inputType: string) {
    const next = input.value.slice(0, input.selectionStart!) + text + input.value.slice(input.selectionEnd!);
    nativeSet(input, next);
    input.dispatchEvent(new InputEvent('input', { bubbles: true, inputType, data: text }));
}

const flush = () => act(async () => { await Promise.resolve(); });

describe('useExactNumberField: an all-at-once value change replaces the value (R1-03)', () => {
    // Autofill, dictation, assistive tech and Playwright's fill() focus the
    // field, select its text and insert the new value in one task. The edit-text
    // swap used to land in the re-render after that, collapsing the selection,
    // so filling 575 over 10.00 stored 10575.
    it.each(['insertText', 'insertReplacementText', 'insertFromPaste'])(
        'focus + select + %s in one task stores only the new value',
        async (inputType) => {
            const { input, stored } = setup('10');
            expect(input).toHaveValue('10.00');
            input.focus();
            input.select();
            await flush();
            insert(input, '575', inputType);
            await flush();
            expect(stored.value).toBe('575');
            act(() => input.blur());
            expect(input).toHaveValue('575.00');
        },
    );

    // Chromium's select() (fill(), autofill) fires focus BEFORE it sets its
    // range, so at focus nothing is selected yet; the swap then left a caret at
    // the end and the insert appended. A focus that is not a pointer press
    // selects the whole edit text itself.
    it('a focus with nothing selected, then an insert, stores only the new value', async () => {
        const { input, stored } = setup('3480.5');
        expect(input).toHaveValue('3,480.50');
        input.setSelectionRange(0, 0);
        input.focus();
        expect([input.selectionStart, input.selectionEnd]).toEqual([0, input.value.length]);
        await flush();
        insert(input, '6', 'insertText');
        await flush();
        expect(stored.value).toBe('6');
    });

    it('control: a pointer press keeps a caret, so typing adds to the value', async () => {
        const { input, stored } = setup('10');
        fireEvent.pointerDown(input);
        act(() => input.focus());
        expect(input.selectionStart).toBe(input.value.length);
        expect(input.selectionEnd).toBe(input.value.length);
        insert(input, '5', 'insertText');
        await flush();
        expect(stored.value).toBe('105');
    });

    it('a whole value set on an unfocused field (autofill) stores that value', async () => {
        const { input, stored } = setup('10.0000');
        nativeSet(input, '575');
        input.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertReplacementText', data: '575' }));
        await flush();
        expect(stored.value).toBe('575');
        expect(input).toHaveValue('575.00');
    });

    it('a programmatic value set and change event while focused stores that value', async () => {
        const { input, stored } = setup('10');
        act(() => input.focus());
        nativeSet(input, '575');
        input.dispatchEvent(new Event('input', { bubbles: true }));
        await flush();
        expect(stored.value).toBe('575');
    });

    it('control: typing at a caret still appends, as it should', async () => {
        const { input, stored } = setup('10');
        act(() => input.focus());
        input.setSelectionRange(input.value.length, input.value.length);
        insert(input, '5', 'insertText');
        await flush();
        expect(stored.value).toBe('105');
    });
});

describe('useExactNumberField: the edit text is the at-rest text, ungrouped (R1-04)', () => {
    it.each([
        ['575.0000', '575.00', '575.00'],
        ['1341.0000', '1,341.00', '1341.00'],
        ['12.3450', '12.345', '12.345'],
        ['-0.5000', '-0.50', '-0.50'],
        ['7', '7.00', '7'],
    ])('%s rests as %s and edits as %s', async (stored, rest, edit) => {
        const { input } = setup(stored);
        expect(input).toHaveValue(rest);
        act(() => input.focus());
        expect(input).toHaveValue(edit);
    });

    it('a tabbed-into field keeps its whole text selected', () => {
        const { input } = setup('1341.0000');
        input.setSelectionRange(0, input.value.length);
        act(() => input.focus());
        expect([input.selectionStart, input.selectionEnd]).toEqual([0, input.value.length]);
    });
});
