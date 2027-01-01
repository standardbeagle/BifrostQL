// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { parse } from 'graphql';
import { buildReportCsv, formatReportTimestamp, reportBandKey, reportBandSort, reportCellText, reportFileBase, reportGroupValue, reportPageClass, ReportRunner, runReport } from './report-runner';
import type { GraphQLFetcher } from '@standardbeagle/edit-db';
import { paneCellText, toPaneTables } from '../lib/pane-schema';

const definition = {
  source: { kind: 'table' as const, table: 'orders' },
  columns: [{ column: 'region' }, { column: 'owner' }, { column: 'amount' }],
  groupBands: [
    { column: 'region', sortDir: 'asc' as const, totals: [{ column: 'amount', op: 'sum' as const }] },
    { column: 'owner', sortDir: 'desc' as const, totals: [{ column: 'amount', op: 'sum' as const }] },
  ],
  grandTotals: [{ column: 'amount', op: 'sum' as const }],
  pageHeader: { title: 'Orders' },
};

afterEach(cleanup);

describe('runReport', () => {
  it('uses grouped aggregate results for two-level subtotal and grand totals, never page-row sums', async () => {
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('ordersAggregate')) {
        return {
          band0: [
            { region: 'east', _sum: { amount: 10 } },
            { region: 'west', _sum: { amount: 11 } },
          ],
          band1: [
            { region: 'east', owner: 'a', _sum: { amount: 7 } },
            { region: 'east', owner: 'b', _sum: { amount: 3 } },
            { region: 'west', owner: 'c', _sum: { amount: 11 } },
          ],
          grand: [{ _sum: { amount: 21 } }],
        };
      }
      const offset = variables?.offset as number;
      return { orders: { total: 3, data: offset === 0 ? [
        { region: 'east', owner: 'a', amount: 999 },
        { region: 'east', owner: 'b', amount: 999 },
      ] : [{ region: 'west', owner: 'c', amount: 999 }] } };
    });

    const result = await runReport({ query } as GraphQLFetcher, definition, 2);

    expect(result.groupTotals.get(reportBandKey({ region: 'east', owner: 'a' }, ['region', 'owner']))?.['_sum.amount']).toBe(7);
    expect(result.groupTotals.get(reportBandKey({ region: 'east', owner: 'b' }, ['region', 'owner']))?.['_sum.amount']).toBe(3);
    expect(result.groupTotals.get(reportBandKey({ region: 'west', owner: 'c' }, ['region', 'owner']))?.['_sum.amount']).toBe(11);
    expect(result.bandTotals[0].get(reportBandKey({ region: 'east' }, ['region']))?.['_sum.amount']).toBe(10);
    expect(result.grandTotals['_sum.amount']).toBe(21);
    expect(result.rows).toHaveLength(3);
    expect(query.mock.calls.some(([text]) => String(text).includes('ordersAggregate'))).toBe(true);
    const detailQuery = query.mock.calls.find(([text]) => !String(text).includes('ordersAggregate'))?.[0] as string;
    expect(detailQuery).toContain('sort: [region_asc, owner_desc]');
    expect(detailQuery).toContain('data { region owner amount }');
  });

  it('renders two-level group headers and aggregate-derived subtotals at each boundary', async () => {
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('ordersAggregate')) return {
        band0: [{ region: 'east', _sum: { amount: 10 } }, { region: 'west', _sum: { amount: 11 } }],
        band1: [
          { region: 'east', owner: 'a', _sum: { amount: 7 } },
          { region: 'east', owner: 'b', _sum: { amount: 3 } },
          { region: 'west', owner: 'c', _sum: { amount: 11 } },
        ], grand: [{ _sum: { amount: 21 } }],
      };
      return { orders: { total: 3, data: variables?.offset === 0 ? [
        { region: 'east', owner: 'a', amount: 999 }, { region: 'east', owner: 'b', amount: 999 }, { region: 'west', owner: 'c', amount: 999 },
      ] : [] } };
    });
    render(<ReportRunner definition={definition} fetcher={{ query } as GraphQLFetcher} />);
    await waitFor(() => expect(screen.getByText('Region: east, Subtotal Sum of Amount: 10')).toBeTruthy());
    expect(screen.getByText('Owner: a, Subtotal Sum of Amount: 7')).toBeTruthy();
    expect(screen.getByText('Owner: b, Subtotal Sum of Amount: 3')).toBeTruthy();
    expect(screen.getByText('Region: west, Subtotal Sum of Amount: 11')).toBeTruthy();
    expect(screen.getByText('Owner: c, Subtotal Sum of Amount: 11')).toBeTruthy();
  });

  // 98d864e9's sibling: money arrives as decimal text padded to the scale;
  // detail cells and subtotals read like the grid, and keys stay as stored.
  it('shows money cells and totals through the shared number formatter, keys as they are', async () => {
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('ordersAggregate')) return {
        band0: [{ region: 'east', _sum: { amount: '5000.0000' } }],
        band1: [{ region: 'east', owner: '1151', _sum: { amount: '5000.0000' } }],
        grand: [{ _sum: { amount: '5000.0000' } }],
      };
      return { orders: { total: 1, data: variables?.offset === 0 ? [{ region: 'east', owner: '1151', amount: '5000.0000' }] : [] } };
    });
    render(<ReportRunner definition={definition} fetcher={{ query } as GraphQLFetcher} />);
    const money = new Intl.NumberFormat(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 4 }).format(5000);
    await waitFor(() => expect(screen.getByText(`Region: east, Subtotal Sum of Amount: ${money}`)).toBeTruthy());
    expect(screen.getByText(money, { selector: 'td' })).toBeTruthy();
    expect(screen.getByText('1151', { selector: 'td' })).toBeTruthy();
    expect(screen.queryByText('5000.0000')).toBeNull();
  });

  // 213cf469's sibling: the report ran once per definition, with no re-run.
  it('reads the data again on Re-run', async () => {
    const query = vi.fn(async (text: string) => {
      if (text.includes('ordersAggregate')) return { band0: [], band1: [], grand: [{ _sum: { amount: 1 } }] };
      return { orders: { total: 1, data: [{ region: 'east', owner: 'a', amount: 1 }] } };
    });
    render(<ReportRunner definition={definition} fetcher={{ query } as GraphQLFetcher} />);
    const detailReads = () => query.mock.calls.filter(([text]) => !String(text).includes('ordersAggregate')).length;
    await screen.findByRole('button', { name: 'Re-run report' });
    const before = detailReads();
    fireEvent.click(screen.getByRole('button', { name: 'Re-run report' }));
    await waitFor(() => expect(detailReads()).toBeGreaterThan(before));
  });

  it('renders configured header and footer title, timestamp, and page-number fields', async () => {
    const query = vi.fn(async (text: string) => {
      if (text.includes('ordersAggregate')) return {
        band0: [{ region: 'east', _sum: { amount: 7 } }],
        band1: [{ region: 'east', owner: 'a', _sum: { amount: 7 } }],
        grand: [{ _sum: { amount: 7 } }],
      };
      return { orders: { total: 1, data: [{ region: 'east', owner: 'a', amount: 7 }] } };
    });
    const fields = { title: 'Orders Printout', timestamp: true, pageNumber: true };
    const timestamp = new Date('2026-07-21T12:34:56.000Z');
    const { container } = render(<ReportRunner definition={{ ...definition, pageHeader: fields, pageFooter: fields }} fetcher={{ query } as GraphQLFetcher} now={timestamp} />);
    await waitFor(() => expect(screen.getAllByText('Orders Printout')).toHaveLength(2));
    expect(screen.getAllByText(formatReportTimestamp(timestamp))).toHaveLength(2);
    expect(screen.queryByText('2026-07-21T12:34:56.000Z')).toBeNull();
    expect(container.querySelector('time')?.getAttribute('dateTime')).toBe('2026-07-21T12:34:56.000Z');
    expect(screen.getAllByText('Page 1 of 1')).toHaveLength(2);
  });

  it('requests band ordering so an interleaved source cannot repeat a group header or subtotal', async () => {
    const query = vi.fn(async (text: string) => {
      if (text.includes('ordersAggregate')) return {
        band0: [{ region: 'east', _sum: { amount: 10 } }, { region: 'west', _sum: { amount: 11 } }],
        band1: [{ region: 'east', owner: 'b', _sum: { amount: 3 } }, { region: 'east', owner: 'a', _sum: { amount: 7 } }, { region: 'west', owner: 'c', _sum: { amount: 11 } }],
        grand: [{ _sum: { amount: 21 } }],
      };
      const interleaved = [
        { region: 'east', owner: 'b', amount: 999 }, { region: 'west', owner: 'c', amount: 999 }, { region: 'east', owner: 'a', amount: 999 },
      ];
      // The fake server returns a stable group order only when the runner asks
      // for it; this guards the detail-query contract as well as the rendered bands.
      const ordered = text.includes('sort: [region_asc, owner_desc]')
        ? [interleaved[0], interleaved[2], interleaved[1]] : interleaved;
      return { orders: { total: ordered.length, data: ordered } };
    });
    render(<ReportRunner definition={definition} fetcher={{ query } as GraphQLFetcher} />);
    await waitFor(() => expect(screen.getAllByText('Region: east')).toHaveLength(1));
    expect(screen.getAllByText('Region: east, Subtotal Sum of Amount: 10')).toHaveLength(1);
    expect(document.querySelectorAll('.bifrost-report__band')).toHaveLength(5);
    expect(document.querySelectorAll('.bifrost-report__subtotal')).toHaveLength(5);
  });

  it('exports every fetched page to CSV, not only the visible first page', async () => {
    const query = vi.fn(async (_text: string, variables?: Record<string, unknown>) => {
      const offset = variables?.offset as number;
      return { orders: { total: 3, data: offset === 0 ? [
        { region: 'east', owner: 'a', amount: 1 }, { region: 'east', owner: 'b', amount: 2 },
      ] : [{ region: 'west', owner: 'c', amount: 3 }] } };
    });
    const csv = await buildReportCsv({ query } as GraphQLFetcher, definition, 2);
    expect(csv.split('\r\n')).toEqual(['\uFEFFregion,owner,amount', 'east,a,1', 'east,b,2', 'west,c,3']);
  });

  it('stops at the row cap and reports the result as truncated', async () => {
    // The detail fetch drains to `total`; with no cap a huge or lying total
    // pages the whole table into the browser. A cap must stop paging and flag it.
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('ordersAggregate')) return { grand: [{ _sum: { amount: 6 } }] };
      const offset = variables?.offset as number;
      const rows = [
        { region: 'east', owner: 'a', amount: 1 }, { region: 'east', owner: 'b', amount: 2 },
        { region: 'west', owner: 'c', amount: 3 },
      ];
      return { orders: { total: 3, data: rows.slice(offset, offset + 2) } };
    });

    const result = await runReport({ query } as GraphQLFetcher, { ...definition, groupBands: undefined }, 2, { rowCap: 2 });

    expect(result.rows).toHaveLength(2);
    expect(result.truncated).toBe(true);
  });

  it('unmounting aborts the in-flight detail fetch and drops the late result', async () => {
    // Resolve the first detail page manually; before the fix the loop keeps
    // paging to `total` after unmount and the late result still calls setState.
    const pages: Array<(value: unknown) => void> = [];
    const query = vi.fn((text: string, _variables?: Record<string, unknown>) => {
      if (text.includes('ordersAggregate')) {
        return Promise.resolve({ grand: [{ _sum: { amount: 6 } }] });
      }
      return new Promise((resolve) => pages.push(resolve));
    });
    const { unmount } = render(<ReportRunner definition={{ ...definition, groupBands: undefined }} fetcher={{ query } as GraphQLFetcher} />);

    // Aggregate resolves; the first detail page is now in flight.
    await waitFor(() => expect(pages).toHaveLength(1));
    unmount();
    pages[0]({ orders: { total: 3, data: [
      { region: 'east', owner: 'a', amount: 1 }, { region: 'east', owner: 'b', amount: 2 },
    ] } });

    // Give any continuation a chance to run: no further page may be requested.
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(pages).toHaveLength(1);
  });

  it.each([
    ['no filter', {}],
    ['no grand totals', { grandTotals: undefined }],
    ['no filter, no bands, grand totals only', { groupBands: undefined }],
  ])('sends a syntactically valid totals document with %s', async (_name, overrides) => {
    const query = vi.fn(async (text: string) => {
      parse(text); // the server's parser: an empty `()` or `{ }` throws here
      if (text.includes('ordersAggregate')) return { band0: [], band1: [], grand: [{ _sum: { amount: 0 } }] };
      return { orders: { total: 0, data: [] } };
    });
    await runReport({ query } as GraphQLFetcher, { ...definition, ...overrides }, 2);
    expect(query.mock.calls.length).toBeGreaterThan(0);
  });

  it('skips the totals query when the report has neither bands nor grand totals', async () => {
    const query = vi.fn(async (text: string) => { parse(text); return { orders: { total: 0, data: [] } }; });
    await runReport({ query } as GraphQLFetcher, { ...definition, groupBands: undefined, grandTotals: undefined }, 2);
    expect(query.mock.calls.map(([text]) => String(text)).filter((text) => text.includes('Aggregate'))).toEqual([]);
  });

  it('asks each band for every group, and marks a group the server cut off', async () => {
    const query = vi.fn(async (text: string) => {
      if (text.includes('ordersAggregate')) return {
        // The server window stopped before 'west'.
        band0: [{ region: 'east', _sum: { amount: 10 } }],
        band1: [{ region: 'east', owner: 'a', _sum: { amount: 10 } }],
        grand: [{ _sum: { amount: 21 } }],
      };
      return { orders: { total: 2, data: [{ region: 'east', owner: 'a', amount: 10 }, { region: 'west', owner: 'c', amount: 11 }] } };
    });
    render(<ReportRunner definition={definition} fetcher={{ query } as GraphQLFetcher} />);
    await waitFor(() => expect(screen.getByText('Region: east, Subtotal Sum of Amount: 10')).toBeTruthy());
    expect(screen.getByText('Region: west, Subtotal unavailable (server group limit reached)')).toBeTruthy();
    const totals = String(query.mock.calls.find(([text]) => String(text).includes('ordersAggregate'))?.[0]);
    // Without a limit the server answers only the first 100 groups.
    expect(totals).toMatch(/band0: ordersAggregate\(limit: \d+, groupBy: \[region\]\)/);
    expect(Number(/band0: ordersAggregate\(limit: (\d+)/.exec(totals)?.[1])).toBeGreaterThan(100);
  });

  it('names the CSV after the title, edge dashes trimmed, in linear time', () => {
    expect(reportFileBase({ ...definition, pageHeader: { title: ' Q3 / Orders! ' } })).toBe('Q3-Orders');
    expect(reportFileBase({ ...definition, pageHeader: { title: '***' } })).toBe('report');
    expect(reportFileBase({ ...definition, pageHeader: undefined })).toBe(definition.source.table);
    expect(reportFileBase({ ...definition, pageHeader: { title: '--x--' } })).toBe('x');
    // An inner dash run that does not reach the end: `/-+$/` retried it from every dash.
    const title = 'a' + '-'.repeat(50_000) + 'b';
    const start = performance.now();
    expect(reportFileBase({ ...definition, pageHeader: { title } })).toBe(title);
    expect(performance.now() - start).toBeLessThan(50);
  });

  it('offers a CSV download of the report from the runner', async () => {
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('ordersAggregate')) return { band0: [], band1: [], grand: [{ _sum: { amount: 3 } }] };
      return { orders: { total: 1, data: variables?.offset === 0 ? [{ region: 'east', owner: 'a', amount: 3 }] : [] } };
    });
    const blobs: Blob[] = [];
    const names: string[] = [];
    const create = URL.createObjectURL;
    const revoke = URL.revokeObjectURL;
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) { names.push(this.download); });
    URL.createObjectURL = (blob: Blob) => { blobs.push(blob); return 'blob:report'; };
    URL.revokeObjectURL = () => undefined;
    try {
      render(<ReportRunner definition={definition} fetcher={{ query } as GraphQLFetcher} />);
      fireEvent.click(await screen.findByRole('button', { name: 'Export CSV' }));
      await waitFor(() => expect(blobs).toHaveLength(1));
      // Excel reads the file as UTF-8 by its byte-order mark, which text() strips.
      expect([...new Uint8Array(await blobs[0].arrayBuffer()).slice(0, 3)]).toEqual([0xef, 0xbb, 0xbf]);
      // The headers the report shows, not the GraphQL names.
      expect((await blobs[0].text()).split('\r\n')).toEqual(['Region,Owner,Amount', 'east,a,3']);
      expect(names).toEqual(['Orders.csv']);
    } finally {
      URL.createObjectURL = create;
      URL.revokeObjectURL = revoke;
      click.mockRestore();
    }
  });

  // T-02's sibling: the screen named a customer, its CSV export printed the id.
  it('exports a foreign key as the linked row label the report shows', async () => {
    const report = { source: { kind: 'table' as const, table: 'orders' }, columns: [{ column: 'order_id' }, { column: 'customer_id' }] };
    const table = toPaneTables([
      { dbName: 'orders', graphQlName: 'orders', labelColumn: 'order_id', primaryKeys: ['order_id'],
        columns: [{ dbName: 'order_id', graphQlName: 'order_id' }, { dbName: 'customer_id', graphQlName: 'customer_id', metadata: [{ key: 'label', value: 'Customer' }] }],
        singleJoins: [{ fieldName: 'customers', sourceColumnNames: ['customer_id'], destinationTable: 'customers' }] },
      { dbName: 'customers', graphQlName: 'customers', labelColumn: 'email', primaryKeys: ['customer_id'],
        columns: [{ dbName: 'customer_id', graphQlName: 'customer_id' }, { dbName: 'email', graphQlName: 'email' }] },
    ])[0];
    const query = vi.fn(async (_text: string, variables?: Record<string, unknown>) => ({ orders: { total: 2, data: variables?.offset === 0 ? [
      { order_id: 1, customer_id: 7, customers: { email: 'ada@example.test' } },
      { order_id: 2, customer_id: 9, customers: null },
    ] : [] } }));
    const blobs: Blob[] = [];
    const create = URL.createObjectURL;
    const revoke = URL.revokeObjectURL;
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    URL.createObjectURL = (blob: Blob) => { blobs.push(blob); return 'blob:report'; };
    URL.revokeObjectURL = () => undefined;
    try {
      render(<ReportRunner definition={report} fetcher={{ query } as GraphQLFetcher} presentation={{ table }} />);
      await screen.findByText('ada@example.test', { selector: 'td' });
      fireEvent.click(screen.getByRole('button', { name: 'Export CSV' }));
      await waitFor(() => expect(blobs).toHaveLength(1));
      expect((await blobs[0].text()).split('\r\n')).toEqual(['Order ID,Customer', '1,ada@example.test', '2,9 (no matching Customers row)']);
    } finally {
      URL.createObjectURL = create;
      URL.revokeObjectURL = revoke;
      click.mockRestore();
    }
  });

  // R1-08: the printed report showed "country: subtotal _count.count: 21" and a
  // bare "country:" heading over the NULL group.
  it('names its totals and the NULL group instead of printing raw keys', async () => {
    const counted = {
      source: { kind: 'table' as const, table: 'customers' },
      columns: [{ column: 'full_name' }, { column: 'country', label: 'Country' }],
      groupBands: [{ column: 'country', sortDir: 'asc' as const, totals: [{ op: 'count' as const }, { column: 'credit_limit', op: 'sum' as const }] }],
      grandTotals: [{ op: 'count' as const }],
    };
    const query = vi.fn(async (text: string) => {
      if (text.includes('customersAggregate')) return {
        band0: [{ country: null, _count: 2, _sum: { credit_limit: 5 } }, { country: 'Brazil', _count: 1, _sum: { credit_limit: 7 } }],
        grand: [{ _count: 3 }],
      };
      return { customers: { total: 3, data: [
        { full_name: 'Ada', country: null }, { full_name: 'Bo', country: null }, { full_name: 'Cy', country: 'Brazil' },
      ] } };
    });
    const { container } = render(<ReportRunner definition={counted} fetcher={{ query } as GraphQLFetcher} />);
    await waitFor(() => expect(screen.getByText('Country: (null)')).toBeTruthy());
    expect(screen.getByText('Country: (null), Subtotal Count: 2, Sum of Credit Limit: 5')).toBeTruthy();
    expect(screen.getByText('Country: Brazil, Subtotal Count: 1, Sum of Credit Limit: 7')).toBeTruthy();
    expect(screen.getByText('Total Count: 3')).toBeTruthy();
    expect(container.textContent).not.toMatch(/_count|_sum/);
  });

  // R2-12: headers printed customer_id / ordered_at, and the foreign key its id.
  it('heads columns with their labels and shows a foreign key as the linked row\'s label', async () => {
    const report = {
      source: { kind: 'table' as const, table: 'orders' },
      columns: [{ column: 'order_id' }, { column: 'customer_id' }, { column: 'ordered_at' }],
      groupBands: [{ column: 'customer_id', sortDir: 'asc' as const, totals: [{ op: 'count' as const }] }],
    };
    const table = toPaneTables([
      { dbName: 'orders', graphQlName: 'orders', labelColumn: 'order_id', primaryKeys: ['order_id'],
        columns: [{ dbName: 'order_id', graphQlName: 'order_id' }, { dbName: 'customer_id', graphQlName: 'customer_id' }, { dbName: 'ordered_at', graphQlName: 'ordered_at', metadata: [{ key: 'label', value: 'Placed' }] }],
        singleJoins: [{ fieldName: 'customers', sourceColumnNames: ['customer_id'], destinationTable: 'customers' }] },
      { dbName: 'customers', graphQlName: 'customers', labelColumn: 'email', primaryKeys: ['customer_id'],
        columns: [{ dbName: 'customer_id', graphQlName: 'customer_id' }, { dbName: 'email', graphQlName: 'email' }] },
    ])[0];
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('ordersAggregate')) return { band0: [{ customer_id: 7, _count: 2 }, { customer_id: 9, _count: 1 }] };
      if (text.includes('__type')) {
        expect(variables).toEqual({ name: 'ordersSortEnum' });
        return { __type: { enumValues: [{ name: 'customer_id_asc' }, { name: 'customers__email_asc' }, { name: 'customers__email_desc' }] } };
      }
      return { orders: { total: 3, data: [
        { order_id: 1, customer_id: 7, ordered_at: null, customers: { email: 'ada@example.test' } },
        { order_id: 2, customer_id: 7, ordered_at: null, customers: { email: 'ada@example.test' } },
        { order_id: 3, customer_id: 9, ordered_at: null, customers: null },
      ] } };
    });
    const { container } = render(<ReportRunner definition={report} fetcher={{ query } as GraphQLFetcher} presentation={{ table }} />);
    await waitFor(() => expect(Array.from(container.querySelectorAll('thead th')).map((th) => th.textContent)).toEqual(['Order ID', 'Customer ID', 'Placed']));
    const detail = query.mock.calls.map(([text]) => String(text)).find((text) => !text.includes('Aggregate') && !text.includes('__type'))!;
    expect(detail).toContain('data { order_id customer_id ordered_at customers { email } }');
    // The band prints the customer's email, so it sorts by it, then by the key.
    expect(detail).toContain('sort: [customers__email_asc, customer_id_asc]');
    expect(() => parse(detail)).not.toThrow();
    expect(screen.getAllByText('ada@example.test', { selector: 'td' })).toHaveLength(2);
    expect(screen.getByText('Customer ID: ada@example.test')).toBeTruthy();
    expect(screen.getByText('Customer ID: ada@example.test, Subtotal Count: 2')).toBeTruthy();
    // A row whose key names no linked row keeps its key rather than going
    // blank, marked as matching nothing so it never reads as a real row (T-07).
    expect(screen.getByText('9 (no matching Customers row)', { selector: 'td' })).toBeTruthy();
    expect(container.textContent).not.toMatch(/customer_id|ordered_at/);
  });

  it('sorts a band on a foreign key by its key while the server offers no label member', () => {
    const report = { ...definition, groupBands: [{ column: 'owner', sortDir: 'desc' as const }, { column: 'region' }] };
    const foreign = { owner: { field: 'people', labelColumn: 'name' } };
    expect(reportBandSort(report, foreign, null)).toEqual(['owner_desc', 'region_asc']);
    expect(reportBandSort(report, foreign, new Set(['people__name_asc']))).toEqual(['people__name_desc', 'owner_desc', 'region_asc']);
  });

  it('keeps a raw key for a composite foreign key, and marks a key no row has on a target labelled by its key', () => {
    const [orders] = toPaneTables([
      { dbName: 'lines', graphQlName: 'lines', primaryKeys: ['id'],
        columns: [{ dbName: 'id', graphQlName: 'id' }, { dbName: 'a', graphQlName: 'a' }, { dbName: 'b', graphQlName: 'b' }, { dbName: 'tag_id', graphQlName: 'tag_id' }],
        singleJoins: [
          { fieldName: 'pair', sourceColumnNames: ['a', 'b'], destinationTable: 'pairs' },
          { fieldName: 'tags', sourceColumnNames: ['tag_id'], destinationTable: 'tags', destinationColumnNames: ['tag_id'] },
        ] },
      { dbName: 'pairs', graphQlName: 'pairs', labelColumn: 'name', primaryKeys: ['a', 'b'], columns: [{ dbName: 'name', graphQlName: 'name' }] },
      { dbName: 'tags', graphQlName: 'tags', labelColumn: 'tag_id', primaryKeys: ['tag_id'], columns: [{ dbName: 'tag_id', graphQlName: 'tag_id' }] },
    ]);
    // A composite key has no link; a target labelled by its key links through
    // the key (T-07: a key no row has then reads marked, not bare).
    expect(orders.foreignLabels).toEqual({ tag_id: { field: 'tags', labelColumn: 'tag_id', lookup: { table: 'tags', keyColumn: 'tag_id', tableLabel: 'Tags' } } });
    const tags = orders.foreignLabels;
    expect(paneCellText({ tag_id: 4, tags: { tag_id: 4 } }, 'tag_id', tags)).toBe('4');
    expect(paneCellText({ tag_id: 9, tags: null }, 'tag_id', tags)).toBe('9 (no matching Tags row)');
    expect(paneCellText({ tag_id: null, tags: null }, 'tag_id', tags)).not.toContain('no matching');
  });

  // R1-07: counter(pages) resolves only in a page margin box, so the report
  // opts into a named page that carries the numbers there.
  it('puts a report with page numbers on the numbered page that matches where they go', () => {
    expect(reportPageClass({ pageHeader: { pageNumber: true } })).toBe('bifrost-report--numbered-top');
    expect(reportPageClass({ pageFooter: { pageNumber: true } })).toBe('bifrost-report--numbered-bottom');
    expect(reportPageClass({ pageHeader: { pageNumber: true }, pageFooter: { pageNumber: true } })).toBe('bifrost-report--numbered-both');
    expect(reportPageClass({ pageHeader: { title: 'x' } })).toBeUndefined();
  });

  // R1-09: the actions were bare text spread across the header.
  it('groups Print, Re-run and Export CSV as pane buttons in one toolbar', async () => {
    const query = vi.fn(async (text: string) => text.includes('ordersAggregate')
      ? { band0: [], band1: [], grand: [{ _sum: { amount: 1 } }] }
      : { orders: { total: 0, data: [] } });
    render(<ReportRunner definition={definition} fetcher={{ query } as GraphQLFetcher} />);
    const toolbar = await screen.findByRole('toolbar', { name: 'Report actions' });
    for (const name of ['Print', 'Re-run report', 'Export CSV']) {
      const button = screen.getByRole('button', { name });
      expect(toolbar.contains(button)).toBe(true);
      expect(button.className).toContain('bifrost-btn');
    }
    // R2-22 sibling: one Tab stop, arrows along it (APG toolbar).
    const print = screen.getByRole('button', { name: 'Print' });
    expect([...toolbar.querySelectorAll('button')].filter((b) => b.tabIndex === 0)).toEqual([print]);
    print.focus();
    fireEvent.keyDown(print, { key: 'ArrowRight' });
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Re-run report' }));
  });
});

