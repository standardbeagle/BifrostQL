import { describe, it, expect, afterEach } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { useRef, useState } from 'react';
import { useGridKeyboard } from './useGridKeyboard';

// UI-053: every row, link and button in the grid was its own Tab stop, so
// crossing a 50-row page took hundreds of Tabs.
function Grid({ extra = false }: { extra?: boolean }) {
    const ref = useRef<HTMLDivElement>(null);
    const grid = useGridKeyboard(ref);
    return (
        <div ref={ref}>
            <table {...grid.gridProps} aria-label="People">
                <thead>
                    <tr><th>Name <button>Sort</button></th><th>Team</th><th>Notes</th></tr>
                </thead>
                <tbody>
                    <tr>
                        <td>Ada</td>
                        <td><a href="#t1">Team 1</a></td>
                        <td data-inline-edit="true"><button>Open</button><button tabIndex={-1}>Hidden</button></td>
                    </tr>
                    <tr>
                        <td>Bob</td>
                        <td><a href="#t2">Team 2</a></td>
                        <td>{extra && <button>Late</button>}</td>
                    </tr>
                </tbody>
            </table>
        </div>
    );
}

function Toggle() {
    const [extra, setExtra] = useState(false);
    return <><Grid extra={extra} /><button onClick={() => setExtra(true)}>Add</button></>;
}

const tabStops = () => [...screen.getByRole('grid').querySelectorAll('[tabindex="0"]')];
const cell = (text: string) => screen.getByText(text).closest('td,th') as HTMLElement;

describe('useGridKeyboard', () => {
    afterEach(cleanup);

    it('makes the grid one Tab stop: the first data cell', () => {
        render(<Grid />);
        expect(tabStops()).toEqual([cell('Ada')]);
        expect(screen.getByRole('link', { name: 'Team 1' })).toHaveAttribute('tabindex', '-1');
        expect(screen.getByRole('button', { name: 'Sort' })).toHaveAttribute('tabindex', '-1');
    });

    it('arrow keys, Home/End and Ctrl+Home/End move focus and the Tab stop between cells', () => {
        render(<Grid />);
        cell('Ada').focus();
        fireEvent.keyDown(cell('Ada'), { key: 'ArrowRight' });
        expect(document.activeElement).toBe(cell('Team 1'));
        fireEvent.keyDown(cell('Team 1'), { key: 'ArrowDown' });
        expect(document.activeElement).toBe(cell('Team 2'));
        expect(tabStops()).toEqual([cell('Team 2')]);
        fireEvent.keyDown(cell('Team 2'), { key: 'ArrowUp' });
        fireEvent.keyDown(cell('Team 1'), { key: 'ArrowUp' });
        expect(document.activeElement).toBe(cell('Team'));
        fireEvent.keyDown(cell('Team'), { key: 'End', ctrlKey: true });
        expect(document.activeElement).toBe(cell('Bob').parentElement!.lastElementChild);
        fireEvent.keyDown(document.activeElement!, { key: 'Home' });
        expect(document.activeElement).toBe(cell('Bob'));
        fireEvent.keyDown(cell('Bob'), { key: 'Home', ctrlKey: true });
        expect(document.activeElement).toBe(document.querySelector('th'));
    });

    it('Enter goes into a cell\'s controls and Escape comes back to the cell', () => {
        render(<Grid />);
        const team = cell('Team 1');
        team.focus();
        fireEvent.keyDown(team, { key: 'Enter' });
        const link = screen.getByRole('link', { name: 'Team 1' });
        expect(document.activeElement).toBe(link);
        expect(link).toHaveAttribute('tabindex', '0');
        expect(team).toHaveAttribute('tabindex', '-1');
        fireEvent.keyDown(link, { key: 'Escape' });
        expect(document.activeElement).toBe(team);
        expect(tabStops()).toEqual([team]);
    });

    it('F2 goes into controls but leaves an inline-edit cell to its row; authored tabindex -1 stays out', () => {
        render(<Grid />);
        const team = cell('Team 1');
        team.focus();
        fireEvent.keyDown(team, { key: 'F2' });
        expect(document.activeElement).toBe(screen.getByRole('link', { name: 'Team 1' }));
        fireEvent.keyDown(document.activeElement!, { key: 'F2' });
        expect(document.activeElement).toBe(team);

        const notes = cell('Open');
        notes.focus();
        expect(fireEvent.keyDown(notes, { key: 'F2' })).toBe(true); // not handled here
        expect(document.activeElement).toBe(notes);
        fireEvent.keyDown(notes, { key: 'Enter' });
        expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Open' }));
        expect(screen.getByRole('button', { name: 'Hidden' })).toHaveAttribute('tabindex', '-1');
    });

    it('a control that mounts later is pulled out of the Tab order', () => {
        render(<Toggle />);
        fireEvent.click(screen.getByRole('button', { name: 'Add' }));
        expect(screen.getByRole('button', { name: 'Late' })).toHaveAttribute('tabindex', '-1');
        expect(tabStops()).toHaveLength(1);
    });
});
