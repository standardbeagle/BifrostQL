// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { DbaContentHit, DbaSearchContent, DbaSearchHit, DbaSearchResult, DbaSection } from '../dba/types';
import { splitProblems } from '../split-layout.testkit';

const hit = (kind: DbaSearchHit['kind'], name: string, extra: Partial<DbaSearchHit> = {}): DbaSearchHit => ({
  kind, subKind: null, schema: 'main', table: null, name, dataType: null, family: null, detail: null, matchedIn: 'name',
  snippet: null, definition: null, hiddenInApi: false, graphQlTable: null, ...extra,
});

const content = (extra: Partial<DbaSearchContent> = {}): DbaSearchContent => ({
  state: 'searched', reason: null, databaseBytes: 1024, limitBytes: 524_288_000, tablesSearched: 2, tablesTotal: 2,
  timedOut: false, truncated: false, hits: [], tables: [], ...extra,
});

const rowHit: DbaContentHit = {
  schema: 'main', table: 'order_lines', column: 'note', family: 'text', snippet: 'ships to Acme Corp tomorrow', keyText: '9007199254740993, 2',
  key: [{ column: 'order_id', graphQlColumn: 'orderId', value: '9007199254740993' }, { column: 'line', graphQlColumn: 'line', value: 2 }],
  graphQlTable: 'orderLines',
};

const result = (extra: Partial<DbaSearchResult> = {}): DbaSection<DbaSearchResult> => ({
  status: 'ok',
  unavailable: null,
  partial: [],
  data: {
    hits: [
      hit('table', 'customers', { graphQlTable: 'customers' }),
      hit('column', 'email', { table: 'customers', dataType: 'TEXT', family: 'text', graphQlTable: 'customers', detail: '→ accounts.email' }),
      hit('view', 'active_customers', { matchedIn: 'definition', snippet: '…FROM customers WHERE active…', definition: 'CREATE VIEW active_customers AS SELECT * FROM customers WHERE active = 1' }),
    ],
    total: 3,
    truncated: false,
    facets: {
      kinds: [{ value: 'column', count: 1 }, { value: 'content', count: 1 }],
      schemas: [{ value: 'main', count: 4 }],
      tables: [{ value: 'main.customers', count: 2 }],
      families: [{ value: 'text', count: 2 }],
    },
    content: content({ hits: [rowHit] }),
    ...extra,
  },
});

let answer: DbaSection<DbaSearchResult> = result();
const search = vi.fn((_payload: Record<string, unknown>, _o?: unknown) => Promise.resolve(answer));
vi.mock('../dba/dba-bridge', () => ({ dbaSearch: (payload: Record<string, unknown>, o: unknown) => search(payload, o) }));

const { GlobalSearch, SEARCH_DEBOUNCE_MS, highlight, rowFilter } = await import('./GlobalSearch');
const { SCHEMA_RELOADED_EVENT } = await import('../lib/schema-reload');

afterEach(() => { cleanup(); search.mockClear(); answer = result(); });

const waitForSearch = (times: number) => vi.waitFor(() => expect(search).toHaveBeenCalledTimes(times), { timeout: SEARCH_DEBOUNCE_MS * 10 });

