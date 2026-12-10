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
      { schema: 'main', name: 'lines', qualified: 'main.lines', graphQlName: 'lines' },
      { schema: 'main', name: 'orders', qualified: 'main.orders', graphQlName: 'orders' },
    ],
    columns: [
      { table: 'main.sales', name: 'product_id', graphQlName: 'productId', type: 'int', nullable: true, isPrimaryKey: false },
      { table: 'main.lines', name: 'order_region', graphQlName: 'orderRegion', type: 'text', nullable: false, isPrimaryKey: false },
      { table: 'main.lines', name: 'order_no', graphQlName: 'orderNo', type: 'bigint', nullable: false, isPrimaryKey: false },
    ],
    relationships: [],
  }),
}));

const { DataIssuesView, NullMap, orphanRowsFilter, orphanText, sparkline } = await import('./DataIssuesView');
const { DbaNavigationContext } = await import('../dba-navigation');

afterEach(cleanup);

describe('orphan wording and jumps', () => {
  it('says exactly what the grid FK marker says for the same value', () => {
    expect(orphanText([17], 'Products')).toBe(unmatchedKeyText('17', 'Products'));
    expect(orphanText([17], 'Products')).toBe('17 (no matching Products row)');
    expect(orphanText(['eu', 4], 'Orders')).toBe('eu · 4 (no matching Orders row)');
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

    expect(await screen.findByText('17 (no matching Products row)')).toBeTruthy();
    expect(screen.getByText('inferred by name')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Open rows: the 2 sales rows holding 17' }));
    expect(openTable).toHaveBeenCalledWith('sales', [{ column: 'productId', operator: '_eq', value: 17 }]);

    fireEvent.click(screen.getByRole('button', { name: /Open rows: the 1 lines rows/ }));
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
