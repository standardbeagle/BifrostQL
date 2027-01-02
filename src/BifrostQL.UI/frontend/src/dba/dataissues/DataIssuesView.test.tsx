// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { unmatchedKeyText } from '@standardbeagle/edit-db';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { DbaColumnProfile, DbaOrphans } from '../types';

const orphans: DbaOrphans = {
  linksChecked: 2,
  links: [
    {
      child: { schema: 'main', name: 'sales' },
      parent: { schema: 'main', name: 'products' },
      childColumns: ['product_id'],
      parentColumns: ['id'],
      source: 'inferred',
      enforced: false,
      skipped: null,
      orphanValues: [{ values: [17], count: 2 }],
      orphanRows: 2,
      distinctValues: 1,
      truncated: false,
    },
    {
      child: { schema: 'main', name: 'lines' },
      parent: { schema: 'main', name: 'orders' },
      childColumns: ['order_region', 'order_no'],
      parentColumns: ['region', 'no'],
      source: 'constraint',
      enforced: false,
      skipped: null,
      orphanValues: [{ values: ['eu', '9007199254740993'], count: 1 }],
      orphanRows: 1,
      distinctValues: 1,
      truncated: false,
    },
  ],
};

vi.mock('../dba-bridge', () => ({
  dbaFindOrphans: vi.fn(() => Promise.resolve({ status: 'ok', data: orphans, unavailable: null, partial: [] })),
  dbaFindDuplicates: vi.fn(),
  dbaProfileColumns: vi.fn(),
}));

vi.mock('../../lib/builder-bridge', () => ({
  getBuilderSchema: () => Promise.resolve({
    tables: [
      { schema: 'main', name: 'sales', qualified: 'main.sales', graphQlName: 'sales' },
      { schema: 'main', name: 'products', qualified: 'main.products', graphQlName: 'products' },
      // Same name in another schema: the orphan wording must say which products.
      { schema: 'archive', name: 'products', qualified: 'archive.products', graphQlName: 'archive_products' },
      { schema: 'main', name: 'lines', qualified: 'main.lines', graphQlName: 'lines' },
      { schema: 'main', name: 'orders', qualified: 'main.orders', graphQlName: 'orders' },
    ],
    columns: [
      { table: 'main.sales', name: 'product_id', graphQlName: 'productId', type: 'int', nullable: true, isPrimaryKey: false },
      { table: 'main.sales', name: 'note', graphQlName: 'note', type: 'nvarchar', nullable: true, isPrimaryKey: false },
      { table: 'main.sales', name: 'doc', graphQlName: 'doc', type: 'xml', nullable: true, isPrimaryKey: false },
      { table: 'main.lines', name: 'order_region', graphQlName: 'orderRegion', type: 'text', nullable: false, isPrimaryKey: false },
      { table: 'main.lines', name: 'order_no', graphQlName: 'orderNo', type: 'bigint', nullable: false, isPrimaryKey: false },
    ],
    relationships: [],
  }),
}));

const { DataIssuesView, NullMap, isGroupable, orphanLinksText, orphanRowsFilter, orphanText, sparkline, statLine } = await import('./DataIssuesView');
const { plural } = await import('../../lib/plural');
const bridge = await import('../dba-bridge');
const { DbaNavigationContext } = await import('../dba-navigation');

afterEach(cleanup);

describe('orphan wording and jumps', () => {
  it('says exactly what the grid FK marker says for the same value', () => {
    expect(orphanText([17], 'Products')).toBe(unmatchedKeyText('17', 'Products'));
    expect(orphanText([17], 'Products')).toBe('17 (no matching Products row)');
    expect(orphanText(['eu', 4], 'Orders')).toBe('eu · 4 (no matching Orders row)');
  });

  // The grid mutes a numeric 0 as "no link"; this view reports broken links.
  it('reports the value 0 as a broken link too', () => {
    expect(orphanText([0], 'Products')).toBe('0 (no matching Products row)');
    expect(orphanText(['0'], 'Products')).toBe('0 (no matching Products row)');
  });

  it('filters on every column of a composite link and keeps a BigInt as its string', () => {
    expect(orphanRowsFilter(['orderRegion', 'orderNo'], ['eu', '9007199254740993'])).toEqual([
      { column: 'orderRegion', operator: '_eq', value: 'eu' },
      { column: 'orderNo', operator: '_eq', value: '9007199254740993' },
    ]);
    expect(orphanRowsFilter(['orderRegion', null], ['eu', '1'])).toBeNull();
    expect(orphanRowsFilter(['orderRegion'], ['eu', '1'])).toBeNull();
  });

  it('draws a histogram as a sparkline scaled to its tallest bin', () => {
    expect(sparkline([0, 1, 2, 4])).toBe('▁▂▄█');
    expect(sparkline([0, 0])).toBe('');
  });
});

