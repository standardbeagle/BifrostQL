import { useCallback, useLayoutEffect, useRef } from 'react';
import type React from 'react';

/**
 * The APG data grid keyboard model (https://www.w3.org/WAI/ARIA/apg/patterns/grid/)
 * for a `<table>`: the grid is ONE Tab stop. UI-053.
 *
 * - Exactly one cell has tabindex 0 (the last one focused; the first data cell
 *   before that). Every other cell, and every link, button or input inside a
 *   cell, has tabindex -1, so Tab enters the grid once and the next Tab leaves.
 * - Arrow keys move between cells; Home/End go to the row's first/last cell,
 *   Ctrl+Home/Ctrl+End to the grid's first/last cell.
 * - Enter or F2 on a cell with controls moves focus to its first control; Tab
 *   then moves among that cell's controls. Escape or F2 returns to the cell.
 *   A cell marked `data-inline-edit` leaves F2 to its row (it opens the
 *   inline editor), and a cell with no controls leaves Enter to its row.
 *
 * - Ctrl+C (Cmd+C) on a focused cell calls `onCopy` with that cell, unless
 *   the user has selected text, which the browser copies as usual (G-10).
 *
 * The hook owns tabindex inside the table's cells: it rewrites them after each
 * render and whenever rows are added or removed, so a control that mounts with
 * tabIndex 0 is pulled out of the Tab order. A control rendered with
 * tabindex -1 stays out of it even when its cell is entered.
 *
 * A windowed body (R2-20: a 1000-row page renders only the rows near the
 * scroll box) works the same: rows are addressed by their place in the whole
 * page (`data-row-index` on each body row, spacer rows marked
 * `data-grid-spacer` are skipped), and a move to a row outside the window asks
 * `revealRow` to render it, then focuses it once it is in the DOM.
 */

const CONTROLS = 'a[href],button,input,select,textarea,[tabindex],[contenteditable="true"]';

/**
 * A cell's place in the whole grid: `row` counts header rows first, then body
 * rows by their index in the page, whether or not they are rendered.
 */
interface Position { row: number; col: number }

export interface GridKeyboard {
    /** Spread onto the `<table>`. */
    gridProps: {
        role: 'grid';
        onFocus: React.FocusEventHandler<HTMLTableElement>;
        onBlur: React.FocusEventHandler<HTMLTableElement>;
        onKeyDownCapture: React.KeyboardEventHandler<HTMLTableElement>;
        onKeyDown: React.KeyboardEventHandler<HTMLTableElement>;
    };
    /** Focus a row's cell in the current column (the row's own focus target). */
    focusRow: (row: HTMLTableRowElement) => void;
}

function cellOf(table: HTMLTableElement, el: EventTarget | null): HTMLTableCellElement | null {
    if (!(el instanceof Element)) return null;
    const cell = el.closest('td,th');
    return cell instanceof HTMLTableCellElement && cell.closest('table') === table ? cell : null;
}

/** The table's rows that hold cells: spacer rows of a windowed body left out. */
function gridRows(table: HTMLTableElement): HTMLTableRowElement[] {
    return [...table.rows].filter((r) => !r.hasAttribute('data-grid-spacer'));
}

function headCount(table: HTMLTableElement): number {
    return table.tHead ? table.tHead.rows.length : 0;
}

/** A rendered row's place in the whole grid ({@link Position}.row). */
function logicalRow(table: HTMLTableElement, row: HTMLTableRowElement, rows = gridRows(table)): number {
    const index = row.dataset.rowIndex;
    return index !== undefined ? headCount(table) + Number(index) : rows.indexOf(row);
}

/** The rendered row at a place in the whole grid, or undefined when it is outside the window. */
function rowAt(table: HTMLTableElement, logical: number): HTMLTableRowElement | undefined {
    const rows = gridRows(table);
    return rows.find((r) => logicalRow(table, r, rows) === logical);
}

function positionOf(cell: HTMLTableCellElement): Position {
    const row = cell.parentElement as HTMLTableRowElement;
    return { row: logicalRow(row.closest('table')!, row), col: cell.cellIndex };
}

function cellAt(row: HTMLTableRowElement | undefined, col: number): HTMLTableCellElement | undefined {
    if (!row || row.cells.length === 0) return undefined;
    return row.cells[Math.min(Math.max(col, 0), row.cells.length - 1)];
}

