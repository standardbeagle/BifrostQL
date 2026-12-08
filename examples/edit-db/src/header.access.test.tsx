import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { Header } from './header';

const state = vi.hoisted(() => ({ allowedActions: undefined as string[] | undefined, navigate: (() => {}) as (to: string) => void }));

vi.mock('./hooks/useSchema', () => ({
    useSchema: () => ({
        loading: false,
        error: null,
        data: [{ graphQlName: 'customers', dbName: 'customers', label: 'Customers', isEditable: true, allowedActions: state.allowedActions, columns: [] }],
    }),
}));
vi.mock('./hooks/useColumnNav', () => ({
    useColumnNav: () => ({ columns: [], focusedIndex: 0, focusColumn: vi.fn(), closeColumn: vi.fn() }),
}));
vi.mock('./hooks/useEditorConfig', () => ({ useEditorConfig: () => ({}) }));
vi.mock('./hooks/usePath', () => ({
    useParams: () => ({ table: 'customers' }),
    useNavigate: () => state.navigate,
    useSearchParams: () => ({ search: new URLSearchParams() }),
    useNavigation: () => ({ back: vi.fn(), hasBack: false }),
}));

afterEach(() => {
    cleanup();
    state.allowedActions = undefined;
});

/**
 * G-05: Add opened a blank form for a login that cannot insert, and the
 * refusal came only on Save. Add now stays in place but does nothing, and
 * says why to keyboard and screen-reader users alike.
 */
describe('Header Add with the login grants', () => {
    it('opens a new row when the login can insert', () => {
        const navigate = vi.fn();
        state.navigate = navigate;
        state.allowedActions = ['read', 'create'];
        render(<Header />);

        const add = screen.getByRole('button', { name: 'Add' });
        expect(add.getAttribute('aria-disabled')).toBeNull();
        fireEvent.click(add);
        expect(navigate).toHaveBeenCalledWith('edit/');
    });

    it('is disabled with the reason as its description when the login cannot insert', () => {
        const navigate = vi.fn();
        state.navigate = navigate;
        state.allowedActions = ['read', 'update', 'delete'];
        render(<Header />);

        const add = screen.getByRole('button', { name: 'Add' });
        expect(add.getAttribute('aria-disabled')).toBe('true');
        expect(add.getAttribute('aria-describedby')).toBeTruthy();
        expect(document.getElementById(add.getAttribute('aria-describedby')!)?.textContent)
            .toBe("Your login can't add rows to this table.");
        // Still reachable by keyboard: aria-disabled, not the disabled attribute.
        expect((add as HTMLButtonElement).disabled).toBe(false);
        fireEvent.click(add);
        expect(navigate).not.toHaveBeenCalled();
    });
});
