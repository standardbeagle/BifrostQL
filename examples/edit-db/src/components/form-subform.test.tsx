import { describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { createElement, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { FetcherProvider, type GraphQLFetcher } from '../common/fetcher';
import type { SchemaContextValue } from '../types/schema';

// The editor's schema context; the default (no provider) unless a fact sets one.
const schemaMock = vi.hoisted(() => ({ value: { loading: true, error: null, data: [], findTable: () => undefined } as unknown }));
vi.mock('../hooks/useSchema', () => ({ useSchema: () => schemaMock.value }));
import { FormSubformPanel } from './form-subform';
import { FormRunnerView } from './form-runner';
import type { Column, Table } from '../types/schema';
import type { FormDefinition, FormSubform } from '../lib/form-definition';

const column = (name: string, opts: Partial<Column> = {}): Column => ({
  dbName: name, graphQlName: name, name, label: name, paramType: 'Int!', dbType: 'int',
  isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {}, ...opts,
});
const table = (name: string, columns: Column[], primaryKeys: string[]): Table => ({
  dbName: name, graphQlName: name, name, label: name, labelColumn: primaryKeys.at(0) ?? '', primaryKeys,
  isEditable: true, metadata: {}, columns, multiJoins: [], singleJoins: [],
});

const parent = table('orders', [column('tenant_id'), column('order_id')], ['tenant_id', 'order_id']);
const child = table('order_lines', [column('tenant_id'), column('order_id'), column('line_no', { isPrimaryKey: true }), column('qty')], ['tenant_id', 'order_id', 'line_no']);
const subform: FormSubform = {
  relationship: 'lines', childTable: 'order_lines', parentColumns: ['tenant_id', 'order_id'],
  childColumns: ['tenant_id', 'order_id'], label: 'Lines', mode: 'grid',
};

function wrapper(fetcher: GraphQLFetcher) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  return ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, createElement(FetcherProvider, { value: fetcher }, children));
}

