import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { ContentPanel, type ContentPanelTarget } from './content-panel';

vi.mock('../hooks/useToast', () => ({ useToast: () => ({ toast: vi.fn() }) }));

// Broken JSON in the panel: Format did nothing, and Save stored it in a text
// column without a word.
function edit(stored: string, typed: string, dbType = 'nvarchar(max)') {
    const onSave = vi.fn().mockResolvedValue(undefined);
    const target: ContentPanelTarget = { value: stored, columnName: 'payload', columnLabel: 'Payload', dbType, rowKey: '1', isReadOnly: false };
    render(<ContentPanel target={target} onClose={() => {}} onNavigate={() => {}} onSave={onSave} canNavigatePrev={false} canNavigateNext={false} />);
    fireEvent.click(screen.getByRole('button', { name: 'Edit' }));
    const type = (value: string) => fireEvent.change(screen.getByRole('textbox'), { target: { value } });
    type(typed);
    const press = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
    return { onSave, type, press };
}

describe('ContentPanel broken JSON', () => {
    it('says why Format cannot format it', () => {
        const { press } = edit('{"a": 1}', '{"a": 1,}');
        press('Format');
        expect(screen.getByRole('alert').textContent).toMatch(/^Can't format: not valid JSON\. Expected double-quoted property name at line 1, column 9\.$/);
    });

    it('says so on Save, and stores a text value only on Save as is', async () => {
        const { onSave, press } = edit('{"a": 1}', '{"a": 1,}');
        press('Save');
        press('Save');
        expect(screen.getByRole('alert')).toHaveTextContent('Not valid JSON: Expected double-quoted property name at line 1, column 9. Fix it, or save it as it is.');
        expect(onSave).not.toHaveBeenCalled();
        press('Save as is');
        await waitFor(() => expect(onSave).toHaveBeenCalledWith('{"a": 1,}', undefined));
    });

    it('drops the message once the text changes, and saves fixed JSON straight away', async () => {
        const { onSave, type, press } = edit('{"a": 1}', '{"a": 1,}');
        press('Save');
        type('{"a": 2}');
        expect(screen.queryByRole('alert')).toBeNull();
        press('Save');
        await waitFor(() => expect(onSave).toHaveBeenCalledWith('{"a": 2}', undefined));
    });

    it('offers no Save as is on a JSON column, which the database would refuse', () => {
        const { onSave, press } = edit('{"a": 1}', 'oops', 'jsonb');
        press('Save');
        expect(screen.getByRole('alert').textContent).toMatch(/^Not saved: not valid JSON\. .+\. This column holds JSON only\.$/);
        expect(screen.queryByRole('button', { name: 'Save as is' })).toBeNull();
        expect(onSave).not.toHaveBeenCalled();
    });

    it.each([['plain text', 'other text'], ['{"a": 1}', '']])('saves %s changed to "%s" without a question', async (stored, typed) => {
        const { onSave, press } = edit(stored, typed);
        press('Save');
        await waitFor(() => expect(onSave).toHaveBeenCalledWith(typed, undefined));
    });
});