describe('DataIssuesView orphans', () => {
  it('lists the inferred orphan in the grid wording and opens the filtered rows', async () => {
    const openTable = vi.fn();
    render(
      <DbaNavigationContext.Provider value={{ openTable }}>
        <DataIssuesView />
      </DbaNavigationContext.Provider>,
    );
    const run = await screen.findByRole('button', { name: 'Find orphans in every table' });
    await vi.waitFor(() => expect((run as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(run);

    expect(await screen.findByText('17 (no matching Products (main) row)')).toBeTruthy();
    expect(screen.getByText('inferred by name')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Open rows: the 2 sales rows holding 17' }));
    expect(openTable).toHaveBeenCalledWith('sales', [{ column: 'productId', operator: '_eq', value: 17 }]);

    fireEvent.click(screen.getByRole('button', { name: /Open rows: the 1 lines row holding/ }));
    expect(openTable).toHaveBeenLastCalledWith('lines', [
      { column: 'orderRegion', operator: '_eq', value: 'eu' },
      { column: 'orderNo', operator: '_eq', value: '9007199254740993' },
    ]);
  });

  it('draws the null map on the shared heatmap: one Tab stop, a gridcell per column with its text', () => {
    const column = (name: string, nulls: number, rows: number) => ({ column: name, rows, nulls } as DbaColumnProfile);
    render(<NullMap columns={[column('rating', 0, 40), column('body', 10, 40), column('empty', 0, 0)]} />);
    const grid = screen.getByRole('grid', { name: 'Empty values per column' });
    const cells = within(grid).getAllByRole('gridcell');
    expect(cells.map((c) => c.getAttribute('aria-label'))).toEqual([
      'Empty, rating: rating: 0 NULL (0.0%)',
      'Empty, body: body: 10 NULL (25.0%)',
      'Empty, empty: empty: 0 NULL (0.0%)',
    ]);
    expect(cells.filter((c) => c.tabIndex === 0)).toHaveLength(1);
    expect(within(grid).queryAllByRole('rowheader')).toHaveLength(0);
    expect(within(grid).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['rating', 'body', 'empty']);
  });
});

describe('DataIssuesView duplicates', () => {
  const duplicates = {
    table: { schema: 'main', name: 'sales' }, columns: ['note'], keyColumns: ['id'],
    groups: [
      { values: [null], count: 2, sampleKeys: ['1', '2'] },
      { values: ['NULL'], count: 2, sampleKeys: ['3', '4'] },
    ],
    totalGroups: 2, totalRows: 4, truncated: false,
  };

  it("clears the result and the spinner when the table changes, never showing the last table's rows (H-08)", async () => {
    vi.mocked(bridge.dbaFindDuplicates).mockImplementation(() => Promise.resolve({ status: 'ok', data: duplicates, unavailable: null, partial: [] }) as never);
    render(<DataIssuesView focus={{ tab: 'dataissues', schema: 'main', table: 'sales', nonce: 1 }} />);
    fireEvent.click(screen.getByRole('button', { name: 'Duplicates' }));
    fireEvent.click(await screen.findByRole('checkbox', { name: 'note' }));
    fireEvent.click(screen.getByRole('button', { name: 'Find duplicates' }));
    expect(await screen.findByText('2 duplicated values across 4 rows.')).toBeTruthy();

    // H-05: the SQL NULL group is marked; the text 'NULL' is plain text.
    const cells = screen.getAllByText('NULL');
    expect(cells.map((c) => c.className)).toEqual(['dba-null', 'dba-dt-value']);

    fireEvent.change(screen.getByLabelText('Table'), { target: { value: 'main\u0000lines' } });
    expect(screen.queryByText('2 duplicated values across 4 rows.')).toBeNull();
    expect(screen.queryByText('Loading…')).toBeNull();
    expect(screen.queryByRole('checkbox', { name: 'note' })).toBeNull();
    expect(vi.mocked(bridge.dbaFindDuplicates)).toHaveBeenCalledTimes(1);
  });

  it('offers a column the engine cannot group disabled, saying why (H-07)', async () => {
    render(<DataIssuesView focus={{ tab: 'dataissues', schema: 'main', table: 'sales', nonce: 1 }} />);
    fireEvent.click(screen.getByRole('button', { name: 'Duplicates' }));
    const doc = await screen.findByRole('checkbox', { name: /doc/ });
    expect((doc as HTMLInputElement).disabled).toBe(true);
    expect(screen.getByText(/xml: cannot be compared/)).toBeTruthy();
    expect((screen.getByRole('checkbox', { name: 'note' }) as HTMLInputElement).disabled).toBe(false);
    expect(isGroupable('XML')).toBe(false);
    expect(isGroupable('nvarchar(200)')).toBe(true);
  });
});

describe('wording', () => {
  it('pluralises counts (H-21)', () => {
    expect(plural(1, 'row')).toBe('1 row');
    expect(plural(2, 'row')).toBe('2 rows');
    expect(plural(1, 'duplicated value')).toBe('1 duplicated value');
  });

  it('says one orphan row holds one value', async () => {
    render(<DataIssuesView />);
    const run = await screen.findByRole('button', { name: 'Find orphans in every table' });
    await vi.waitFor(() => expect((run as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(run);
    expect(await screen.findByText('1 row holds 1 value with no matching Orders row.')).toBeTruthy();
    expect(screen.getByText('2 rows hold 1 value with no matching Products (main) row.')).toBeTruthy();
  });

  it("tells SQL NULL from the text 'NULL' in running text: orphan values and the min … max line", () => {
    expect(orphanText([null, 4], 'Orders')).toBe('NULL · 4 (no matching Orders row)');
    expect(orphanText(['NULL', 4], 'Orders')).toBe("'NULL' · 4 (no matching Orders row)");
    const range = (min: string | null) => ({ column: 'note', rows: 3, nulls: 0, min, max: 'zebra', mean: null, p50: null, maxLength: null } as DbaColumnProfile);
    expect(statLine(range(null))).toContain('NULL … zebra');
    expect(statLine(range('NULL'))).toContain("'NULL' … zebra");
  });

  it("marks a SQL NULL top value apart from the text 'NULL' in the profile table", async () => {
    const column = { column: 'note', dataType: 'nvarchar', family: 'text', rows: 4, nulls: 2, distinct: 2, distinctApprox: false, min: null, max: null, mean: null, p50: null, outliers: 0, maxLength: null, minLength: null, blanks: 0, histogram: [], note: null,
      topValues: [{ value: null, count: 2 }, { value: 'NULL', count: 2 }] } as unknown as DbaColumnProfile;
    vi.mocked(bridge.dbaProfileColumns).mockImplementation(() => Promise.resolve({ status: 'ok', data: { rows: 4, sampled: false, sampleNote: null, columns: [column] }, unavailable: null, partial: [] }) as never);
    render(<DataIssuesView focus={{ tab: 'dataissues', schema: 'main', table: 'sales', nonce: 1 }} />);
    fireEvent.click(screen.getByRole('button', { name: 'Profile' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Profile sales' }));
    const row = (await screen.findByRole('rowheader', { name: 'note' })).closest('tr')!;
    const top = row.lastElementChild as HTMLElement;
    expect(top.textContent).toBe('NULL (2), NULL (2)');
    expect(within(top).getAllByText('NULL').map((c) => c.className)).toEqual(['dba-null', 'dba-dt-value']);
  });

  // A-12: H-21 pluralised the finders' counts but the profile's statistics line kept a
  // fixed "outliers": Rating with one outlier read "1 outliers".
  it('says 1 outlier and 2 outliers in the statistics line (A-12)', () => {
    const rating = (outliers: number) => ({ column: 'rating', rows: 9, nulls: 0, min: 1, max: 99, mean: 3.2, p50: 3.14159, outliers, maxLength: null } as DbaColumnProfile);
    expect(statLine(rating(1))).toContain('; 1 outlier');
    expect(statLine(rating(1))).not.toContain('1 outliers');
    expect(statLine(rating(2))).toContain('; 2 outliers');
    expect(statLine(rating(0))).not.toContain('outlier');
  });

  it('shows the singular outlier count in the rendered profile table (A-12)', async () => {
    const column = { column: 'rating', dataType: 'float', family: 'number', rows: 9, nulls: 0, distinct: 5, distinctApprox: false, min: 1, max: 99, mean: 12.1, p50: 3.14159, outliers: 1, maxLength: null, minLength: null, blanks: 0, histogram: [], note: null,
      topValues: [] } as unknown as DbaColumnProfile;
    vi.mocked(bridge.dbaProfileColumns).mockImplementation(() => Promise.resolve({ status: 'ok', data: { rows: 9, sampled: false, sampleNote: null, columns: [column] }, unavailable: null, partial: [] }) as never);
    render(<DataIssuesView focus={{ tab: 'dataissues', schema: 'main', table: 'sales', nonce: 1 }} />);
    fireEvent.click(screen.getByRole('button', { name: 'Profile' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Profile sales' }));
    const row = (await screen.findByRole('rowheader', { name: 'rating' })).closest('tr')!;
    expect(row.textContent).toContain('median 3.14159; 1 outlier');
    expect(row.textContent).not.toContain('1 outliers');
  });

  it('counts links with orphans without a plural verb to get wrong (A-12 sibling)', () => {
    expect(orphanLinksText(1, 1)).toBe('Orphans in 1 of 1 link.');
    expect(orphanLinksText(0, 3)).toBe('Orphans in 0 of 3 links.');
  });

  it('labels the placeholder-date count as on or before 1970-01-01, not at it (H-20)', () => {
    const date = { column: 'born', rows: 3, nulls: 0, min: '0001-01-01', max: '2020-01-01', mean: null, p50: null, maxLength: null, epochZeroCount: 1 } as DbaColumnProfile;
    expect(statLine(date)).toContain('1 on or before 1970-01-01');
    expect(statLine(date)).not.toContain('at 1970-01-01');
  });
});
