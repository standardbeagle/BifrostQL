import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { Header } from './header';

const route = vi.hoisted(() => ({ table: undefined as string | undefined, hasBack: false }));

vi.mock('./hooks/useSchema', () => ({
    useSchema: () => ({
        loading: false,
        error: null,
        data: [{ graphQlName: 'customers', dbName: 'customers', label: 'Customers', isEditable: true, columns: [] }],
    }),
}));
vi.mock('./hooks/useColumnNav', () => ({
    useColumnNav: () => ({ columns: [], focusedIndex: 0, focusColumn: vi.fn(), closeColumn: vi.fn() }),
}));
vi.mock('./hooks/useEditorConfig', () => ({ useEditorConfig: () => ({}) }));
vi.mock('./hooks/usePath', () => ({
    useParams: () => ({ table: route.table }),
    useNavigate: () => vi.fn(),
    useSearchParams: () => ({ search: new URLSearchParams() }),
    useNavigation: () => ({ back: vi.fn(), hasBack: route.hasBack }),
}));

afterEach(() => {
    cleanup();
    route.table = undefined;
    route.hasBack = false;
});

/**
 * Before any table was chosen the bar read "(Select)" beside a disabled back
 * chevron, under the start page's own "Select a Table" heading.
 */
describe('Header on the start page', () => {
    it('renders nothing before a table is chosen', () => {
        const { container } = render(<Header />);

        expect(container.textContent).not.toContain('(Select)');
        expect(screen.queryByRole('button', { name: 'Go back' })).toBeNull();
        expect(container.querySelector('section')).toBeNull();
    });

    it('offers only Go back when there is history to return to', () => {
        route.hasBack = true;
        render(<Header />);

        expect((screen.getByRole('button', { name: 'Go back' }) as HTMLButtonElement).disabled).toBe(false);
        expect(screen.queryByRole('heading')).toBeNull();
    });

    it('still names the open table', () => {
        // Control: a table route keeps its heading.
        route.table = 'customers';
        render(<Header />);

        expect(screen.getByRole('heading', { name: 'Customers' })).toBeTruthy();
    });

    it('is a named region, not a second banner beside the host page header', () => {
        route.table = 'customers';
        render(<Header />);

        expect(screen.queryByRole('banner')).toBeNull();
        expect(screen.getByRole('region', { name: 'Table tools' })).toBeTruthy();
    });
});