describe('GlobalSearch', () => {
  it('sends the parsed box after typing pauses, groups hits by kind and jumps to a table', async () => {
    const openTable = vi.fn();
    const onClose = vi.fn();
    render(<GlobalSearch open onClose={onClose} navigation={{ openTable }} />);
    const input = screen.getByRole('searchbox', { name: 'Search' });
    expect(document.activeElement).toBe(input);

    fireEvent.change(input, { target: { value: 'customer* -backup' } });
    expect(search).not.toHaveBeenCalled();
    await waitForSearch(1);
    expect(search.mock.calls[0][0]).toEqual({
      clauses: [
        { negated: false, anyOf: [{ field: 'any', text: 'customer', mode: 'prefix' }] },
        { negated: true, anyOf: [{ field: 'any', text: 'backup', mode: 'contains' }] },
      ],
      limit: 200,
    });

    expect(await screen.findByText('3 schema objects, 1 row.')).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Tables (1)' })).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Columns (1)' })).toBeTruthy();
    const views = screen.getByRole('region', { name: 'Views (1)' });
    expect(within(views).getByText('in definition')).toBeTruthy();
    // A column shows where its key points (the column search's detail line).
    expect(within(screen.getByRole('region', { name: 'Columns (1)' })).getByText('→ accounts.email')).toBeTruthy();
    // The match is marked in the name.
    expect(screen.getAllByText('customer', { selector: 'mark' }).length).toBeGreaterThan(0);

    fireEvent.click(screen.getAllByRole('button', { name: 'Open table customers in the Data pane' })[0]);
    expect(openTable).toHaveBeenCalledWith('customers');
    expect(onClose).toHaveBeenCalled();
  });

  it('opens the exact row of a content hit with an _eq on every key column, the bigint as its text', async () => {
    const openTable = vi.fn();
    render(<GlobalSearch open initialQuery='"acme corp"' onClose={vi.fn()} navigation={{ openTable }} />);
    await waitForSearch(1);
    const rows = await screen.findByRole('region', { name: 'Rows (1)' });
    expect(within(rows).getByText('Acme Corp', { selector: 'mark' })).toBeTruthy();
    fireEvent.click(within(rows).getByRole('button', { name: 'Open row 9007199254740993, 2 of order_lines in the Data pane' }));
    expect(openTable).toHaveBeenCalledWith('orderLines', [
      { column: 'orderId', operator: '_eq', value: '9007199254740993' },
      { column: 'line', operator: '_eq', value: 2 },
    ]);
  });

  it('a row with no key cannot be opened', () => {
    expect(rowFilter({ ...rowHit, key: [] })).toBeNull();
  });

  it('says why content search is off for a large database', async () => {
    answer = result({ content: content({ state: 'too-large', reason: 'Content search is off: 4.2 GB is over the 500 MB limit. Add in:<table> to search one table\'s rows.', databaseBytes: 4.2e9 }) });
    render(<GlobalSearch open initialQuery="email" onClose={vi.fn()} />);
    expect(await screen.findByText(/Content search is off: 4\.2 GB is over the 500 MB limit/)).toBeTruthy();
    expect(screen.getByText('3 schema objects.')).toBeTruthy();
  });

  it('narrows on a facet click by adding its operator to the box', async () => {
    render(<GlobalSearch open initialQuery="email" onClose={vi.fn()} />);
    await waitForSearch(1);
    fireEvent.click(await screen.findByRole('button', { name: /^Narrow to kind\s*Columns\s*1$/ }));
    const input = screen.getByRole<HTMLInputElement>('searchbox', { name: 'Search' });
    expect(input.value).toBe('email kind:column');
    fireEvent.click(screen.getByRole('button', { name: /^Narrow to table\s*main\.customers\s*2$/ }));
    expect(input.value).toBe('email kind:column in:main.customers');
    await waitForSearch(2);
    expect(search.mock.calls[search.mock.calls.length - 1][0]).toMatchObject({ kinds: ['column'], tables: ['main.customers'] });
  });

  it('keeps the advanced panel and the box in step both ways', async () => {
    render(<GlobalSearch open initialQuery="email" onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole('button', { name: 'Advanced' }));
    const panel = screen.getByRole('form', { name: 'Advanced search' });
    const input = screen.getByRole<HTMLInputElement>('searchbox', { name: 'Search' });

    fireEvent.click(within(panel).getByLabelText('Procedures'));
    fireEvent.click(within(panel).getByLabelText('Search row data'));
    expect(input.value).toBe('email kind:procedure -content');

    fireEvent.change(input, { target: { value: 'email schema:sales match:prefix' } });
    expect(within(panel).getByLabelText<HTMLInputElement>('Schema').value).toBe('sales');
    expect(within(panel).getByLabelText<HTMLSelectElement>('Match names').value).toBe('prefix');
    expect(within(panel).getByLabelText<HTMLInputElement>('Search row data').checked).toBe(true);
    expect(within(panel).getByLabelText<HTMLInputElement>('Procedures').checked).toBe(false);
  });

  it('shows chips for the operators, hints at an unknown one, and a chip removes its token', () => {
    render(<GlobalSearch open initialQuery="table:orders foo:bar" onClose={vi.fn()} />);
    const chips = screen.getByRole('list', { name: 'Search terms' });
    expect(within(chips).getByText('table: orders')).toBeTruthy();
    expect(screen.getByText('"foo:" is not an operator, so "foo:bar" is searched as text.')).toBeTruthy();
    fireEvent.click(within(chips).getByRole('button', { name: 'Remove table: orders' }));
    expect(screen.getByRole<HTMLInputElement>('searchbox', { name: 'Search' }).value).toBe('foo:bar');
  });

  it('moves through results with the arrow keys, opens one with Enter and closes on Escape', async () => {
    const openTable = vi.fn();
    const onClose = vi.fn();
    render(<GlobalSearch open initialQuery="customers" onClose={onClose} navigation={{ openTable }} />);
    const input = screen.getByRole('searchbox', { name: 'Search' });
    await screen.findByText('3 schema objects, 1 row.');
    fireEvent.keyDown(input, { key: 'ArrowDown' });
    const first = document.activeElement as HTMLElement;
    expect(first.getAttribute('data-kind')).toBe('table');
    // Groups follow the kind order (tables, views, columns), whatever order the hits came in.
    fireEvent.keyDown(first, { key: 'ArrowDown' });
    expect((document.activeElement as HTMLElement).getAttribute('data-kind')).toBe('view');
    fireEvent.keyDown(document.activeElement!, { key: 'ArrowUp' });
    fireEvent.keyDown(document.activeElement!, { key: 'ArrowUp' });
    expect(document.activeElement).toBe(input);

    fireEvent.keyDown(input, { key: 'ArrowDown' });
    fireEvent.keyDown(document.activeElement!, { key: 'Enter' });
    expect(openTable).toHaveBeenCalledWith('customers');
    expect(onClose).toHaveBeenCalledTimes(1);

    fireEvent.keyDown(input, { key: 'Escape' });
    expect(onClose).toHaveBeenCalledTimes(2);
  });

  it('Enter on a hit with no table shows its definition', async () => {
    render(<GlobalSearch open initialQuery="customers" onClose={vi.fn()} />);
    await screen.findByText('3 schema objects, 1 row.');
    const view = screen.getByRole('region', { name: 'Views (1)' }).querySelector<HTMLElement>('[data-search-hit]')!;
    fireEvent.keyDown(view, { key: 'Enter' });
    expect(screen.getByLabelText('Definition of main.active_customers').textContent).toContain('CREATE VIEW active_customers');
  });

  it('searches again after a schema reload', async () => {
    render(<GlobalSearch open initialQuery="email" onClose={vi.fn()} />);
    await waitForSearch(1);
    act(() => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 3 } })); });
    await waitForSearch(2);
  });

  it('sends nothing for an empty box and shows how to start', () => {
    render(<GlobalSearch open onClose={vi.fn()} />);
    expect(screen.getByText(/Type a name, a phrase in quotes/)).toBeTruthy();
    expect(search).not.toHaveBeenCalled();
  });

  it('lays facets and results out with the shared narrow-window split', async () => {
    render(<GlobalSearch open initialQuery="email" onClose={vi.fn()} />);
    const side = screen.getByRole('navigation', { name: 'Narrow the search' });
    const row = side.parentElement!;
    const main = row.querySelector<HTMLElement>('.bifrost-split__main')!;
    expect(splitProblems(row, side, main)).toEqual([]);
  });

  it('returns focus to the opener when it closes', () => {
    const opener = document.createElement('button');
    document.body.appendChild(opener);
    opener.focus();
    const { rerender } = render(<GlobalSearch open onClose={vi.fn()} />);
    expect(document.activeElement).not.toBe(opener);
    rerender(<GlobalSearch open={false} onClose={vi.fn()} />);
    expect(document.activeElement).toBe(opener);
    opener.remove();
  });
});

describe('highlight', () => {
  it('marks every term case-insensitively and leaves regex characters literal', () => {
    const { container } = render(<p>{highlight('a.b A.B axb', ['a.b'])}</p>);
    expect([...container.querySelectorAll('mark')].map((m) => m.textContent)).toEqual(['a.b', 'A.B']);
  });
});
