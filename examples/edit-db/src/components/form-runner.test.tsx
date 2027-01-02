import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor, act, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createElement, type ReactNode } from 'react';
import { FormRunnerView, resolveDefinitionTable, bindDefinitionToSchema } from './form-runner';
import { DISABLED_DIM, DISABLED_FILL } from './ui/button';
import { UnsavedEditsProvider } from '../hooks/useUnsavedEdits';
import { FetcherProvider, type GraphQLFetcher } from '../common/fetcher';
import type { Column, SchemaContextValue, Table } from '../types/schema';
import type { FormDefinition } from '../lib/form-definition';

function col(name: string, paramType: string, opts: Partial<Column> = {}): Column {
  return {
    dbName: name,
    graphQlName: name,
    name,
    label: name,
    paramType,
    dbType: paramType === 'Int' || paramType === 'Int!' ? 'int' : 'nvarchar',
    isPrimaryKey: false,
    isIdentity: false,
    isNullable: true,
    isReadOnly: false,
    metadata: {},
    ...opts,
  };
}

function tbl(name: string, primaryKeys: string[], columns: Column[]): Table {
  return {
    dbName: name,
    graphQlName: name,
    name,
    label: name,
    labelColumn: columns[0]?.name ?? 'id',
    primaryKeys,
    isEditable: true,
    metadata: {},
    columns,
    multiJoins: [],
    singleJoins: [],
  };
}

/**
 * A stateful in-memory fetcher backing one table. Dispatches on the query text
 * the runner's builders produce, so a test exercises the real hooks, real query
 * builders, and real row-id/composite-PK handling end to end — not mocks.
 */
function makeDb(table: Table, seed: Record<string, unknown>[]) {
  const pkCols = table.primaryKeys;
  const identity = table.columns.find((c) => c.isIdentity)?.name;
  let rows = seed.map((r) => ({ ...r }));
  let nextId = Math.max(0, ...rows.map((r) => Number(r[identity ?? ''] ?? 0))) + 1;

  const matchesPk = (row: Record<string, unknown>, key: Record<string, unknown>, prefix = '') =>
    pkCols.every((c) => String(row[c]) === String(key[`${prefix}${c}`]));

  const query = vi.fn(async (text: string, vars?: Record<string, unknown>) => {
    const v = vars ?? {};
    if (text.includes('FormBrowse_')) {
      const offset = Number(v.offset ?? 0);
      const row = rows[offset];
      // Return a COPY, as a real fetcher does — the response is fresh JSON, never
      // a live reference into the store. react-query's structural sharing still
      // collapses it back to the previous object when nothing actually changed.
      return { [table.name]: { total: rows.length, data: row ? [{ ...row }] : [] } };
    }
    if (text.includes('GetSingleRow_')) {
      const match = rows.find((r) => matchesPk(r, v, 'pk_'));
      return { value: { data: match ? [{ ...match }] : [] } };
    }
    if (text.includes('(insert:')) {
      const detail = v.detail as Record<string, unknown>;
      const row = { ...detail };
      if (identity) row[identity] = nextId++;
      rows.push(row);
      return { [table.name]: identity ? row[identity] : rows.length };
    }
    if (text.includes('(update:')) {
      const detail = v.detail as Record<string, unknown>;
      const idx = rows.findIndex((r) => matchesPk(r, detail));
      if (idx >= 0) rows[idx] = { ...rows[idx], ...detail };
      return { [table.name]: pkCols.length === 1 ? detail[pkCols[0]] : 1 };
    }
    if (text.includes('(delete:')) {
      const detail = v.detail as Record<string, unknown>;
      rows = rows.filter((r) => !matchesPk(r, detail));
      return { [table.name]: 1 };
    }
    throw new Error(`fake db: unexpected query: ${text}`);
  });

  return { query, getRows: () => rows };
}

function harness(fetcher: GraphQLFetcher) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });
  const wrapper = ({ children }: { children: ReactNode }) =>
    createElement(
      QueryClientProvider,
      { client: queryClient },
      createElement(FetcherProvider, { value: fetcher }, children),
    );
  return { wrapper, queryClient };
}

// ---- single-PK table ----

const usersTable = tbl('users', ['id'], [
  col('id', 'Int!', { isPrimaryKey: true, isIdentity: true, isNullable: false }),
  col('name', 'String', { isNullable: false }),
  col('active', 'Boolean'),
]);

const usersDef: FormDefinition = {
  table: 'dbo.users',
  title: 'User',
  columns: 1,
  fields: [
    { column: 'id', label: 'Id', control: 'number', readOnly: true, required: false, include: true },
    { column: 'name', label: 'Name', control: 'text', readOnly: false, required: true, include: true },
    { column: 'active', label: 'Active', control: 'checkbox', readOnly: false, required: false, include: true },
  ],
};

