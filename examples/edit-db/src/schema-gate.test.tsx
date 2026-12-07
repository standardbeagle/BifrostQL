import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { SchemaContextValue } from './types/schema';

// UI-024: a schema load that failed (the database went away) left the editor on
// "Check your connection string" with no way to try again.
let schemaValue: SchemaContextValue;
vi.mock('./hooks/useSchema', () => ({ useSchema: () => schemaValue }));

const { SchemaGate } = await import('./main-frame');

describe('SchemaGate', () => {
    beforeEach(() => {
        schemaValue = { loading: false, error: null, data: [], findTable: () => undefined };
    });

    it('offers Retry on a failed schema load and re-reads the schema when pressed', () => {
        const retry = vi.fn();
        schemaValue = { ...schemaValue, error: { message: 'Database connection failed.' }, retry };

        render(<SchemaGate><p>editor</p></SchemaGate>);

        expect(screen.getByText('Database connection failed.')).toBeInTheDocument();
        expect(screen.queryByText(/connection string/i)).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
        expect(retry).toHaveBeenCalledTimes(1);
        expect(screen.queryByText('editor')).not.toBeInTheDocument();
    });

    it('renders the editor once the schema is loaded', () => {
        render(<SchemaGate><p>editor</p></SchemaGate>);
        expect(screen.getByText('editor')).toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Retry' })).not.toBeInTheDocument();
    });
});
