// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { DbaColumnHit } from '../types';

const hit = (table: string, column: string, extra: Partial<DbaColumnHit> = {}): DbaColumnHit => ({
  schema: 'main', table, column, dataType: 'text', family: 'text', nullable: true, isPk: false, fkTo: null,
  inModel: true, hiddenInApi: false, label: null, graphQlTable: table, isView: false, ...extra,
});

const rows = [hit('contacts', 'email'), hit('contacts', 'backup_email', { hiddenInApi: true }), hit('customers', 'email')];
const search = vi.fn((_req: unknown, _o?: unknown) => Promise.resolve({ status: 'ok', data: { rows, truncated: true }, unavailable: null, partial: [] }));
vi.mock('../dba-bridge', () => ({ dbaColumnSearch: (req: unknown, o: unknown) => search(req, o) }));

const { ColumnSearchPalette, groupHits, SEARCH_DEBOUNCE_MS } = await import('./ColumnSearchPalette');
const { DbaNavigationContext } = await import('../dba-navigation');

afterEach(() => { cleanup(); search.mockClear(); vi.useRealTimers(); });

describe('groupHits', () => {
  it('groups hits by schema-qualified table in arrival order', () => {
    const groups = groupHits([...rows, hit('contacts', 'zz', { schema: 'other' })]);
    expect(groups.map((g) => [g.key, g.hits.map((h) => h.column)])).toEqual([
      ['main.contacts', ['email', 'backup_email']],
      ['main.customers', ['email']],
      ['other.contacts', ['zz']],
    ]);
  });
});

describe('ColumnSearchPalette', () => {
  it('searches after typing pauses, with the family filter, and jumps to the table', async () => {
    const openTable = vi.fn();
    const focusTable = vi.fn();
    const onClose = vi.fn();
    render(
      <DbaNavigationContext.Provider value={{ openTable, focusTable }}>
        <ColumnSearchPalette open onClose={onClose} />
      </DbaNavigationContext.Provider>,
    );
    const input = screen.getByLabelText('Column name');
    expect(document.activeElement).toBe(input);
    fireEvent.click(screen.getByLabelText('binary'));
    fireEvent.change(input, { target: { value: 'email' } });
    expect(search).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(search).toHaveBeenCalledTimes(1), { timeout: SEARCH_DEBOUNCE_MS * 10 });
    expect(search.mock.calls[0][0]).toMatchObject({ term: 'email', match: 'contains', typeFamilies: ['binary'], includeHidden: true });

    expect(await screen.findByText(/3\+ columns in 2 tables/)).toBeTruthy();
    expect(screen.getByText('hidden in API')).toBeTruthy();

    fireEvent.click(screen.getAllByRole('button', { name: 'Open table customers in the Data pane' })[0]);
    expect(openTable).toHaveBeenCalledWith('customers');
    expect(onClose).toHaveBeenCalled();

    fireEvent.click(screen.getAllByRole('button', { name: 'View diff: compare contacts raw and API rows' })[0]);
    expect(focusTable).toHaveBeenCalledWith({ tab: 'viewdiff', schema: 'main', table: 'contacts' });
  });

  it('closes on Escape and moves through hits with the arrow keys', async () => {
    const onClose = vi.fn();
    render(<DbaNavigationContext.Provider value={{ openTable: vi.fn() }}><ColumnSearchPalette open onClose={onClose} /></DbaNavigationContext.Provider>);
    const input = screen.getByLabelText('Column name');
    fireEvent.change(input, { target: { value: 'email' } });
    await screen.findByText(/3\+ columns/);
    fireEvent.keyDown(input, { key: 'ArrowDown' });
    expect((document.activeElement as HTMLElement).getAttribute('data-dt-hit')).not.toBeNull();
    fireEvent.keyDown(document.activeElement!, { key: 'ArrowUp' });
    expect(document.activeElement).toBe(input);
    fireEvent.keyDown(input, { key: 'Escape' });
    expect(onClose).toHaveBeenCalled();
  });
});