describe('FormRunnerView — single PK', () => {
  beforeEach(() => vi.clearAllMocks());

  // UI-041: the navigation buttons showed only glyphs (⏮ ◀ ▶ ⏭ ⟳ ✕) that
  // render as emoji; they say what they do, inside their accessible names.
  it('labels the record navigation buttons with words', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef, onClose: () => {} }), { wrapper });
    const toolbar = await screen.findByRole('toolbar', { name: 'Record navigation' });
    const texts = within(toolbar).getAllByRole('button').map((b) => [b.textContent ?? '', b.getAttribute('aria-label') ?? '']);
    for (const [text, name] of texts) {
      expect(text).toMatch(/[A-Za-z]/);
      expect(name.toLowerCase()).toContain(text.replace(/[«»‹›]/g, '').trim().toLowerCase());
    }
    expect(texts.map(([text]) => text).join(' ')).not.toMatch(/[⏮◀▶⏭⟳✕]/u);
  });

  // A disabled Previous or Save had no disabled look at all: the runner's own
  // button classes carried no disabled: or aria-disabled: rule.
  it('gives its buttons the shared disabled look', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef, onClose: () => {} }), { wrapper });
    const previous = await screen.findByRole('button', { name: 'Previous record' });
    const save = screen.getByRole('button', { name: 'Save' });
    for (const token of DISABLED_DIM.split(' ')) {
      expect(previous.className.split(/\s+/)).toContain(token);
      expect(save.className.split(/\s+/)).toContain(token);
    }
    for (const token of DISABLED_FILL.split(' ')) expect(save.className.split(/\s+/)).toContain(token);
  });

  // R2-22 sibling: role="toolbar" promises one Tab stop with arrows along it;
  // each of the record toolbar's controls was its own Tab stop.
  it('makes the record toolbar one Tab stop that arrows walk', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }, { id: 2, name: 'Grace', active: false }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef, onClose: () => {} }), { wrapper });
    const toolbar = await screen.findByRole('toolbar', { name: 'Record navigation' });
    await waitFor(() => expect(within(toolbar).getByRole('button', { name: 'Next record' })).toBeEnabled());
    const stops = [...toolbar.querySelectorAll<HTMLButtonElement>('button, input')].filter((el) => el.tabIndex === 0 && !el.disabled);
    expect(stops).toHaveLength(1);
    stops[0].focus();
    fireEvent.keyDown(stops[0], { key: 'End' });
    expect(within(toolbar).getByRole('button', { name: 'Close form' })).toHaveFocus();
    fireEvent.keyDown(document.activeElement!, { key: 'ArrowLeft' });
    expect(within(toolbar).getByRole('button', { name: 'New record' })).toHaveFocus();
    // The jump box keeps its arrows for the caret.
    const jump = within(toolbar).getByRole('textbox', { name: 'Jump to key' });
    jump.focus();
    fireEvent.keyDown(jump, { key: 'ArrowLeft' });
    expect(jump).toHaveFocus();
  });

  // R2-04: the identity Id showed as "Id *", a required input like any other.
  it('marks only the fields the reader can change as required, and greys the rest', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    // The definition asks for Id as required: the identity still wins.
    const def = { ...usersDef, fields: usersDef.fields.map((f) => (f.column === 'id' ? { ...f, readOnly: false, required: true } : f)) };
    render(createElement(FormRunnerView, { table: usersTable, definition: def, onClose: () => {} }), { wrapper });
    await waitFor(() => expect((document.getElementById('id') as HTMLInputElement | null)?.value).toBe('1'));
    const id = document.getElementById('id')!;
    expect(id).toBeDisabled();
    expect(id.className).toMatch(/disabled:bg-muted/);
    expect(id.closest('label')!.textContent).not.toContain('*');
    // Control: an editable required field keeps its asterisk.
    expect(document.getElementById('name')!.closest('label')!.textContent).toContain('*');
  });

  it('navigates records and edits + saves a value that persists on re-query', async () => {
    const db = makeDb(usersTable, [
      { id: 1, name: 'Ada', active: true },
      { id: 2, name: 'Grace', active: false },
    ]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef }), { wrapper });

    // First record loads.
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    expect(screen.getByLabelText('Record position')).toHaveTextContent('Record 1 of 2');

    // Navigate to the second record.
    fireEvent.click(screen.getByLabelText('Next record'));
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Grace'));
    expect(screen.getByLabelText('Record position')).toHaveTextContent('Record 2 of 2');

    // Edit and save.
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Grace Hopper' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    // Persisted in the backing store, and re-read into the displayed input.
    await waitFor(() => expect(db.getRows()[1].name).toBe('Grace Hopper'));
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Grace Hopper'));
  });

  it('creates a new record and lands on the created row using the PK from the mutation result', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));

    fireEvent.click(screen.getByLabelText('New record'));
    await waitFor(() => expect(screen.getByLabelText('Record position')).toHaveTextContent('New record'));
    // The identity PK is not editable when creating.
    expect(screen.getByLabelText('Id')).toBeDisabled();

    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Katherine' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));

    // Inserted (identity assigned) and landed on the created row (key 2).
    await waitFor(() => expect(db.getRows().some((r) => r.name === 'Katherine')).toBe(true));
    await waitFor(() => expect(screen.getByLabelText('Record position')).toHaveTextContent('Record with key 2'));
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Katherine'));
  });

  it('blocks save and shows a per-field error when a required field is empty', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(screen.getByText(/name is required/i)).toBeInTheDocument());
    // No update reached the store.
    expect(db.getRows()[0].name).toBe('Ada');
  });

  // A WordPress draft holds an empty excerpt in a NOT NULL column: the form
  // refused to save any other field, and would have sent every field back.
  it('saves a changed field past an untouched blank required one, and sends nothing else', async () => {
    const posts = tbl('posts', ['id'], [
      col('id', 'Int!', { isPrimaryKey: true, isIdentity: true, isNullable: false }),
      col('title', 'String!', { isNullable: false, required: true }),
      col('excerpt', 'String!', { isNullable: false, required: true }),
    ]);
    const definition: FormDefinition = {
      table: 'dbo.posts', title: 'Post', columns: 1,
      fields: ['title', 'excerpt'].map((column) => (
        { column, label: column, control: 'text' as const, readOnly: false, required: true, include: true })),
    };
    const db = makeDb(posts, [{ id: 7, title: 'Autumn route', excerpt: '' }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: posts, definition }), { wrapper });
    const updates = () => db.query.mock.calls.filter(([q]) => q.includes('(update:')).map(([, v]) => v?.detail);

    await waitFor(() => expect(screen.getByLabelText('title')).toHaveValue('Autumn route'));
    fireEvent.change(screen.getByLabelText('title'), { target: { value: 'Autumn route, 9 km' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(updates()).toEqual([{ id: 7, title: 'Autumn route, 9 km' }]));
  });

  it('keeps in-progress edits when a background refetch re-resolves the same row', async () => {
    // A refetch (window focus, or the invalidateQueries fired after any save or
    // delete) yields a NEW row object for the SAME row. The seeding effect used
    // to depend on that object's identity, so it re-ran and overwrote whatever
    // the user had typed — silent loss of unsaved work.
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper, queryClient } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Ada Lovelace' } });

    // Someone else changes a DIFFERENT column on the same row, and inserts a row.
    // The column change is what mints a new row object (react-query's structural
    // sharing collapses an unchanged response back to the previous object, so
    // without it the effect would never re-run and this test would be vacuous).
    // The inserted row bumps `total`, giving a NON-DRAFT signal that proves the
    // refetch actually rendered before the draft is asserted on.
    db.getRows()[0].active = false;
    db.getRows().push({ id: 2, name: 'Grace', active: true });
    await act(async () => {
      await queryClient.invalidateQueries({ predicate: (q) => q.queryKey[4] === 'formRunner' });
    });
    await waitFor(() =>
      expect(screen.getByLabelText('Record position')).toHaveTextContent('Record 1 of 2'),
    );

    expect(screen.getByLabelText('Name')).toHaveValue('Ada Lovelace');
    // And the unsaved edit really is still unsaved.
    expect(db.getRows()[0].name).toBe('Ada');
  });

  // 94ad2bf7's sibling: dirty means changed, not touched. An edit typed back to
  // the loaded value must not pin the form, or a concurrent writer's change
  // never reaches it and Save writes the old values back over that change.
  it('re-seeds on a refetch when an edit was typed back to the loaded value', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper, queryClient } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Ada L' } });
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Ada' } });

    // Another client renames the row; the form is not dirty, so it shows that.
    db.getRows()[0].name = 'Ada King';
    await act(async () => {
      await queryClient.invalidateQueries({ predicate: (q) => q.queryKey[4] === 'formRunner' });
    });
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada King'));
  });

  // 213cf469's sibling: the form runner reads a record once and caches it for
  // minutes; a change made elsewhere needs a way onto the screen.
  it('shows a change made by another client after Refresh record, and not before', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef }), { wrapper });
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));

    db.getRows()[0].name = 'Ada King';
    expect(screen.getByLabelText('Name')).toHaveValue('Ada');

    fireEvent.click(screen.getByRole('button', { name: 'Refresh record' }));
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada King'));
  });

  it('re-seeds from the server when navigating to another row with edits pending', async () => {
    // The dirty guard must not outlive the row it protects: moving to a
    // different record has to show that record, not the abandoned draft.
    const db = makeDb(usersTable, [
      { id: 1, name: 'Ada', active: true },
      { id: 2, name: 'Grace', active: false },
    ]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'discard me' } });

    fireEvent.click(screen.getByLabelText('Next record'));
    fireEvent.click(screen.getByRole('button', { name: 'Discard' }));
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Grace'));
  });

  it('respects visible=false from an app-metadata widget hint', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(
      createElement(FormRunnerView, {
        table: usersTable,
        definition: usersDef,
        fieldMetadata: { active: { visible: false } },
      }),
      { wrapper },
    );
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    expect(screen.queryByLabelText('Active')).not.toBeInTheDocument();
  });
});