function controlsOf(cell: HTMLTableCellElement): HTMLElement[] {
    return [...cell.querySelectorAll<HTMLElement>(CONTROLS)].filter(
        (el) => el.dataset.gridTabindex !== 'skip' && !(el as HTMLButtonElement).disabled && cellOf(cell.closest('table')!, el) === cell,
    );
}

function setTabIndex(el: HTMLElement, value: '0' | '-1') {
    if (el.getAttribute('tabindex') !== value) el.setAttribute('tabindex', value);
}

export interface GridKeyboardOptions {
    /** Copy the focused cell (Ctrl+C / Cmd+C on a cell, not on a control inside it). */
    onCopy?: (cell: HTMLTableCellElement) => void;
    /**
     * A windowed body: the page's body row count (rendered or not), and how to
     * bring a body row (0-based in the page) into the DOM. Without it every
     * row is taken to be rendered.
     */
    rowCount?: number;
    revealRow?: (index: number) => void;
}

/** @param containerRef an element that contains the grid's `<table role="grid">`. */
export function useGridKeyboard(containerRef: React.RefObject<HTMLElement | null>, options: GridKeyboardOptions = {}): GridKeyboard {
    const onCopy = useRef(options.onCopy);
    const windowing = useRef({ rowCount: options.rowCount, revealRow: options.revealRow });
    useLayoutEffect(() => {
        onCopy.current = options.onCopy;
        windowing.current = { rowCount: options.rowCount, revealRow: options.revealRow };
    });
    const position = useRef<Position | null>(null);
    // A move to a row outside the window: focused once the row renders.
    const pending = useRef<Position | null>(null);
    const entered = useRef(false);
    const observed = useRef<HTMLTableElement | null>(null);
    const observer = useRef<MutationObserver | null>(null);

    const findTable = useCallback(
        () => containerRef.current?.querySelector<HTMLTableElement>('table[role="grid"]') ?? null,
        [containerRef],
    );

    const activeCell = useCallback((table: HTMLTableElement): HTMLTableCellElement | null => {
        const rows = gridRows(table);
        if (rows.length === 0) return null;
        const pos = position.current ?? { row: Math.min(headCount(table), rows.length - 1), col: 0 };
        // The active row scrolled out of the window: the nearest rendered row
        // below it (or the last) keeps the grid's one Tab stop.
        const row = rows.find((r) => logicalRow(table, r, rows) === pos.row)
            ?? rows.find((r) => logicalRow(table, r, rows) > pos.row && r.dataset.rowIndex !== undefined)
            ?? rows[rows.length - 1];
        return cellAt(row, pos.col) ?? null;
    }, []);

    const apply = useCallback(() => {
        const table = findTable();
        if (!table) return;
        const active = activeCell(table);
        for (const row of table.rows) {
            for (const cell of row.cells) setTabIndex(cell, cell === active && !entered.current ? '0' : '-1');
        }
        for (const el of table.querySelectorAll<HTMLElement>(CONTROLS)) {
            if (el instanceof HTMLTableCellElement) continue;
            if (el.dataset.gridTabindex === undefined) {
                // First sight: a control its author kept out of the Tab order stays out.
                el.dataset.gridTabindex = el.getAttribute('tabindex') === '-1' ? 'skip' : 'managed';
            }
            if (el.dataset.gridTabindex === 'skip') continue;
            setTabIndex(el, entered.current && cellOf(table, el) === active ? '0' : '-1');
        }
    }, [findTable, activeCell]);

    // After every render, and whenever rows or controls mount (a page loads, an
    // inline editor opens), put the tab order back to one stop.
    useLayoutEffect(() => {
        const table = findTable();
        if (table !== observed.current) {
            observer.current?.disconnect();
            observed.current = table;
            if (table) {
                observer.current = new MutationObserver(apply);
                observer.current.observe(table, { childList: true, subtree: true });
            }
        }
        apply();
        // A row asked for outside the window has rendered: focus it.
        const want = pending.current;
        if (want && table) {
            const cell = cellAt(rowAt(table, want.row), want.col);
            if (cell) {
                pending.current = null;
                cell.focus();
            }
        }
    });
    // Forget the observed table too: a remount (StrictMode, Activity) finds the same table, and with
    // `observed` still pointing at it the effect above never made a new observer.
    useLayoutEffect(() => () => {
        observer.current?.disconnect();
        observer.current = null;
        observed.current = null;
    }, []);

    const focusCell = useCallback((cell: HTMLTableCellElement | null | undefined) => {
        cell?.focus();
    }, []);

    const onFocus = useCallback<React.FocusEventHandler<HTMLTableElement>>((e) => {
        const cell = cellOf(e.currentTarget, e.target);
        if (!cell) return;
        position.current = positionOf(cell);
        entered.current = (e.target as Element) !== cell;
        apply();
    }, [apply]);

    const onBlur = useCallback<React.FocusEventHandler<HTMLTableElement>>((e) => {
        if (!entered.current) return;
        const next = cellOf(e.currentTarget, e.relatedTarget);
        if (next && position.current && positionOf(next).row === position.current.row && positionOf(next).col === position.current.col) return;
        entered.current = false;
        apply();
    }, [apply]);

    const onKeyDownCapture = useCallback<React.KeyboardEventHandler<HTMLTableElement>>((e) => {
        const table = e.currentTarget;
        const cell = cellOf(table, e.target);
        if (!cell || e.target !== cell) return;
        if ((e.key === 'c' || e.key === 'C') && (e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey) {
            // Selected text is the user's own copy; leave it to the browser.
            if (!onCopy.current || window.getSelection()?.toString()) return;
            e.preventDefault();
            e.stopPropagation();
            onCopy.current(cell);
            return;
        }
        if (e.altKey || e.metaKey) return;
        const { row, col } = positionOf(cell);
        const rows = gridRows(table);
        // The grid's last row: the page's last body row, rendered or not.
        const { rowCount, revealRow } = windowing.current;
        const last = Math.max(
            logicalRow(table, rows[rows.length - 1], rows),
            rowCount !== undefined ? headCount(table) + rowCount - 1 : 0,
        );
        const at = (r: number, c: number): HTMLTableCellElement | undefined => {
            const target = Math.min(Math.max(r, 0), last);
            const found = cellAt(rowAt(table, target), c);
            if (!found && revealRow && target >= headCount(table)) {
                // Outside the window: render it, and focus it when it lands.
                pending.current = { row: target, col: c };
                revealRow(target - headCount(table));
            }
            return found;
        };
        let next: HTMLTableCellElement | undefined;
        switch (e.key) {
            case 'ArrowRight': next = at(row, col + 1); break;
            case 'ArrowLeft': next = at(row, col - 1); break;
            case 'ArrowDown': next = at(row + 1, col); break;
            case 'ArrowUp': next = at(row - 1, col); break;
            case 'Home': next = e.ctrlKey ? at(0, 0) : at(row, 0); break;
            case 'End': next = at(e.ctrlKey ? last : row, Number.MAX_SAFE_INTEGER); break;
            case 'Enter':
            case 'F2': {
                if (e.key === 'F2' && cell.hasAttribute('data-inline-edit')) return;
                const [first] = controlsOf(cell);
                if (!first) return;
                e.preventDefault();
                e.stopPropagation();
                entered.current = true;
                apply();
                first.focus();
                return;
            }
            default:
                return;
        }
        e.preventDefault();
        e.stopPropagation();
        if (next) pending.current = null;
        focusCell(next);
    }, [apply, focusCell]);

    const onKeyDown = useCallback<React.KeyboardEventHandler<HTMLTableElement>>((e) => {
        if (e.key !== 'Escape' && e.key !== 'F2') return;
        const table = e.currentTarget;
        // Only keys from a control inside a cell; a portalled popup's Escape is its own.
        if (!(e.target instanceof Node) || !table.contains(e.target)) return;
        const cell = cellOf(table, e.target);
        if (!cell || e.target === cell) return;
        e.preventDefault();
        focusCell(cell);
    }, [focusCell]);

    const focusRow = useCallback((row: HTMLTableRowElement) => {
        const col = position.current?.col ?? 0;
        focusCell(row.cells[Math.min(col, row.cells.length - 1)]);
    }, [focusCell]);

    return { gridProps: { role: 'grid', onFocus, onBlur, onKeyDownCapture, onKeyDown }, focusRow };
}
