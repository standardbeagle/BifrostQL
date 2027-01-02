import { describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { ContentPanel, type ContentPanelTarget } from './content-panel';

vi.mock('../hooks/useToast', () => ({ useToast: () => ({ toast: vi.fn() }) }));

const row = (key: string, address: string | null, over: Partial<ContentPanelTarget> = {}): ContentPanelTarget => ({
    value: address ?? '/?p=12',
    columnName: 'guid',
    columnLabel: 'Guid',
    dbType: 'varchar(255)',
    rowKey: key,
    isReadOnly: true,
    imageAddress: address,
    ...over,
});
const panel = (target: ContentPanelTarget | null) => (
    <ContentPanel target={target} onClose={() => {}} onNavigate={() => {}} canNavigatePrev canNavigateNext />
);
const FIRST = 'https://ridge.example/a.jpg';
const SECOND = 'https://elsewhere.example:8443/b.jpg';

// The address names any server: moving to another row must not call it.
describe('ContentPanel pictures', () => {
    it('loads the picture that was opened, and asks before loading the next row one', () => {
        const { rerender } = render(panel(row('1', FIRST)));
        expect(screen.getByRole('img')).toHaveAttribute('src', FIRST);

        rerender(panel(row('2', SECOND)));
        expect(document.querySelector('img')).toBeNull();
        fireEvent.click(screen.getByRole('button', { name: 'Show picture from elsewhere.example:8443' }));
        expect(screen.getByRole('img')).toHaveAttribute('src', SECOND);

        rerender(panel(row('1', FIRST)));
        expect(screen.getByRole('img')).toHaveAttribute('src', FIRST);
    });

    it('asks for a picture reached from a row that had none', () => {
        const { rerender } = render(panel(row('1', null)));
        rerender(panel(row('2', SECOND)));
        expect(document.querySelector('img')).toBeNull();
        expect(screen.getByRole('button', { name: /^Show picture from/ })).toBeInTheDocument();
    });

    it('loads the opened picture when its value arrives after the panel', () => {
        const { rerender } = render(panel(row('1', null, { loading: true })));
        rerender(panel(row('1', FIRST)));
        expect(screen.getByRole('img')).toHaveAttribute('src', FIRST);
    });

    it('forgets what was shown once the panel closes', () => {
        const { rerender } = render(panel(row('1', FIRST)));
        rerender(panel(null));
        rerender(panel(row('2', SECOND)));
        expect(screen.getByRole('img')).toHaveAttribute('src', SECOND);
    });
});