// ---- composite-PK table (2-column PK) ----

const orderItemsTable = tbl('order_items', ['order_id', 'line_no'], [
  col('order_id', 'Int!', { isPrimaryKey: true, isNullable: false }),
  col('line_no', 'Int!', { isPrimaryKey: true, isNullable: false }),
  col('qty', 'Int'),
]);

const orderItemsDef: FormDefinition = {
  table: 'sales.order_items',
  title: 'Order Item',
  columns: 2,
  fields: [
    { column: 'order_id', label: 'Order', control: 'number', readOnly: false, required: true, include: true },
    { column: 'line_no', label: 'Line', control: 'number', readOnly: false, required: true, include: true },
    { column: 'qty', label: 'Qty', control: 'number', readOnly: false, required: false, include: true },
  ],
};

describe('FormRunnerView — composite (2-column) PK', () => {
  beforeEach(() => vi.clearAllMocks());

  it('edits and saves against a composite key, then re-reads the row', async () => {
    const db = makeDb(orderItemsTable, [
      { order_id: 10, line_no: 1, qty: 5 },
      { order_id: 10, line_no: 2, qty: 8 },
    ]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: orderItemsTable, definition: orderItemsDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Qty')).toHaveValue(5));
    // PK columns are locked while browsing.
    expect(screen.getByLabelText('Order')).toBeDisabled();
    expect(screen.getByLabelText('Line')).toBeDisabled();

    fireEvent.click(screen.getByLabelText('Next record'));
    await waitFor(() => expect(screen.getByLabelText('Qty')).toHaveValue(8));

    fireEvent.change(screen.getByLabelText('Qty'), { target: { value: '12' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    // Exactly the (10,2) row changed — the composite WHERE targeted one row.
    await waitFor(() => {
      const r = db.getRows().find((x) => x.order_id === 10 && x.line_no === 2);
      expect(r?.qty).toBe(12);
    });
    expect(db.getRows().find((x) => x.order_id === 10 && x.line_no === 1)?.qty).toBe(5);
  });

  it('creates a composite-key row (client-supplied key) and lands on it', async () => {
    const db = makeDb(orderItemsTable, [{ order_id: 10, line_no: 1, qty: 5 }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: orderItemsTable, definition: orderItemsDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Qty')).toHaveValue(5));

    fireEvent.click(screen.getByLabelText('New record'));
    await waitFor(() => expect(screen.getByLabelText('Record position')).toHaveTextContent('New record'));
    // A non-identity composite key is editable when creating.
    expect(screen.getByLabelText('Order')).not.toBeDisabled();
    expect(screen.getByLabelText('Line')).not.toBeDisabled();

    fireEvent.change(screen.getByLabelText('Order'), { target: { value: '10' } });
    fireEvent.change(screen.getByLabelText('Line'), { target: { value: '3' } });
    fireEvent.change(screen.getByLabelText('Qty'), { target: { value: '9' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));

    await waitFor(() =>
      expect(db.getRows().some((r) => r.order_id === 10 && r.line_no === 3 && r.qty === 9)).toBe(true),
    );
    // Landed on the created composite row via its route key.
    await waitFor(() => expect(screen.getByLabelText('Record position')).toHaveTextContent('Record with key 10, 3'));
    await waitFor(() => expect(screen.getByLabelText('Qty')).toHaveValue(9));
  });

  it('jumps to a composite key and deletes the exact row', async () => {
    const db = makeDb(orderItemsTable, [
      { order_id: 10, line_no: 1, qty: 5 },
      { order_id: 10, line_no: 2, qty: 8 },
    ]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: orderItemsTable, definition: orderItemsDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Qty')).toHaveValue(5));

    // Jump straight to the (10,2) row by its composite route key.
    fireEvent.change(screen.getByLabelText('Jump to key'), { target: { value: '10::2' } });
    fireEvent.click(screen.getByLabelText('Go to key'));
    await waitFor(() => expect(screen.getByLabelText('Qty')).toHaveValue(8));

    // Delete only asks; nothing is removed until the dialog is confirmed.
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));
    const dialog = await screen.findByRole('dialog');
    expect(db.getRows()).toHaveLength(2);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(db.getRows()).toHaveLength(1));
    expect(db.getRows()[0]).toMatchObject({ order_id: 10, line_no: 1 });
  });
});

describe('FormRunnerView — pinned key navigation', () => {
  it('offers only First while the runner sits on a key with no known position', async () => {
    // Opened on a key (Jump, or a subform's Edit), the runner has no offset and
    // no total. Next used to resolve to offset 0 or 1 of the whole table: a
    // different row than the one after the pinned key.
    const db = makeDb(usersTable, [
      { id: 1, name: 'Ada', active: true },
      { id: 2, name: 'Grace', active: false },
      { id: 3, name: 'Edsger', active: true },
    ]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef, initialPkRoute: '2' }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Grace'));
    expect(screen.getByLabelText('Next record')).toBeDisabled();
    expect(screen.getByLabelText('Previous record')).toBeDisabled();
    expect(screen.getByLabelText('Last record')).toBeDisabled();
    expect(screen.getByLabelText('First record')).toBeEnabled();

    fireEvent.click(screen.getByLabelText('First record'));
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    expect(screen.getByLabelText('Record position')).toHaveTextContent('Record 1 of 3');
  });
});

// ---- a SQL Server-shaped table: database names differ from GraphQL names ----

// The desktop form builder saves database column names (OrderId); the schema's
// fields are GraphQL names (orderId).
const ordersTable: Table = {
  ...tbl('salesOrder', ['orderId'], [
    col('orderId', 'Int!', { dbName: 'OrderId', isPrimaryKey: true, isIdentity: true, isNullable: false }),
    col('status', 'String', { dbName: 'Status', isNullable: false }),
    col('total', 'Decimal', { dbName: 'Total' }),
  ]),
  dbName: 'SalesOrder',
};

const ordersDef: FormDefinition = {
  table: 'dbo.SalesOrder',
  title: 'Sales Order',
  columns: 1,
  fields: [
    { column: 'OrderId', label: 'Order Id', control: 'number', readOnly: true, required: false, include: true },
    { column: 'Status', label: 'Status', control: 'text', readOnly: false, required: true, include: true },
    { column: 'Total', label: 'Total', control: 'number', readOnly: false, required: false, include: true },
  ],
};

describe('FormRunnerView — a definition saved with database column names', () => {
  beforeEach(() => vi.clearAllMocks());

  it('binds each field to its GraphQL column, reads the row and saves an edit', async () => {
    const db = makeDb(ordersTable, [{ orderId: 1, status: 'Packed', total: 575 }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: ordersTable, definition: ordersDef }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText(/^Status/)).toHaveValue('Packed'));
    expect(screen.queryByText(/no fields that match/)).toBeNull();
    // The read selects GraphQL names, never the database names.
    const browse = db.query.mock.calls.map((c) => c[0] as string).find((t) => t.includes('FormBrowse_'))!;
    expect(browse).toMatch(/\{ orderId status total \}/);
    expect(browse).not.toMatch(/\bStatus\b/);

    fireEvent.change(screen.getByLabelText(/^Status/), { target: { value: 'Shipped' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(db.getRows()[0].status).toBe('Shipped'));
  });

  it('applies a widget hint keyed by the database name', async () => {
    const db = makeDb(ordersTable, [{ orderId: 1, status: 'Packed', total: 575 }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: ordersTable, definition: ordersDef, fieldMetadata: { Total: { visible: false } } }), { wrapper });

    await waitFor(() => expect(screen.getByLabelText(/^Status/)).toHaveValue('Packed'));
    expect(screen.queryByLabelText(/^Total/)).toBeNull();
  });
});

describe('bindDefinitionToSchema', () => {
  it('rewrites subform parent and child columns to each table\'s GraphQL names', () => {
    const lines = { ...tbl('orderLine', ['orderLineId'], [
      col('orderLineId', 'Int!', { dbName: 'OrderLineId', isPrimaryKey: true }),
      col('orderId', 'Int', { dbName: 'OrderId' }),
    ]), dbName: 'OrderLine' };
    const schema = { data: [ordersTable, lines], findTable: (n: string) => [ordersTable, lines].find((t) => t.name === n) } as unknown as SchemaContextValue;
    const def: FormDefinition = { ...ordersDef, subforms: [{ relationship: 'dbo.OrderLine:OrderId', childTable: 'dbo.OrderLine', parentColumns: ['OrderId'], childColumns: ['OrderId'], label: 'Order Line', mode: 'grid' }] };
    const bound = bindDefinitionToSchema(def, ordersTable, schema).definition;
    expect(bound.fields.map((f) => f.column)).toEqual(['orderId', 'status', 'total']);
    expect(bound.subforms![0].parentColumns).toEqual(['orderId']);
    expect(bound.subforms![0].childColumns).toEqual(['orderId']);
  });

  it('keeps a name the table does not have, so it is dropped downstream as before', () => {
    const def: FormDefinition = { ...ordersDef, fields: [{ ...ordersDef.fields[1], column: 'Gone' }] };
    expect(bindDefinitionToSchema(def, ordersTable).definition.fields[0].column).toBe('Gone');
  });
});

describe('resolveDefinitionTable', () => {
  const schema: SchemaContextValue = {
    loading: false,
    error: null,
    data: [usersTable],
    findTable: (n) => (n === 'users' ? usersTable : undefined),
  };

  it('resolves a qualified definition table against the GraphQL name', () => {
    expect(resolveDefinitionTable(schema, 'dbo.users')).toBe(usersTable);
    expect(resolveDefinitionTable(schema, 'users')).toBe(usersTable);
    expect(resolveDefinitionTable(schema, 'dbo.missing')).toBeUndefined();
  });
});

// ---- a foreign key and a money column, as the desktop film's order form ----

const customerTable: Table = {
  ...tbl('customer', ['customerId'], [
    col('customerId', 'Int!', { isPrimaryKey: true, isIdentity: true, isNullable: false }),
    col('name', 'String', { isNullable: false }),
  ]),
  labelColumn: 'name',
};

const orderWithFk: Table = {
  ...tbl('salesOrder', ['orderId'], [
    col('orderId', 'Int!', { isPrimaryKey: true, isIdentity: true, isNullable: false }),
    col('customerId', 'Int!', { isNullable: false }),
    col('total', 'Decimal', { dbType: 'money' }),
  ]),
  labelColumn: 'orderId',
  singleJoins: [{ name: 'customer', fieldName: 'customer', sourceColumnNames: ['customerId'], destinationTable: 'customer', destinationColumnNames: ['customerId'] }],
};

const orderFkDef: FormDefinition = {
  table: 'dbo.salesOrder',
  title: 'Sales Order',
  columns: 1,
  fields: [
    { column: 'customerId', label: 'Customer', control: 'number', readOnly: false, required: true, include: true },
    { column: 'total', label: 'Total', control: 'number', readOnly: false, required: false, include: true },
  ],
};

const fkSchema: SchemaContextValue = {
  loading: false,
  error: null,
  data: [orderWithFk, customerTable],
  findTable: (n) => [orderWithFk, customerTable].find((t) => t.name === n),
};

function orderFkDb(total: unknown, customerId = 8) {
  const db = makeDb(orderWithFk, [{ orderId: 1, customerId, total }]);
  const customers = [{ key: 3, label: 'Brackenridge Nursery' }, { key: 8, label: 'Ashgrove School' }];
  const query = vi.fn(async (text: string, vars?: Record<string, unknown>) => {
    if (text.includes('_RefValue(')) {
      return { values: { data: customers.filter((c) => String(c.key) === String(vars?.key)) } };
    }
    if (text.includes('_Ref(')) return { values: { data: customers } };
    return db.query(text, vars);
  });
  return { ...db, query };
}

describe('FormRunnerView — foreign key and money fields', () => {
  beforeEach(() => vi.clearAllMocks());

  it('names the linked row by its label, not its key, and saves the key picked', async () => {
    const db = orderFkDb('575.0000');
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: orderWithFk, definition: orderFkDef, schema: fkSchema }), { wrapper });

    const customer = await screen.findByLabelText(/^Customer/);
    await waitFor(() => expect(customer).toHaveDisplayValue('Ashgrove School'));
    // The lookup reads the customer's label column, the one the grid's FK cell shows.
    const lookup = db.query.mock.calls.map((c) => c[0] as string).find((t) => t.includes('_RefValue('))!;
    expect(lookup).toMatch(/label: name\b/);

    fireEvent.focus(customer);
    await waitFor(() => expect(within(customer).getByRole('option', { name: 'Brackenridge Nursery' })).toBeInTheDocument());
    fireEvent.change(customer, { target: { value: '3' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(String(db.getRows()[0].customerId)).toBe('3'));
  });

  // T-07: a key no customer has showed as a bare key, like any other.
  it('shows a key no linked row has as the key, marked as matching nothing', async () => {
    const db = orderFkDb('575.0000', 17);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: orderWithFk, definition: orderFkDef, schema: fkSchema }), { wrapper });

    const customer = await screen.findByLabelText(/^Customer/);
    await waitFor(() => expect(customer).toHaveDisplayValue(`17 (no matching ${customerTable.label} row)`));
  });

  it('shows money as the grid does at rest and the stored value while editing', async () => {
    const db = orderFkDb('1341.0000');
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    render(createElement(FormRunnerView, { table: orderWithFk, definition: orderFkDef, schema: fkSchema }), { wrapper });

    const total = await screen.findByLabelText(/^Total/);
    await waitFor(() => expect(total).toHaveValue('1,341.00'));
    // A text input: type="number" reads money through a double and refuses grouping.
    expect(total).toHaveAttribute('type', 'text');

    fireEvent.focus(total);
    expect(total).toHaveValue('1341.00');
    fireEvent.change(total, { target: { value: '1400.5' } });
    fireEvent.blur(total);
    expect(total).toHaveValue('1,400.50');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    // What the reader typed is saved, never the display text.
    await waitFor(() => expect(db.getRows()[0].total).toBe('1400.5'));
  });
});

// A Dropdown saved for a column with nothing to choose from drew an empty
// select: the stored value was invisible.
describe('FormRunnerView — a Dropdown on a column with no choices', () => {
  it('shows the stored value in the input the column takes', async () => {
    const db = makeDb(usersTable, [{ id: 1, name: 'Ada', active: true }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    const def = { ...usersDef, fields: usersDef.fields.map((f) => (f.column === 'id' ? f : { ...f, control: 'select' as const })) };
    render(createElement(FormRunnerView, { table: usersTable, definition: def }), { wrapper });
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Ada'));
    expect(screen.getByLabelText('Name').tagName).toBe('INPUT');
    expect(screen.getByLabelText('Active')).toBeChecked();
  });
});

// Leaving a record dropped typed values without a word: every way out asks first.
describe('FormRunnerView — unsaved values', () => {
  const people = [
    { id: 1, name: 'Ada', active: true },
    { id: 2, name: 'Grace', active: false },
    { id: 3, name: 'Alan', active: true },
  ];
  const nameBox = () => screen.getByLabelText('Name');
  const position = () => screen.getByRole('status', { name: 'Record position' });
  const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
  const question = () => screen.queryByText('Discard unsaved changes?');
  const type = (value: string) => fireEvent.change(nameBox(), { target: { value } });

  /** The runner on the middle record, so every navigation button is live. */
  async function onSecondRecord(extra: Partial<Parameters<typeof FormRunnerView>[0]> = {}) {
    const db = makeDb(usersTable, people);
    const { wrapper, queryClient } = harness({ query: db.query as GraphQLFetcher['query'] });
    const onClose = vi.fn();
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef, onClose, ...extra }), { wrapper });
    await waitFor(() => expect(nameBox()).toHaveValue('Ada'));
    click('Next record');
    await waitFor(() => expect(nameBox()).toHaveValue('Grace'));
    return { db, queryClient, onClose };
  }

  const jumpToThree = () => {
    fireEvent.change(screen.getByLabelText('Jump to key'), { target: { value: '3' } });
    click('Go to key');
  };
  const waysOut: [string, () => void, (onClose: ReturnType<typeof vi.fn>) => Promise<void>][] = [
    ['First', () => click('First record'), () => waitFor(() => expect(nameBox()).toHaveValue('Ada'))],
    ['Previous', () => click('Previous record'), () => waitFor(() => expect(nameBox()).toHaveValue('Ada'))],
    ['Next', () => click('Next record'), () => waitFor(() => expect(nameBox()).toHaveValue('Alan'))],
    ['Last', () => click('Last record'), () => waitFor(() => expect(nameBox()).toHaveValue('Alan'))],
    ['New', () => click('New record'), () => waitFor(() => expect(nameBox()).toHaveValue(''))],
    ['Go', jumpToThree, () => waitFor(() => expect(nameBox()).toHaveValue('Alan'))],
    ['Close', () => click('Close form'), async (onClose) => { await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1)); }],
  ];

  it.each(waysOut)('%s asks first: Keep editing changes nothing, Discard moves on', async (_, leave, moved) => {
    const { onClose } = await onSecondRecord();
    type('Grace Hopper');
    leave();
    expect(question()).toBeInTheDocument();
    click('Keep editing');
    await waitFor(() => expect(question()).not.toBeInTheDocument());
    expect(nameBox()).toHaveValue('Grace Hopper');
    expect(position()).toHaveTextContent('Record 2 of 3');
    expect(onClose).not.toHaveBeenCalled();
    leave();
    click('Discard');
    await moved(onClose);
    expect(question()).not.toBeInTheDocument();
  });

  it.each(waysOut)('%s asks nothing without an edit, or with a value typed back', async (_, leave, moved) => {
    const { onClose } = await onSecondRecord();
    type('Grace Hopper');
    type('Grace');
    leave();
    expect(question()).not.toBeInTheDocument();
    await moved(onClose);
  });

  it('asks on a new record with typed values, and Discard clears them', async () => {
    await onSecondRecord();
    click('New record');
    type('Katherine');
    click('New record');
    expect(question()).toBeInTheDocument();
    click('Discard');
    await waitFor(() => expect(nameBox()).toHaveValue(''));
    expect(position()).toHaveTextContent('New record');
  });

  it('asks before Delete, and cancelling the delete keeps the typed values', async () => {
    const { db } = await onSecondRecord();
    type('Grace Hopper');
    click('Delete');
    expect(question()).toBeInTheDocument();
    click('Discard');
    await screen.findByText('Delete this row from users?');
    click('Cancel');
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(nameBox()).toHaveValue('Grace Hopper');
    expect(db.getRows()).toHaveLength(3);
  });

  it('asks nothing after a successful Save', async () => {
    const { db } = await onSecondRecord();
    type('Grace Hopper');
    click('Save');
    await waitFor(() => expect(db.getRows()[1].name).toBe('Grace Hopper'));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled());
    click('Next record');
    expect(question()).not.toBeInTheDocument();
    await waitFor(() => expect(nameBox()).toHaveValue('Alan'));
  });

  it('lands on the created row after Create without asking', async () => {
    const { onClose } = await onSecondRecord();
    click('New record');
    type('Katherine');
    click('Create');
    await waitFor(() => expect(position()).toHaveTextContent('Record with key 4'));
    await waitFor(() => expect(nameBox()).toHaveValue('Katherine'));
    click('Close form');
    expect(question()).not.toBeInTheDocument();
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('does not take a new record\'s prefilled values for edits', () => {
    const db = makeDb(usersTable, people);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    const onClose = vi.fn();
    render(createElement(FormRunnerView, { table: usersTable, definition: usersDef, onClose, startInNewMode: true, initialValues: { name: 'Prefilled' } }), { wrapper });
    expect(nameBox()).toHaveValue('Prefilled');
    click('Close form');
    expect(question()).not.toBeInTheDocument();
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  // The input holds a cut-down form of the stored instant: typing it back is
  // no edit, though the two texts differ.
  it('asks nothing when a date and time is typed back to what was loaded', async () => {
    const events = tbl('events', ['id'], [
      col('id', 'Int!', { isPrimaryKey: true, isIdentity: true, isNullable: false }),
      col('at', 'DateTime', { dbType: 'datetimeoffset' }),
    ]);
    const def: FormDefinition = { table: 'events', title: 'Event', columns: 1, fields: [{ column: 'at', label: 'At', control: 'datetime', readOnly: false, required: false, include: true }] };
    const db = makeDb(events, [{ id: 1, at: '2020-01-02T10:30:45+02:00' }]);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    const onClose = vi.fn();
    render(createElement(FormRunnerView, { table: events, definition: def, onClose }), { wrapper });
    await waitFor(() => expect(screen.getByLabelText('At')).toHaveValue('2020-01-02T10:30:45'));
    fireEvent.change(screen.getByLabelText('At'), { target: { value: '2021-01-02T10:30:45' } });
    fireEvent.change(screen.getByLabelText('At'), { target: { value: '2020-01-02T10:30:45' } });
    click('Close form');
    expect(question()).not.toBeInTheDocument();
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  // A row added before this one moves another record to its offset: Refresh
  // re-seeded the form with that record and dropped what was typed.
  it('keeps the typed values and their record when a re-read finds another row at this position', async () => {
    const { db } = await onSecondRecord();
    type('Grace Hopper');
    db.getRows().unshift({ id: 9, name: 'Barbara', active: true });
    click('Refresh record');
    await waitFor(() => expect(position()).toHaveTextContent('of 4'));
    expect(nameBox()).toHaveValue('Grace Hopper');
    click('Save');
    await waitFor(() => expect(db.getRows().find((r) => r.id === 2)!.name).toBe('Grace Hopper'));
    expect(db.getRows().find((r) => r.id === 1)!.name).toBe('Ada');
  });

  it('tells a host while it holds unsaved values', async () => {
    const db = makeDb(usersTable, people);
    const { wrapper } = harness({ query: db.query as GraphQLFetcher['query'] });
    const onChange = vi.fn();
    const view = render(
      createElement(UnsavedEditsProvider, { onChange, children: createElement(FormRunnerView, { table: usersTable, definition: usersDef }) }),
      { wrapper },
    );
    await waitFor(() => expect(nameBox()).toHaveValue('Ada'));
    expect(onChange).not.toHaveBeenCalled();
    type('Ada L');
    expect(onChange.mock.calls).toEqual([[true]]);
    view.unmount();
    expect(onChange.mock.calls).toEqual([[true], [false]]);
  });
});