describe('FormSubformPanel', () => {
  // 98d864e9's sibling: the subform grid printed the stored text ("5000.0000")
  // where the main grid shows 5,000.00.
  it('shows a money column the way the grid does', async () => {
    const priced = table('order_lines', [...child.columns, column('price', { paramType: 'Decimal', dbType: 'money' })], child.primaryKeys);
    const query = vi.fn(async () => ({ order_lines: { data: [{ tenant_id: 7, order_id: 42, line_no: 1, qty: 3, price: '5000.0000' }] } }));
    render(createElement(FormSubformPanel, { parent, child: priced, subform, row: { tenant_id: 7, order_id: 42 } }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });
    const money = new Intl.NumberFormat(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 4 }).format(5000);
    expect(await screen.findByText(money)).toBeInTheDocument();
    expect(screen.queryByText('5000.0000')).not.toBeInTheDocument();
  });

  // The desktop film's order form listed each line's product as its key ("9").
  it('shows a foreign-key column by its linked row\'s label, as the grid does', async () => {
    const products = { ...table('product', [column('product_id', { isPrimaryKey: true }), column('name', { paramType: 'String', dbType: 'nvarchar' })], ['product_id']), labelColumn: 'name' };
    const lines = {
      ...table('order_lines', [...child.columns, column('product_id')], child.primaryKeys),
      singleJoins: [{ name: 'product', fieldName: 'product', sourceColumnNames: ['product_id'], destinationTable: 'product', destinationColumnNames: ['product_id'] }],
    };
    schemaMock.value = { loading: false, error: null, data: [products, lines], findTable: (n: string) => [products, lines].find((x) => x.name === n) } as SchemaContextValue;
    const query = vi.fn(async () => ({ order_lines: { data: [{ tenant_id: 7, order_id: 42, line_no: 1, qty: 3, product_id: 9, product: { id: 9, label: 'Drip irrigation kit' } }] } }));
    try {
      render(createElement(FormSubformPanel, { parent, child: lines, subform, row: { tenant_id: 7, order_id: 42 } }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });
      expect(await screen.findByText('Drip irrigation kit')).toBeInTheDocument();
      expect(screen.queryByText('9')).not.toBeInTheDocument();
      // The read selects the linked row the way the grid does.
      expect((query.mock.calls[0] as unknown[])[0]).toMatch(/product_id product \{ id: product_id label: name \}/);
    } finally {
      schemaMock.value = { loading: true, error: null, data: [], findTable: () => undefined };
    }
  });

  // UI-041: the grid's action column had an empty <th>, so a screen reader
  // announced the Edit/Delete cells under no header.
  it('names every grid column header, including the actions column', async () => {
    const query = vi.fn(async () => ({ order_lines: { data: [{ tenant_id: 7, order_id: 42, line_no: 1, qty: 3 }] } }));
    render(createElement(FormSubformPanel, { parent, child, subform, row: { tenant_id: 7, order_id: 42 } }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });
    await screen.findByText('3');
    const headers = screen.getAllByRole('columnheader');
    expect(headers.length).toBe(child.columns.length - subform.childColumns.length + 1);
    expect(headers.map((h) => h.textContent?.trim())).not.toContain('');
    expect(headers[headers.length - 1].textContent).toBe('Actions');
    // UI-041: the join columns (the parent's key) are not repeated per row;
    // shown as an FK label they printed the parent's label column.
    expect(headers.map((h) => h.textContent)).toEqual(['line_no', 'qty', 'Actions']);
  });

  // R2-04: bare <button>s under Tailwind's reset have no border or padding, so
  // "Add Lines" read as a second heading and Edit / Delete as words in the row.
  it('draws Add, Edit and Delete as buttons', async () => {
    const query = vi.fn(async () => ({ order_lines: { data: [{ tenant_id: 7, order_id: 42, line_no: 1, qty: 3 }] } }));
    render(createElement(FormSubformPanel, { parent, child, subform, row: { tenant_id: 7, order_id: 42 } }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });
    await screen.findByText('3');
    for (const name of ['Add Lines', 'Edit', 'Delete']) {
      expect(screen.getByRole('button', { name }).className).toMatch(/\bborder\b/);
    }
  });

  it('creates and edits child rows through FormRunnerView with every composite FK prefilled and hidden', async () => {
    const inserted: Record<string, unknown>[] = [];
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('FormSubform_order_lines')) return { order_lines: { data: [{ tenant_id: 7, order_id: 42, line_no: 1, qty: 3 }] } };
      if (text.includes('GetSingleRow_order_lines')) return { value: { data: [{ tenant_id: 7, order_id: 42, line_no: 1, qty: 3 }] } };
      if (text.includes('(insert:')) { inserted.push(variables?.detail as Record<string, unknown>); return { order_lines: 1 }; }
      if (text.includes('(update:')) return { order_lines: 1 };
      throw new Error(`unexpected query: ${text}`);
    });

    render(createElement(FormSubformPanel, { parent, child, subform, row: { tenant_id: 7, order_id: 42 } }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });

    await screen.findByText('3');
    fireEvent.click(screen.getByRole('button', { name: 'Add Lines' }));
    await screen.findByLabelText('line_no');
    expect(screen.queryByLabelText('tenant_id')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('order_id')).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('line_no'), { target: { value: '2' } });
    fireEvent.change(screen.getByLabelText('qty'), { target: { value: '8' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));
    await waitFor(() => expect(inserted).toEqual([{ tenant_id: 7, order_id: 42, line_no: 2, qty: 8 }]));

    await waitFor(() => expect(screen.getByRole('status', { name: 'Record position' })).not.toHaveTextContent('New record'));
    fireEvent.click(screen.getByLabelText('Close form'));
    await screen.findByRole('button', { name: 'Edit' });
    fireEvent.click(screen.getByRole('button', { name: 'Edit' }));
    await screen.findByLabelText('qty');
    expect(screen.queryByLabelText('tenant_id')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('order_id')).not.toBeInTheDocument();
  });

  it('keeps the child form browsing inside the selected parent', async () => {
    const browses: { text: string; variables?: Record<string, unknown> }[] = [];
    const line = { tenant_id: 7, order_id: 42, line_no: 1, qty: 3 };
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('FormSubform_order_lines')) return { order_lines: { data: [line] } };
      if (text.includes('GetSingleRow_order_lines')) return { value: { data: [line] } };
      if (text.includes('FormBrowse_order_lines')) { browses.push({ text, variables }); return { order_lines: { total: 1, data: [line] } }; }
      throw new Error(`unexpected query: ${text}`);
    });

    render(createElement(FormSubformPanel, { parent, child, subform, row: { tenant_id: 7, order_id: 42 } }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });
    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    await screen.findByLabelText('qty');
    expect(screen.getByLabelText('Next record')).toBeDisabled();

    fireEvent.click(screen.getByLabelText('First record'));
    await waitFor(() => expect(browses.length).toBeGreaterThan(0));
    for (const b of browses) {
      expect(b.text).toContain('filter: {and: [{tenant_id: {_eq: $parent_tenant_id}}, {order_id: {_eq: $parent_order_id}}]}');
      expect(b.variables).toMatchObject({ parent_tenant_id: 7, parent_order_id: 42, limit: 1, offset: 0 });
    }
  });

  it('asks before deleting a child row and shows a failed delete instead of dropping it', async () => {
    const deletes: unknown[] = [];
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('FormSubform_order_lines')) return { order_lines: { data: [{ tenant_id: 7, order_id: 42, line_no: 1, qty: 3 }] } };
      if (text.includes('(delete:')) { deletes.push(variables); throw new Error('conflicted with the REFERENCE constraint'); }
      throw new Error(`unexpected query: ${text}`);
    });
    render(createElement(FormSubformPanel, { parent, child, subform, row: { tenant_id: 7, order_id: 42 } }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });

    await screen.findByText('3');
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));
    const dialog = await screen.findByRole('dialog');
    expect(deletes).toEqual([]);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }));

    await waitFor(() => expect(deletes).toHaveLength(1));
    expect(await screen.findByRole('alert')).toHaveTextContent('Delete failed: conflicted with the REFERENCE constraint');
  });
});

