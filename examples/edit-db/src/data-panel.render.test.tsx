import { describe, it, expect, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { Table } from './types/schema';

let params: Record<string, string> = {};
vi.mock('./lib/router', () => ({
    useParams: () => params,
    Link: ({ to, children, className }: { to: string; children: React.ReactNode; className?: string }) => <a href={to} className={className}>{children}</a>,
}));
vi.mock('./table-view', () => ({ TableView: ({ routeGrid }: { routeGrid?: boolean }) => <div data-testid="grid" data-route-grid={String(!!routeGrid)} /> }));

const table = (name: string, label: string, primaryKeys: string[]): Table => ({
    dbName: name, graphQlName: name, name, label, labelColumn: '', primaryKeys, isEditable: true, metadata: {},
    singleJoins: [], multiJoins: [], columns: [],
});
const tables = [table('tags', 'Tags', ['tag_id']), table('products', 'Products', ['product_id']), table('enrollment', 'Enrollment', ['student_id', 'course_id'])];
vi.mock('./hooks/useSchema', () => ({ useSchema: () => ({ loading: false, error: null, data: tables }) }));

import { DataPanel } from './data-panel';

// UI-014: a tag chip opened tags filtered to one product with nothing saying so.
describe('DataPanel drill scope', () => {
    it('says which parent row the grid is limited to, with a way back to the whole table', () => {
        params = { table: 'tags', filterTable: 'products', id: '3' };
        render(<DataPanel />);
        const scope = screen.getByTestId('drill-scope');
        expect(scope).toHaveTextContent('Tags linked to Products #3');
        expect(screen.getByRole('link', { name: 'Show all Tags' })).toHaveAttribute('href', '/tags');
    });

    it('reads a composite parent key as its values', () => {
        params = { table: 'tags', filterTable: 'enrollment', id: '7::2' };
        render(<DataPanel />);
        expect(screen.getByTestId('drill-scope')).toHaveTextContent('Tags linked to Enrollment #7, 2');
    });

    // The header's quick search belongs to the grid the route opened.
    it('tells the grid it is the one the route opened', () => {
        params = { table: 'tags', filterTable: 'products', id: '3' };
        render(<DataPanel />);
        expect(screen.getByTestId('grid')).toHaveAttribute('data-route-grid', 'true');
    });

    it('shows no scope on the whole table', () => {
        params = { table: 'tags' };
        render(<DataPanel />);
        expect(screen.queryByTestId('drill-scope')).toBeNull();
    });
});

// UI-022: /no_such_table showed a humanized "No Such Table" heading.
describe('DataPanel unknown table', () => {
    it('says the table does not exist and links back to the list', () => {
        params = { table: 'no_such_table' };
        render(<DataPanel />);
        expect(screen.getByRole('status')).toHaveTextContent('There is no table named "no_such_table" in this database.');
        expect(screen.getByRole('link', { name: 'Back to the table list' })).toHaveAttribute('href', '/');
        expect(screen.queryByTestId('grid')).toBeNull();
    });
});
