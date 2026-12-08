import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { Column, Table } from './types/schema';

// UI-012: the quick search ran only on Enter with no hint, silently ignored a
// term the column could not take (the old filter stayed), started on the numeric
// key, and its Filter button did nothing with an empty box.
const navigate = vi.fn();
let search = new URLSearchParams();
let routeTable = 'products';
vi.mock('./hooks/usePath', () => ({
    useParams: () => ({ table: routeTable }),
    useNavigate: () => navigate,
    useSearchParams: () => ({ search }),
    useNavigation: () => ({ back: vi.fn(), hasBack: false }),
}));

const column = (name: string, paramType: string, over: Partial<Column> = {}): Column => ({
    dbName: name, graphQlName: name, name, label: name.charAt(0).toUpperCase() + name.slice(1), paramType, dbType: 'x',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {}, ...over,
});
const products: Table = {
    dbName: 'products', graphQlName: 'products', name: 'products', label: 'Products', labelColumn: 'name',
    primaryKeys: ['id'], isEditable: true, metadata: {}, singleJoins: [], multiJoins: [],
    columns: [column('id', 'Int!', { isPrimaryKey: true }), column('sku', 'String!'), column('name', 'String!')],
};
let current = products;
vi.mock('./hooks/useSchema', () => ({ useSchema: () => ({ loading: false, error: null, data: [current] }) }));
vi.mock('./hooks/useColumnNav', () => ({ useColumnNav: () => ({ columns: [], focusedIndex: 0, focusColumn: vi.fn(), closeColumn: vi.fn() }) }));
vi.mock('./hooks/useEditorConfig', () => ({ useEditorConfig: () => ({}) }));

import { Header } from './header';

beforeEach(() => {
    navigate.mockReset();
    search = new URLSearchParams();
    current = products;
    routeTable = 'products';
});

// UI-022: /no_such_table was headed with a humanized "No Such Table".
describe('Header on an unknown table', () => {
    it('does not dress the name up as a table', () => {
        routeTable = 'no_such_table';
        render(<Header />);
        expect(screen.getByRole('heading', { level: 2 })).toHaveTextContent('Table not found');
        expect(screen.queryByText('No Such Table')).toBeNull();
    });
});

describe('Header quick search', () => {
    // R2-24: at 375 px "Search Full Name, then Enter" was cut to "Search Fu".
    it('gives a narrow window a placeholder that fits and keeps the column in the name', () => {
        const matchMedia = vi.fn((query: string) => ({ matches: query.includes('max-width'), addEventListener: vi.fn(), removeEventListener: vi.fn() }));
        vi.stubGlobal('matchMedia', matchMedia);
        try {
            render(<Header />);
            expect(screen.getByRole('searchbox', { name: 'Search Name' })).toHaveAttribute('placeholder', 'Search');
        } finally {
            vi.unstubAllGlobals();
        }
    });

    it('starts on the label column and says so in the box', () => {
        render(<Header />);
        const box = screen.getByRole('searchbox', { name: 'Search Name' });
        expect(box).toHaveAttribute('placeholder', 'Search Name, then Enter');
        fireEvent.change(box, { target: { value: 'lap' } });
        fireEvent.keyDown(box, { key: 'Enter' });
        expect(JSON.parse(new URLSearchParams(navigate.mock.calls[0][0].slice(1)).get('filter')!)).toEqual(['name', '_contains', 'lap', 'String!']);
    });

    it('says why a term the column cannot take did not search', () => {
        current = { ...products, labelColumn: '', columns: [column('id', 'Int!', { isPrimaryKey: true }), column('qty', 'Int!')] };
        render(<Header />);
        const box = screen.getByRole('searchbox', { name: 'Search Id' });
        fireEvent.change(box, { target: { value: 'abc' } });
        fireEvent.keyDown(box, { key: 'Enter' });
        expect(navigate).not.toHaveBeenCalled();
        expect(screen.getByRole('alert')).toHaveTextContent('Id takes a number; "abc" is not one.');
        expect(box).toHaveAttribute('aria-invalid', 'true');
    });

    // R2-09: Price "5.42", then ">100": the 5.42 filter stayed and the URL did
    // not change. The refusal says the last search still applies and where a
    // comparison goes.
    it('says the last search still applies when a comparison cannot run', () => {
        current = { ...products, columns: [...products.columns, column('price', 'Float!')] };
        search = new URLSearchParams({ filter: '["price","_eq",5.42,"Float!"]' });
        render(<Header />);
        fireEvent.click(screen.getByRole('combobox', { name: 'Search column' }));
        fireEvent.click(screen.getByRole('option', { name: 'Price' }));
        const box = screen.getByRole('searchbox', { name: 'Search Price' });
        fireEvent.change(box, { target: { value: '>100' } });
        fireEvent.keyDown(box, { key: 'Enter' });
        expect(navigate).not.toHaveBeenCalled();
        expect(screen.getByRole('alert')).toHaveTextContent(
            'Price takes a number; ">100" is not one. The rows shown are still from the last search. '
            + "For greater than, less than or a range, use the Price column's filter.");
        expect(box).toHaveAccessibleDescription(/still from the last search/);
    });

    // R2-23: with an empty box Filter was disabled, with no tooltip or hint.
    it('says what to type when Filter is pressed on an empty box, and clears the search from one', () => {
        const { unmount } = render(<Header />);
        const button = screen.getByRole('button', { name: 'Filter' });
        expect(button).toBeEnabled();
        expect(button).toHaveAttribute('title', 'Show the rows whose Name matches the search (Enter does the same)');
        fireEvent.click(button);
        expect(navigate).not.toHaveBeenCalled();
        const box = screen.getByRole('searchbox', { name: 'Search Name' });
        expect(box).toHaveFocus();
        expect(screen.getByRole('status')).toHaveTextContent('Type a value to search Name, then press Enter or Filter.');
        expect(box).toHaveAccessibleDescription('Type a value to search Name, then press Enter or Filter.');
        // Typing takes the hint away.
        fireEvent.change(box, { target: { value: 'x' } });
        expect(screen.queryByRole('status')).toBeNull();
        unmount();

        search = new URLSearchParams({ filter: '["name","_contains","x","String!"]', cf: 'kept' });
        render(<Header />);
        fireEvent.click(screen.getByRole('button', { name: 'Filter' }));
        expect(navigate).toHaveBeenCalledWith('?cf=kept');
    });
});
