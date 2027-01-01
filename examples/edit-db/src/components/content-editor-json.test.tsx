import { describe, it, expect } from 'vitest';
import { useState } from 'react';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { ContentEditor } from './content-editor';

function Field({ initial, dbType }: { initial: string; dbType: string }) {
    const [value, setValue] = useState(initial);
    return <ContentEditor name="payload" label="Payload" dbType={dbType} value={value} onChange={setValue} onBlur={() => {}} />;
}

// In a text column, breaking the JSON took Format and Minify away, and nothing
// said the saved text would no longer be JSON.
describe('ContentEditor broken JSON', () => {
    const type = (value: string) => fireEvent.change(screen.getByRole('textbox'), { target: { value } });

    it('says why, keeps Format, and says Save stores plain text', () => {
        render(<Field initial='{"a": 1}' dbType="nvarchar(max)" />);
        type('{"a": 1,}');
        fireEvent.click(screen.getByRole('button', { name: /format/i }));
        expect(screen.getByText('Not valid JSON: Expected double-quoted property name at line 1, column 9. Save stores it as plain text.')).toBeInTheDocument();
        expect(screen.getByRole('textbox')).toHaveValue('{"a": 1,}');
        type('{"a": 2}');
        expect(screen.queryByText(/Not valid JSON/)).toBeNull();
    });

    it('says a JSON column holds JSON only', () => {
        render(<Field initial='{"a": 1}' dbType="jsonb" />);
        type('oops');
        expect(screen.getByText(/^Not valid JSON: .+\. This column holds JSON only\.$/)).toBeInTheDocument();
    });

    it('says nothing about text that never was JSON', () => {
        render(<Field initial="some notes" dbType="nvarchar(max)" />);
        type('{ a brace');
        expect(screen.queryByText(/Not valid JSON/)).toBeNull();
    });
});