// A child form is lost by its own Close, by Add, and by any move of the parent.
describe('unsaved values in a child form', () => {
  const orders = table('orders', [column('tenant_id'), column('order_id'), column('note', { paramType: 'String', dbType: 'nvarchar' })], ['tenant_id', 'order_id']);
  const orderDef: FormDefinition = {
    table: 'orders', title: 'Order', columns: 1, subforms: [subform],
    fields: ['tenant_id', 'order_id', 'note'].map((c) => ({ column: c, label: c, control: 'text', readOnly: false, required: false, include: true })),
  };
  const schema = { loading: false, error: null, data: [orders, child], findTable: (n: string) => [orders, child].find((t) => t.name === n) } as SchemaContextValue;
  const line = { tenant_id: 7, order_id: 42, line_no: 1, qty: 3 };

  async function openOrder() {
    const rows = [{ tenant_id: 7, order_id: 42, note: 'first' }, { tenant_id: 7, order_id: 43, note: 'second' }];
    const state = { listFails: false, failedReads: 0, updates: 0 };
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes('FormBrowse_orders')) return { orders: { total: rows.length, data: [{ ...rows[Number(variables?.offset ?? 0)] }] } };
      if (text.includes('GetSingleRow_orders')) return { value: { data: [{ ...rows[1] }] } };
      if (text.includes('FormSubform_order_lines')) {
        if (state.listFails) { state.failedReads++; throw new Error('connection lost'); }
        return { order_lines: { data: [line] } };
      }
      if (text.includes('GetSingleRow_order_lines')) return { value: { data: [line] } };
      if (text.includes('(update:')) { state.updates++; return { orders: 1 }; }
      throw new Error(`unexpected query: ${text}`);
    });
    const onClose = vi.fn();
    render(createElement(FormRunnerView, { table: orders, definition: orderDef, schema, onClose }), { wrapper: wrapper({ query: query as GraphQLFetcher['query'] }) });
    await screen.findByRole('button', { name: 'Add Lines' });
    return { state, onClose };
  }

  const childForm = () => screen.getByRole('region', { name: 'Lines' });
  const qty = () => within(childForm()).getByLabelText('qty');
  const question = () => screen.queryByText('Discard unsaved changes?');
  const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
  // The parent's toolbar comes first in the document.
  const parentClick = (name: string) => fireEvent.click(screen.getAllByRole('button', { name })[0]);
  const childClick = (name: string) => fireEvent.click(within(childForm()).getByRole('button', { name }));
  async function editLine() {
    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    await waitFor(() => expect(qty()).toHaveValue(3));
    fireEvent.change(qty(), { target: { value: '8' } });
  }

  it('asks on the child form\'s own Close', async () => {
    const { onClose } = await openOrder();
    await editLine();
    childClick('Close form');
    expect(question()).toBeInTheDocument();
    click('Keep editing');
    await waitFor(() => expect(question()).not.toBeInTheDocument());
    expect(qty()).toHaveValue(8);
    childClick('Close form');
    click('Discard');
    await screen.findByRole('button', { name: 'Edit' });
    expect(onClose).not.toHaveBeenCalled();
  });

  it('asks before Add replaces an edited child form', async () => {
    await openOrder();
    await editLine();
    click('Add Lines');
    expect(question()).toBeInTheDocument();
    click('Keep editing');
    await waitFor(() => expect(question()).not.toBeInTheDocument());
    expect(qty()).toHaveValue(8);
    click('Add Lines');
    click('Discard');
    await waitFor(() => expect(qty()).toHaveValue(null));
  });

  const moves: [string, () => void][] = [
    ['Next', () => parentClick('Next record')],
    ['Last', () => parentClick('Last record')],
    ['New', () => parentClick('New record')],
    ['Go', () => {
      fireEvent.change(screen.getAllByLabelText('Jump to key')[0], { target: { value: '7::43' } });
      parentClick('Go to key');
    }],
    ['Close', () => parentClick('Close form')],
    ['Delete', () => fireEvent.click(screen.getAllByRole('button', { name: 'Delete' }).at(-1)!)],
  ];

  it.each(moves)('asks on the parent\'s %s, and keeps the child form on Keep editing', async (name, move) => {
    const { onClose } = await openOrder();
    await editLine();
    move();
    expect(question()).toBeInTheDocument();
    click('Keep editing');
    await waitFor(() => expect(question()).not.toBeInTheDocument());
    expect(qty()).toHaveValue(8);
    expect(onClose).not.toHaveBeenCalled();
    move();
    click('Discard');
    if (name === 'Close') await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
    else if (name === 'Delete') expect(await screen.findByText('Delete this row from orders?')).toBeInTheDocument();
    else await waitFor(() => expect(screen.queryByDisplayValue('8')).not.toBeInTheDocument());
  });

  it('asks nothing on a parent move when the child form is untouched', async () => {
    await openOrder();
    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    await waitFor(() => expect(qty()).toHaveValue(3));
    parentClick('Next record');
    expect(question()).not.toBeInTheDocument();
    await waitFor(() => expect(screen.getByLabelText('note')).toHaveValue('second'));
  });

  // With both parents cached the panel stayed mounted across a move, and the
  // child form came along under the other parent.
  it('does not carry a child form to another parent record', async () => {
    await openOrder();
    parentClick('Next record');
    await waitFor(() => expect(screen.getByLabelText('note')).toHaveValue('second'));
    await screen.findByRole('button', { name: 'Edit' });
    parentClick('Previous record');
    await waitFor(() => expect(screen.getByLabelText('note')).toHaveValue('first'));
    await editLine();
    parentClick('Next record');
    click('Discard');
    await waitFor(() => expect(screen.getByLabelText('note')).toHaveValue('second'));
    await screen.findByRole('button', { name: 'Edit' });
    expect(screen.queryByDisplayValue('8')).not.toBeInTheDocument();
  });

  it('keeps the child form through a parent Save, without asking', async () => {
    const { state } = await openOrder();
    await editLine();
    fireEvent.change(screen.getByLabelText('note'), { target: { value: 'changed' } });
    fireEvent.click(screen.getAllByRole('button', { name: 'Save' }).at(-1)!);
    await waitFor(() => expect(state.updates).toBe(1));
    expect(question()).not.toBeInTheDocument();
    expect(qty()).toHaveValue(8);
  });

  it('keeps the child form when a re-read of the rows fails', async () => {
    const { state } = await openOrder();
    await editLine();
    state.listFails = true;
    parentClick('Refresh record');
    // Control: the list was read again, and failed.
    await waitFor(() => expect(state.failedReads).toBeGreaterThan(0));
    await act(() => new Promise<void>((resolve) => setTimeout(resolve, 20)));
    expect(qty()).toHaveValue(8);
  });
});