// H-49: a report printed ~140 KB of base64 for one PNG, and a NULL group read "(blank)".
describe('report cell and group text', () => {
  const [attachment] = toPaneTables([{ schema: 'dbo', dbName: 'attachment', graphQlName: 'attachment', primaryKeys: ['id'], columns: [
    { dbName: 'id', graphQlName: 'id', dbType: 'int' },
    { dbName: 'name', graphQlName: 'name', dbType: 'varchar' },
    { dbName: 'content', graphQlName: 'content', dbType: 'varbinary' },
  ] }]);

  it('prints a binary cell as its size, never its base64', () => {
    expect(reportCellText({ content: 'aGVsbG8gd29ybGQ=' }, 'content', attachment)).toBe('(binary, 11 bytes)');
    expect(reportCellText({ content: 'AA==' }, 'content', attachment)).toBe('(binary, 1 byte)');
    expect(reportCellText({ content: null }, 'content', attachment)).toBe('');
    // Control: a text column prints as it is.
    expect(reportCellText({ name: 'big.png' }, 'name', attachment)).toBe('big.png');
  });

  it('names a NULL group "(null)" and an empty-text group "(empty)"', () => {
    expect(reportGroupValue(null)).toBe('(null)');
    expect(reportGroupValue('')).toBe('(empty)');
    expect(reportGroupValue('image/png')).toBe('image/png');
  });

  // A-09's sibling: a text that reads like a group marker printed as that
  // marker, so a "(null)" group heading could be NULL or the text.
  it('quotes a group text that reads like a marker', () => {
    expect(['NULL', '(null)', '(empty)', '(blank)'].map((value) => reportGroupValue(value))).toEqual(["'NULL'", "'(null)'", "'(empty)'", "'(blank)'"]);
  });

  // A-09's sibling: subtotals were keyed by String(value ?? ''), so the NULL
  // group and the empty-text group shared one key and one group's totals.
  it('keeps the NULL group and the empty-text group to their own subtotals', async () => {
    const counted = {
      source: { kind: 'table' as const, table: 'qa_keys' },
      columns: [{ column: 'part' }, { column: 'label', label: 'Label' }],
      groupBands: [{ column: 'label', sortDir: 'asc' as const, totals: [{ op: 'count' as const }] }],
    };
    const query = vi.fn(async (text: string) => {
      if (text.includes('qa_keysAggregate')) return { band0: [{ label: null, _count: 2 }, { label: '', _count: 1 }, { label: '(null)', _count: 4 }] };
      return { qa_keys: { total: 7, data: [
        { part: 'a', label: null }, { part: 'b', label: null }, { part: 'c', label: '' },
        { part: 'd', label: '(null)' }, { part: 'e', label: '(null)' }, { part: 'f', label: '(null)' }, { part: 'g', label: '(null)' },
      ] } };
    });
    render(<ReportRunner definition={counted} fetcher={{ query } as GraphQLFetcher} />);
    await waitFor(() => expect(screen.getByText('Label: (null), Subtotal Count: 2')).toBeTruthy());
    expect(screen.getByText('Label: (empty), Subtotal Count: 1')).toBeTruthy();
    expect(screen.getByText("Label: '(null)', Subtotal Count: 4")).toBeTruthy();
  });
});
