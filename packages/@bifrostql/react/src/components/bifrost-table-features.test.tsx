import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import {
  render,
  screen,
  within,
  fireEvent,
  waitFor,
  act,
} from '@testing-library/react';
import { Component, useState, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DbSchemaProjection } from '@bifrostql/types';
import { BifrostProvider } from './bifrost-provider';
import { BifrostTable } from './bifrost-table';
import type { BifrostTableProps, TableToolbarActions } from './bifrost-table';
import type { ColumnConfig } from '../hooks/use-bifrost-table';
import { getTheme } from './table-theme';

const FULL_ACCESS: DbSchemaProjection = {
  graphQlName: 'users',
  primaryKeys: ['id'],
  allowedActions: ['read', 'create', 'update', 'delete'],
  columns: ['id', 'name', 'team'].map((graphQlName) => ({
    graphQlName,
    readable: true,
    writable: true,
  })),
};

const COLUMNS: ColumnConfig[] = [
  { field: 'id', header: 'ID' },
  { field: 'name', header: 'Name' },
  { field: 'team', header: 'Team' },
];

const USERS = [
  { id: 1, name: 'Alice', team: 'Red' },
  { id: 2, name: 'Bob', team: 'Red' },
  { id: 3, name: 'Cara', team: 'Blue' },
  { id: 4, name: 'Dan', team: 'Red' },
];

interface Sent {
  query: string;
  variables?: Record<string, unknown>;
}

/**
 * `users` reads answer with `rows`; `orders` reads (child rows and searchVia)
 * answer with `orders`, narrowed by a top-level `user_id` `_eq`/`_in` filter
 * and the read's `limit` (the `total` counts every match); the policy read
 * grants everything.
 */
function createServer(
  rows: Record<string, unknown>[] = USERS,
  orders: Record<string, unknown>[] = [],
  sortMembers?: string[],
  links?: {
    singleJoins: Array<{ fieldName: string; sourceColumnNames: string[] }>;
    multiJoins: Array<{ fieldName: string }>;
  },
) {
  const sent: Sent[] = [];
  const respond = (data: unknown) =>
    Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data }),
    } as Response);
  const fetchMock = vi.fn((_input: RequestInfo | URL, init?: RequestInit) => {
    const body = JSON.parse(String(init?.body)) as Sent;
    sent.push(body);
    if (body.query.includes('query SearchLinks(')) {
      // The table's links for dotted search fields; none when the test names none.
      return respond({ _dbSchema: links ? [links] : [] });
    }
    if (body.query.includes('_dbSchema')) {
      return respond({ _grants: [], _dbSchema: [FULL_ACCESS] });
    }
    if (body.query.includes('__type(')) {
      // The sort enum by introspection; null when the test names no members.
      return respond({
        __type: sortMembers
          ? { enumValues: sortMembers.map((name) => ({ name })) }
          : null,
      });
    }
    if (body.query.includes('orders(')) {
      const byUser = (
        body.variables?.filter as
          { user_id?: { _eq?: unknown; _in?: unknown[] } } | undefined
      )?.user_id;
      const matches = byUser
        ? orders.filter((o) =>
            byUser._in
              ? byUser._in.includes(o.user_id)
              : o.user_id === byUser._eq,
          )
        : orders;
      const limit = /limit: (\d+)/.exec(body.query)?.[1];
      return respond({
        orders: {
          total: matches.length,
          data: limit ? matches.slice(0, Number(limit)) : matches,
        },
      });
    }
    return respond({ users: { total: rows.length, data: rows } });
  });
  globalThis.fetch = fetchMock as unknown as typeof fetch;
  return {
    sent,
    userReads: () => sent.filter((b) => b.query.includes('users(')),
    orderReads: () => sent.filter((b) => b.query.includes('orders(')),
  };
}

function renderTable(props: Partial<BifrostTableProps> = {}) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  });
  const Wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>
      <BifrostProvider config={{ endpoint: 'http://localhost:5000/graphql' }}>
        {children}
      </BifrostProvider>
    </QueryClientProvider>
  );
  return render(
    <Wrapper>
      <BifrostTable
        table="users"
        columns={COLUMNS}
        urlSync={false}
        {...props}
      />
    </Wrapper>,
  );
}

let originalFetch: typeof globalThis.fetch;
beforeEach(() => {
  originalFetch = globalThis.fetch;
});
afterEach(() => {
  globalThis.fetch = originalFetch;
  vi.restoreAllMocks();
});

async function loaded() {
  await waitFor(() => expect(screen.getByText('Alice')).toBeInTheDocument());
}

/** The text of each body row, group rows included, in order. */
function bodyRowTexts(): string[] {
  const body = screen
    .getAllByRole('rowgroup')
    .find((g) => g.tagName === 'TBODY')!;
  return within(body)
    .getAllByRole('row')
    .map((row) => row.textContent ?? '');
}

describe('BifrostTable groupBy', () => {
  it('starts a group row each time the field changes, in row order', async () => {
    createServer();
    renderTable({ groupBy: { field: 'team' } });
    await loaded();

    // Red is two groups: the rows are not regrouped.
    expect(bodyRowTexts()).toEqual([
      'Red',
      '1AliceRed',
      '2BobRed',
      'Blue',
      '3CaraBlue',
      'Red',
      '4DanRed',
    ]);
  });

  it('renders the group with renderGroup, given the run of rows it heads', async () => {
    createServer();
    const renderGroup = vi.fn(
      (value: unknown, rows: Record<string, unknown>[]) =>
        `${String(value)} (${rows.length})`,
    );
    renderTable({ groupBy: { field: 'team', renderGroup } });
    await loaded();

    expect(screen.getAllByTestId('group-row-Red')[0]).toHaveTextContent(
      'Red (2)',
    );
    expect(screen.getByTestId('group-row-Blue')).toHaveTextContent('Blue (1)');
    expect(renderGroup).toHaveBeenCalledWith('Blue', [USERS[2]]);
  });

  it('spans every column and uses the groupRow theme', async () => {
    createServer();
    renderTable({
      groupBy: { field: 'team' },
      themeOverrides: { groupRow: { backgroundColor: 'rgb(1, 2, 3)' } },
    });
    await loaded();

    const cell = within(screen.getByTestId('group-row-Blue')).getByRole('cell');
    expect(cell).toHaveAttribute('colspan', '3');
    expect(cell).toHaveStyle({ backgroundColor: 'rgb(1, 2, 3)' });
  });

  it('renders no group rows without groupBy', async () => {
    createServer();
    renderTable();
    await loaded();

    expect(screen.queryByTestId(/^group-row-/)).not.toBeInTheDocument();
  });
});

describe('BifrostTable selectable', () => {
  it('checks rows into the selection renderToolbar receives', async () => {
    createServer();
    let toolbar: TableToolbarActions | undefined;
    renderTable({
      selectable: true,
      renderToolbar: (actions) => {
        toolbar = actions;
        return <span data-testid="count">{actions.selectedRows.length}</span>;
      },
    });
    await loaded();

    fireEvent.click(screen.getByTestId('select-row-2'));
    fireEvent.click(screen.getByTestId('select-row-4'));

    expect(screen.getByTestId('count')).toHaveTextContent('2');
    expect(toolbar!.selectedRows).toEqual([USERS[1], USERS[3]]);
    expect(screen.getByTestId('select-row-2')).toBeChecked();
    expect(screen.getByTestId('select-row-1')).not.toBeChecked();

    fireEvent.click(screen.getByTestId('select-row-2'));
    expect(toolbar!.selectedRows).toEqual([USERS[3]]);

    act(() => toolbar!.clearSelection());
    expect(screen.getByTestId('count')).toHaveTextContent('0');
  });

  it('select-all checks the page, then clears it', async () => {
    createServer();
    renderTable({ selectable: true });
    await loaded();

    const all = screen.getByTestId('select-all') as HTMLInputElement;
    fireEvent.click(screen.getByTestId('select-row-1'));
    expect(all.indeterminate).toBe(true);
    expect(all).not.toBeChecked();

    fireEvent.click(all);
    expect(all).toBeChecked();
    expect(all.indeterminate).toBe(false);
    expect(screen.getByTestId('selection-count')).toHaveTextContent(
      '4 selected',
    );

    fireEvent.click(all);
    for (const user of USERS) {
      expect(screen.getByTestId(`select-row-${user.id}`)).not.toBeChecked();
    }
  });

  it('a checkbox click does not trigger onRowClick', async () => {
    createServer();
    const onRowClick = vi.fn();
    renderTable({ selectable: true, onRowClick });
    await loaded();

    fireEvent.click(screen.getByTestId('select-row-1'));
    expect(onRowClick).not.toHaveBeenCalled();
  });

  it('puts the checkbox column first, themed selectCell', async () => {
    createServer();
    renderTable({
      selectable: true,
      themeOverrides: { selectCell: { width: '41px' } },
    });
    await loaded();

    const headers = screen.getAllByRole('columnheader');
    expect(headers).toHaveLength(4);
    expect(within(headers[0]).getByTestId('select-all')).toBeInTheDocument();
    expect(headers[0]).toHaveStyle({ width: '41px' });
    expect(screen.getByTestId('select-row-1').closest('td')).toHaveStyle({
      width: '41px',
    });
  });

  it('renders no checkbox column unless selectable', async () => {
    createServer();
    renderTable();
    await loaded();

    expect(screen.queryByTestId('select-all')).not.toBeInTheDocument();
    expect(screen.getAllByRole('columnheader')).toHaveLength(3);
  });
});

describe('BifrostTable rowActionsMenu', () => {
  it('shows the actions in one dropdown per row and runs the chosen one', async () => {
    createServer();
    const edit = vi.fn();
    const remove = vi.fn();
    const onRowClick = vi.fn();
    renderTable({
      onRowClick,
      rowActionsMenu: true,
      rowActions: [
        { label: 'Edit', onClick: edit },
        { label: 'Delete', onClick: remove },
      ],
    });
    await loaded();

    // Closed: no inline buttons, one trigger per row.
    expect(screen.queryByTestId('action-edit')).not.toBeInTheDocument();
    const trigger = screen.getByTestId('row-actions-menu-3');
    expect(trigger).toHaveTextContent('Actions');
    expect(trigger).toHaveAttribute('aria-expanded', 'false');

    fireEvent.click(trigger);
    expect(trigger).toHaveAttribute('aria-expanded', 'true');
    const menu = screen.getByRole('menu');
    expect(
      within(menu)
        .getAllByRole('menuitem')
        .map((i) => i.textContent),
    ).toEqual(['Edit', 'Delete']);

    fireEvent.click(within(menu).getByText('Delete'));
    expect(remove).toHaveBeenCalledWith(USERS[2]);
    expect(edit).not.toHaveBeenCalled();
    expect(onRowClick).not.toHaveBeenCalled();
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
  });

  it('closes on Escape and on a click outside', async () => {
    createServer();
    renderTable({
      rowActionsMenu: { label: 'More' },
      rowActions: [{ label: 'Edit', onClick: vi.fn() }],
    });
    await loaded();

    const trigger = screen.getByTestId('row-actions-menu-1');
    expect(trigger).toHaveTextContent('More');
    fireEvent.click(trigger);
    expect(screen.getByRole('menu')).toBeInTheDocument();
    fireEvent.keyDown(document, { key: 'Escape' });
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();

    fireEvent.click(trigger);
    expect(screen.getByRole('menu')).toBeInTheDocument();
    fireEvent.mouseDown(document.body);
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
  });

  it('themes the panel actionMenu and each item actionMenuItem', async () => {
    createServer();
    renderTable({
      rowActionsMenu: true,
      rowActions: [{ label: 'Edit', onClick: vi.fn() }],
      themeOverrides: {
        actionMenu: { minWidth: '222px' },
        actionMenuItem: { paddingLeft: '17px' },
      },
    });
    await loaded();

    fireEvent.click(screen.getByTestId('row-actions-menu-1'));
    expect(screen.getByRole('menu')).toHaveStyle({ minWidth: '222px' });
    expect(screen.getByRole('menuitem')).toHaveStyle({ paddingLeft: '17px' });
  });
});

describe('BifrostTable row action visible and disabled', () => {
  const actions = (close: () => void, reopen: () => void) => [
    {
      label: 'Close',
      onClick: close,
      disabled: (row: Record<string, unknown>) =>
        row.team === 'Blue' ? 'Blue rows are locked' : false,
    },
    {
      label: 'Reopen',
      onClick: reopen,
      visible: (row: Record<string, unknown>) => row.team === 'Blue',
    },
  ];

  it('hides an action where visible is false and disables it with a reason', async () => {
    createServer(USERS.slice(1, 3));
    const close = vi.fn();
    const reopen = vi.fn();
    renderTable({ rowActions: actions(close, reopen) });
    await waitFor(() => expect(screen.getByText('Bob')).toBeInTheDocument());

    const bob = screen.getByTestId('table-row-2');
    const cara = screen.getByTestId('table-row-3');
    expect(within(bob).queryByTestId('action-reopen')).not.toBeInTheDocument();
    expect(within(cara).getByTestId('action-reopen')).toBeInTheDocument();

    const enabled = within(bob).getByTestId('action-close');
    expect(enabled).not.toHaveAttribute('aria-disabled');
    fireEvent.click(enabled);
    expect(close).toHaveBeenCalledTimes(1);

    const locked = within(cara).getByRole('button', {
      name: /Close/,
      description: 'Blue rows are locked',
    });
    expect(locked).toHaveAttribute('aria-disabled', 'true');
    expect(locked).toHaveAttribute('title', 'Blue rows are locked');
    fireEvent.click(locked);
    expect(close).toHaveBeenCalledTimes(1);
  });

  it('applies both to the rowActionsMenu', async () => {
    createServer(USERS.slice(1, 3));
    const close = vi.fn();
    const reopen = vi.fn();
    renderTable({ rowActionsMenu: true, rowActions: actions(close, reopen) });
    await waitFor(() => expect(screen.getByText('Cara')).toBeInTheDocument());

    fireEvent.click(screen.getByTestId('row-actions-menu-2'));
    expect(
      within(screen.getByTestId('row-actions-list-2'))
        .getAllByRole('menuitem')
        .map((item) => item.textContent),
    ).toEqual(['Close']);
    fireEvent.click(screen.getByTestId('row-actions-menu-2'));

    fireEvent.click(screen.getByTestId('row-actions-menu-3'));
    const menu = screen.getByTestId('row-actions-list-3');
    const locked = within(menu).getByRole('menuitem', {
      name: /Close/,
      description: 'Blue rows are locked',
    });
    expect(locked).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(locked);
    expect(close).not.toHaveBeenCalled();
    // The menu stays open on a disabled choice.
    expect(screen.getByTestId('row-actions-list-3')).toBeInTheDocument();
    fireEvent.click(within(menu).getByRole('menuitem', { name: 'Reopen' }));
    expect(reopen).toHaveBeenCalledTimes(1);
  });
});

describe('BifrostTable defaultExpanded', () => {
  /** Each expanded row's text: the parent's name and its children's ids. */
  const showOrders: BifrostTableProps['renderExpandedRow'] = (row, child) => (
    <span>
      {String(row.name)}:
      {(child.data as { id: number }[] | null)?.map((o) => ` #${o.id}`)}
    </span>
  );

  it("opens every row and reads the whole page's children in one request", async () => {
    const server = createServer(USERS.slice(0, 2), [
      { id: 10, user_id: 1 },
      { id: 20, user_id: 2 },
      { id: 11, user_id: 1 },
    ]);
    renderTable({
      defaultExpanded: true,
      childQuery: {
        table: 'orders',
        fields: ['id'],
        childFilterField: 'user_id',
      },
      renderExpandedRow: showOrders,
    });
    await loaded();

    await waitFor(() =>
      expect(screen.getByTestId('expanded-row-1')).toHaveTextContent(
        'Alice: #10 #11',
      ),
    );
    expect(screen.getByTestId('expanded-row-2')).toHaveTextContent('Bob: #20');
    expect(server.orderReads().map((r) => r.variables?.filter)).toEqual([
      { user_id: { _in: [1, 2] } },
    ]);
    // Capped one row past the limit, so a full answer is detectable.
    expect(server.orderReads()[0].query).toContain('limit: 1001');
    expect(server.orderReads()[0].query).toMatch(/data \{\s+id\s+user_id\s+\}/);
  });

  it("reads each row on its own when the page's batch hits the limit", async () => {
    const server = createServer(USERS.slice(0, 2), [
      { id: 10, user_id: 1 },
      { id: 11, user_id: 1 },
      { id: 20, user_id: 2 },
    ]);
    renderTable({
      defaultExpanded: true,
      childQuery: {
        table: 'orders',
        fields: ['id'],
        childFilterField: 'user_id',
        limit: 2,
      },
      renderExpandedRow: showOrders,
    });
    await loaded();

    await waitFor(() =>
      expect(screen.getByTestId('expanded-row-2')).toHaveTextContent(
        'Bob: #20',
      ),
    );
    expect(screen.getByTestId('expanded-row-1')).toHaveTextContent(
      'Alice: #10 #11',
    );
    expect(server.orderReads().map((r) => r.variables?.filter)).toEqual([
      { user_id: { _in: [1, 2] } },
      { user_id: { _eq: 1 } },
      { user_id: { _eq: 2 } },
    ]);
  });

  it('says so when one row has more children than the limit', async () => {
    createServer(USERS.slice(0, 1), [
      { id: 10, user_id: 1 },
      { id: 11, user_id: 1 },
      { id: 12, user_id: 1 },
    ]);
    renderTable({
      expandable: true,
      childQuery: {
        table: 'orders',
        fields: ['id'],
        childFilterField: 'user_id',
        limit: 2,
      },
    });
    await loaded();

    fireEvent.click(screen.getByTestId('expand-toggle-1'));

    const notice = await screen.findByTestId('child-rows-1-truncated');
    expect(notice).toHaveTextContent('Showing the first 2 related rows');
    expect(
      within(screen.getByTestId('child-rows-1')).getAllByRole('row'),
    ).toHaveLength(3);
  });

  it('leaves a row the user collapsed collapsed when the data refetches', async () => {
    const server = createServer(USERS.slice(0, 2));
    renderTable({
      defaultExpanded: true,
      renderExpandedRow: () => <span>details</span>,
      searchFields: ['name'],
      searchDebounceMs: 0,
    });
    await loaded();
    await waitFor(() =>
      expect(screen.getByTestId('expanded-row-1')).toBeInTheDocument(),
    );

    fireEvent.click(screen.getByTestId('expand-toggle-1'));
    expect(screen.queryByTestId('expanded-row-1')).not.toBeInTheDocument();

    // A new search refetches: the same rows arrive as fresh objects.
    const reads = server.userReads().length;
    fireEvent.change(screen.getByTestId('table-search'), {
      target: { value: 'a' },
    });
    await waitFor(() =>
      expect(server.userReads().length).toBeGreaterThan(reads),
    );
    await waitFor(() =>
      expect(screen.getByTestId('expanded-row-2')).toBeInTheDocument(),
    );
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByTestId('expanded-row-1')).not.toBeInTheDocument();
  });

  it('keeps rows closed without defaultExpanded', async () => {
    createServer(USERS.slice(0, 2));
    renderTable({ expandable: true, renderExpandedRow: () => 'details' });
    await loaded();

    expect(screen.getByTestId('expand-toggle-1')).toBeInTheDocument();
    expect(screen.queryByTestId('expanded-row-1')).not.toBeInTheDocument();
  });
});

describe('BifrostTable childQuery rows', () => {
  const ORDERS = [
    { id: 10, total: 250, user_id: 1 },
    { id: 11, total: 975, user_id: 1 },
  ];

  it('lists the child rows of an expanded row when no renderer is given', async () => {
    createServer(USERS.slice(0, 2), ORDERS);
    renderTable({
      expandable: true,
      childQuery: {
        table: 'orders',
        fields: ['id', 'total'],
        childFilterField: 'user_id',
      },
    });
    await loaded();

    fireEvent.click(screen.getByTestId('expand-toggle-1'));

    const child = await screen.findByTestId('child-rows-1');
    const rows = within(child).getAllByRole('row');
    expect(rows.map((r) => r.textContent)).toEqual([
      'idtotal',
      '10250',
      '11975',
    ]);
  });

  it('passes the child rows to renderExpandedRow', async () => {
    createServer(USERS.slice(0, 2), ORDERS);
    renderTable({
      expandable: true,
      childQuery: {
        table: 'orders',
        fields: ['id', 'total'],
        childFilterField: 'user_id',
      },
      renderExpandedRow: (row, child) => (
        <span>
          {String(row.name)} has{' '}
          {(child.data as { total: number }[] | null)
            ?.map((o) => o.total)
            .join('+')}
        </span>
      ),
    });
    await loaded();

    fireEvent.click(screen.getByTestId('expand-toggle-1'));

    await waitFor(() =>
      expect(screen.getByTestId('expanded-row-1')).toHaveTextContent(
        'Alice has 250+975',
      ),
    );
  });
});

describe('BifrostTable nested fields', () => {
  const PROJECTS = [
    { id: 1, name: 'Alpha', client: { name: 'Acme' }, _can: { update: true } },
    { id: 2, name: 'Beta', client: { name: 'Acme' }, _can: { update: false } },
    { id: 3, name: 'Gamma', client: { name: 'Zed' }, _can: { update: false } },
  ];

  it("selects, shows and groups by a related table's column", async () => {
    const server = createServer(PROJECTS);
    renderTable({
      columns: [
        { field: 'name', header: 'Name', sortable: true },
        { field: 'client.name', header: 'Client', sortable: true },
      ],
      fields: ['id', 'name', 'client.name', '_can.update'],
      groupBy: { field: 'client.name' },
    });
    await waitFor(() => expect(screen.getByText('Alpha')).toBeInTheDocument());

    expect(server.userReads()[0].query).toMatch(
      /data \{\s+id\s+name\s+client \{ name \}\s+_can \{ update \}\s+\}/,
    );
    expect(bodyRowTexts()).toEqual([
      'Acme',
      'AlphaAcme',
      'BetaAcme',
      'Zed',
      'GammaZed',
    ]);
    // The server's sort enum (here: none) has no client__name member, so the
    // nested column offers no sort button.
    const headers = screen.getAllByRole('columnheader');
    expect(within(headers[0]).queryByRole('button')).toBeInTheDocument();
    expect(within(headers[1]).queryByRole('button')).not.toBeInTheDocument();
    expect(
      server.sent.find((b) => b.query.includes('__type('))?.variables,
    ).toEqual({ name: 'usersSortEnum' });
  });

  it('refuses a groupBy field that reads through a to-many relation', async () => {
    // `contacts.name` is a list per row: there is no one value to group by.
    // Grouping by it put every row in a group of its own.
    class Catch extends Component<
      { children: ReactNode },
      { error: Error | null }
    > {
      state = { error: null as Error | null };
      static getDerivedStateFromError(error: Error) {
        return { error };
      }
      render() {
        return this.state.error ? (
          <p data-testid="caught">{this.state.error.message}</p>
        ) : (
          this.props.children
        );
      }
    }
    createServer([
      { id: 1, name: 'Alpha', contacts: [{ name: 'Ann' }] },
      { id: 2, name: 'Beta', contacts: [{ name: 'Ann' }] },
    ]);
    const quiet = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      const queryClient = new QueryClient({
        defaultOptions: { queries: { retry: false, gcTime: 0 } },
      });
      render(
        <QueryClientProvider client={queryClient}>
          <BifrostProvider
            config={{ endpoint: 'http://localhost:5000/graphql' }}
          >
            <Catch>
              <BifrostTable
                table="users"
                columns={[{ field: 'name', header: 'Name' }]}
                fields={['id', 'name', 'contacts.name']}
                groupBy={{ field: 'contacts.name' }}
                urlSync={false}
              />
            </Catch>
          </BifrostProvider>
        </QueryClientProvider>,
      );
      expect(await screen.findByTestId('caught')).toHaveTextContent(
        /groupBy field "contacts\.name" reads through a list/,
      );
      expect(screen.queryByTestId(/^group-row-/)).not.toBeInTheDocument();
    } finally {
      quiet.mockRestore();
    }
  });

  const MEMBERS = [
    'id_asc',
    'id_desc',
    'name_asc',
    'name_desc',
    'client__name_asc',
    'client__name_desc',
  ];

  it("sorts by a to-one link's column through the server's <link>__<column> member", async () => {
    const server = createServer(PROJECTS, [], MEMBERS);
    renderTable({
      columns: [
        { field: 'name', header: 'Name', sortable: true },
        { field: 'client.name', header: 'Client', sortable: true },
      ],
      fields: ['id', 'name', 'client.name'],
    });
    await waitFor(() => expect(screen.getByText('Alpha')).toBeInTheDocument());
    const clientHeader = screen.getAllByRole('columnheader')[1];
    await waitFor(() =>
      expect(within(clientHeader).getByRole('button')).toBeInTheDocument(),
    );

    fireEvent.click(within(clientHeader).getByRole('button'));

    await waitFor(() =>
      expect(server.userReads().at(-1)!.query).toContain(
        'sort: [client__name_asc]',
      ),
    );
  });

  it('offers no sort for a dotted column the sort enum lacks, or a deeper path', async () => {
    createServer(PROJECTS, [], MEMBERS);
    renderTable({
      columns: [
        { field: 'client.name', header: 'Client', sortable: true },
        { field: 'orders.total', header: 'Orders', sortable: true },
        { field: 'client.owner.name', header: 'Owner', sortable: true },
      ],
      fields: ['id', 'client.name'],
    });
    const clientHeader = () => screen.getAllByRole('columnheader')[0];
    await waitFor(() =>
      expect(within(clientHeader()).getByRole('button')).toBeInTheDocument(),
    );

    const headers = screen.getAllByRole('columnheader');
    expect(within(headers[1]).queryByRole('button')).not.toBeInTheDocument();
    expect(within(headers[2]).queryByRole('button')).not.toBeInTheDocument();
  });

  it('holds back a default sort on a dotted column until the server offers it', async () => {
    const without = createServer(PROJECTS, [], ['name_asc', 'name_desc']);
    const { unmount } = renderTable({
      columns: [{ field: 'client.name', header: 'Client', sortable: true }],
      fields: ['id', 'client.name'],
      defaultSort: [{ field: 'client.name', direction: 'desc' }],
    });
    await waitFor(() =>
      expect(screen.getAllByText('Acme').length).toBeGreaterThan(0),
    );
    expect(without.userReads().every((b) => !b.query.includes('sort:'))).toBe(
      true,
    );
    unmount();

    const offered = createServer(PROJECTS, [], MEMBERS);
    renderTable({
      columns: [{ field: 'client.name', header: 'Client', sortable: true }],
      fields: ['id', 'client.name'],
      defaultSort: [{ field: 'client.name', direction: 'desc' }],
    });
    await waitFor(() =>
      expect(offered.userReads().at(-1)!.query).toContain(
        'sort: [client__name_desc]',
      ),
    );
  });

  it('sends a sort-only member from defaultSort, so a group leads with rows that have a related row', async () => {
    // `pins__exists` orders rows that have a pins row the caller can read
    // first; no column shows it. The server applies the order, the table
    // groups the runs it returns.
    const SORTED = [PROJECTS[1], PROJECTS[0], PROJECTS[2]];
    const server = createServer(
      SORTED,
      [],
      [...MEMBERS, 'pins__exists_asc', 'pins__exists_desc'],
    );
    renderTable({
      columns: [
        { field: 'name', header: 'Name', sortable: true },
        { field: 'client.name', header: 'Client', sortable: true },
      ],
      fields: ['id', 'name', 'client.name'],
      groupBy: { field: 'client.name' },
      defaultSort: [
        { field: 'client.name', direction: 'asc' },
        { field: 'pins.exists', direction: 'desc' },
        { field: 'name', direction: 'asc' },
      ],
    });

    await waitFor(() =>
      expect(server.userReads().at(-1)!.query).toContain(
        'sort: [client__name_asc, pins__exists_desc, name_asc]',
      ),
    );
    await waitFor(() =>
      expect(bodyRowTexts()).toEqual([
        'Acme',
        'BetaAcme',
        'AlphaAcme',
        'Zed',
        'GammaZed',
      ]),
    );
  });

  it('holds back a sort-only member the sort enum lacks', async () => {
    const server = createServer(PROJECTS, [], MEMBERS);
    renderTable({
      columns: [{ field: 'name', header: 'Name', sortable: true }],
      fields: ['id', 'name'],
      defaultSort: [
        { field: 'pins.exists', direction: 'desc' },
        { field: 'name', direction: 'asc' },
      ],
    });

    // The enum is read (a dotted defaultSort entry asks for it) and lacks
    // `pins__exists`, so only the own column is sent.
    await waitFor(() =>
      expect(
        server.sent.find((b) => b.query.includes('__type('))?.variables,
      ).toEqual({ name: 'usersSortEnum' }),
    );
    await waitFor(() =>
      expect(server.userReads().at(-1)!.query).toContain('sort: [name_asc]'),
    );
    const sentPins = server.userReads().some((b) => b.query.includes('pins__'));
    expect(sentPins).toBe(false);
  });

  it('hands renderCell the nested value', async () => {
    createServer(PROJECTS.slice(0, 1));
    renderTable({
      columns: [{ field: 'client.name', header: 'Client' }],
      fields: ['id', 'client.name'],
      renderCell: (value, _row, column) => `${column.field}=${String(value)}`,
    });

    await waitFor(() =>
      expect(screen.getByText('client.name=Acme')).toBeInTheDocument(),
    );
  });
});

describe('BifrostTable search', () => {
  it('restores the search box and the query from the URL', async () => {
    window.history.replaceState(null, '', '/?table_search=Bo');
    try {
      const server = createServer();
      renderTable({
        searchFields: ['name'],
        searchDebounceMs: 0,
        urlSync: true,
      });

      expect(screen.getByTestId('table-search')).toHaveValue('Bo');
      await waitFor(() =>
        expect(server.userReads()[0]?.variables?.filter).toEqual({
          name: { _contains: 'Bo' },
        }),
      );
    } finally {
      window.history.replaceState(null, '', '/');
    }
  });

  it('shows a search input that filters own fields on the server', async () => {
    const server = createServer();
    renderTable({ searchFields: ['name'], searchDebounceMs: 0 });
    await loaded();

    const input = screen.getByTestId('table-search');
    expect(input).toHaveAttribute('placeholder', 'Search');
    fireEvent.change(input, { target: { value: 'ali' } });

    await waitFor(() =>
      expect(server.userReads().at(-1)?.variables?.filter).toEqual({
        name: { _contains: 'ali' },
      }),
    );
    expect(input).toHaveValue('ali');
  });

  it('searchVia ORs the own fields with the child keys and reports truncation', async () => {
    const server = createServer(USERS, [
      { user_id: 3 },
      { user_id: 1 },
      { user_id: 3 },
    ]);
    renderTable({
      searchFields: ['name'],
      searchVia: { table: 'orders', fields: ['sku'], key: 'user_id', limit: 2 },
      searchDebounceMs: 0,
      themeOverrides: { searchNotice: { color: 'rgb(9, 8, 7)' } },
    });
    await loaded();

    fireEvent.change(screen.getByTestId('table-search'), {
      target: { value: 'widget' },
    });

    await waitFor(() =>
      expect(server.userReads().at(-1)?.variables?.filter).toEqual({
        or: [{ name: { _contains: 'widget' } }, { id: { _in: [3, 1] } }],
      }),
    );
    const notice = await screen.findByTestId('search-notice');
    expect(notice).toHaveTextContent(/some rows may be missing/);
    expect(notice).toHaveStyle({ color: 'rgb(9, 8, 7)' });
    expect(server.orderReads()[0].query).toContain('limit: 3');
  });

  it('gives renderToolbar the search controls and the truncated flag', async () => {
    createServer(USERS, [{ user_id: 1 }, { user_id: 2 }]);
    let toolbar: TableToolbarActions | undefined;
    renderTable({
      searchVia: { table: 'orders', fields: ['sku'], key: 'user_id', limit: 1 },
      searchDebounceMs: 0,
      renderToolbar: (actions) => {
        toolbar = actions;
        return null;
      },
    });
    await loaded();
    expect(toolbar!.search.truncated).toBe(false);

    act(() => toolbar!.search.setSearch('w'));

    await waitFor(() => expect(toolbar!.search.truncated).toBe(true));
    expect(toolbar!.search.value).toBe('w');
    expect(toolbar!.search.error).toBeNull();
  });

  it('waits searchDebounceMs after the last keystroke before searching', async () => {
    const server = createServer();
    renderTable({ searchFields: ['name'], searchDebounceMs: 1500 });
    await loaded();

    fireEvent.change(screen.getByTestId('table-search'), {
      target: { value: 'ali' },
    });
    // Past the 300 ms default, well before 1500 ms: nothing searched yet.
    await new Promise((resolve) => setTimeout(resolve, 700));
    expect(
      server.userReads().some((read) => read.variables?.filter !== undefined),
    ).toBe(false);

    await waitFor(
      () =>
        expect(server.userReads().at(-1)?.variables?.filter).toEqual({
          name: { _contains: 'ali' },
        }),
      { timeout: 3000 },
    );
  });

  // users: `teams` is a to-one link (team_id), `orders` a to-many one.
  const USER_LINKS = {
    singleJoins: [{ fieldName: 'teams', sourceColumnNames: ['team_id'] }],
    multiJoins: [{ fieldName: 'orders' }],
  };

  it("searches a to-one link's column as the nested relationship filter", async () => {
    const server = createServer(USERS, [], undefined, USER_LINKS);
    renderTable({
      searchFields: ['name', 'team', 'teams.label'],
      searchDebounceMs: 0,
    });
    await loaded();

    fireEvent.change(screen.getByTestId('table-search'), {
      target: { value: 'red' },
    });

    await waitFor(() =>
      expect(server.userReads().at(-1)?.variables?.filter).toEqual({
        or: [
          { name: { _contains: 'red' } },
          { team: { _contains: 'red' } },
          { teams: { label: { _contains: 'red' } } },
        ],
      }),
    );
    expect(
      server.sent.find((b) => b.query.includes('query SearchLinks('))
        ?.variables,
    ).toEqual({ table: 'users' });
    // No read ever carried the dotted name as a flat filter key.
    expect(JSON.stringify(server.userReads())).not.toContain('teams.label');
  });

  it('composes a dotted search field with searchVia', async () => {
    const server = createServer(USERS, [{ user_id: 2 }], undefined, USER_LINKS);
    renderTable({
      searchFields: ['teams.label'],
      searchVia: { table: 'orders', fields: ['sku'], key: 'user_id' },
      searchDebounceMs: 0,
    });
    await loaded();

    fireEvent.change(screen.getByTestId('table-search'), {
      target: { value: 'blue' },
    });

    await waitFor(() =>
      expect(server.userReads().at(-1)?.variables?.filter).toEqual({
        or: [{ teams: { label: { _contains: 'blue' } } }, { id: { _in: [2] } }],
      }),
    );
  });

  it('refuses a search field that reads through a to-many relation', async () => {
    class Catch extends Component<
      { children: ReactNode },
      { error: Error | null }
    > {
      state = { error: null as Error | null };
      static getDerivedStateFromError(error: Error) {
        return { error };
      }
      render() {
        return this.state.error ? (
          <p data-testid="caught">{this.state.error.message}</p>
        ) : (
          this.props.children
        );
      }
    }
    const server = createServer(USERS, [], undefined, USER_LINKS);
    const quiet = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      const queryClient = new QueryClient({
        defaultOptions: { queries: { retry: false, gcTime: 0 } },
      });
      render(
        <QueryClientProvider client={queryClient}>
          <BifrostProvider
            config={{ endpoint: 'http://localhost:5000/graphql' }}
          >
            <Catch>
              <BifrostTable
                table="users"
                columns={COLUMNS}
                searchFields={['name', 'orders.sku']}
                searchDebounceMs={0}
                urlSync={false}
              />
            </Catch>
          </BifrostProvider>
        </QueryClientProvider>,
      );
      expect(await screen.findByTestId('caught')).toHaveTextContent(
        /searchFields entry "orders\.sku" reads through a list \(a to-many relation\)/,
      );
      // The refusal comes before any search: no read carried the path.
      expect(JSON.stringify(server.userReads())).not.toContain('orders');
    } finally {
      quiet.mockRestore();
    }
  });

  it('refuses a search field through two links before any request', async () => {
    class Catch extends Component<
      { children: ReactNode },
      { error: Error | null }
    > {
      state = { error: null as Error | null };
      static getDerivedStateFromError(error: Error) {
        return { error };
      }
      render() {
        return this.state.error ? (
          <p data-testid="caught">{this.state.error.message}</p>
        ) : (
          this.props.children
        );
      }
    }
    const server = createServer(USERS, [], undefined, USER_LINKS);
    const quiet = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      render(
        <QueryClientProvider
          client={
            new QueryClient({
              defaultOptions: { queries: { retry: false, gcTime: 0 } },
            })
          }
        >
          <BifrostProvider
            config={{ endpoint: 'http://localhost:5000/graphql' }}
          >
            <Catch>
              <BifrostTable
                table="users"
                columns={COLUMNS}
                searchFields={['teams.region.name']}
                urlSync={false}
              />
            </Catch>
          </BifrostProvider>
        </QueryClientProvider>,
      );
      expect(await screen.findByTestId('caught')).toHaveTextContent(
        /"teams\.region\.name" goes through more than one relation/,
      );
      expect(server.userReads()).toHaveLength(0);
    } finally {
      quiet.mockRestore();
    }
  });

  it('shows no search input without searchFields or searchVia', async () => {
    createServer();
    renderTable();
    await loaded();
    expect(screen.queryByTestId('table-search')).not.toBeInTheDocument();
  });
});

describe('BifrostTable renderToolbar export-all', () => {
  it('gives the toolbar the query and an exportAll that reads every match', async () => {
    const server = createServer();
    if (!URL.createObjectURL) {
      (URL as unknown as Record<string, unknown>).createObjectURL = () => '';
      (URL as unknown as Record<string, unknown>).revokeObjectURL = () => {};
    }
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:mock');
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {});
    const click = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => {});
    let toolbar: TableToolbarActions | undefined;
    renderTable({
      searchFields: ['name'],
      searchDebounceMs: 0,
      pagination: { pageSize: 2 },
      renderToolbar: (actions) => {
        toolbar = actions;
        return null;
      },
    });
    await loaded();

    act(() => toolbar!.search.setSearch('a'));
    await waitFor(() =>
      expect(toolbar!.query.filter).toEqual({ name: { _contains: 'a' } }),
    );

    let outcome: unknown;
    await act(async () => {
      outcome = await toolbar!.exportAll();
    });

    expect(outcome).toEqual({ rows: 4, truncated: false });
    const read = server.userReads().at(-1)!;
    expect(read.variables?.filter).toEqual({ name: { _contains: 'a' } });
    expect(read.query).toContain('limit: 500, offset: 0');
    expect(click).toHaveBeenCalledTimes(1);
  });
});

describe('BifrostTable visibleColumns', () => {
  const headerNames = () =>
    screen
      .getAllByRole('columnheader')
      .map((header) => header.textContent ?? '');

  /** A page that keeps the shown columns and hands them to the table. */
  function Page({
    initial,
    onChange,
    toolbar,
  }: {
    initial: string[];
    onChange?: (fields: string[]) => void;
    toolbar?: (actions: TableToolbarActions) => void;
  }) {
    const [shown, setShown] = useState(initial);
    return (
      <>
        <button type="button" onClick={() => setShown(['id', 'name', 'team'])}>
          Show all
        </button>
        <BifrostTable
          table="users"
          columns={COLUMNS}
          urlSync={false}
          visibleColumns={shown}
          onVisibleColumnsChange={(fields) => {
            onChange?.(fields);
            setShown(fields);
          }}
          renderToolbar={(actions) => {
            toolbar?.(actions);
            return null;
          }}
        />
      </>
    );
  }

  function renderPage(props: Parameters<typeof Page>[0]) {
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    });
    return render(
      <QueryClientProvider client={queryClient}>
        <BifrostProvider config={{ endpoint: 'http://localhost:5000/graphql' }}>
          <Page {...props} />
        </BifrostProvider>
      </QueryClientProvider>,
    );
  }

  /**
   * Answers a users read with only the fields its `data { ... }` asks for, as
   * the server does. `hold()` keeps the next reads waiting until `release()`.
   */
  function createSelectingServer() {
    const reads: string[] = [];
    let gate: Promise<void> | null = null;
    let open = () => {};
    const respond = (data: unknown) =>
      Promise.resolve({
        ok: true,
        status: 200,
        statusText: 'OK',
        json: () => Promise.resolve({ data }),
      } as Response);
    globalThis.fetch = vi.fn(
      (_input: RequestInfo | URL, init?: RequestInit) => {
        const { query } = JSON.parse(String(init?.body)) as Sent;
        if (query.includes('_dbSchema')) {
          return respond({ _grants: [], _dbSchema: [FULL_ACCESS] });
        }
        if (query.includes('__type(')) return respond({ __type: null });
        reads.push(query);
        const asked =
          /data\s*\{([^}]*)\}/.exec(query)?.[1].trim().split(/\s+/) ?? [];
        const data = USERS.map((row) =>
          Object.fromEntries(
            Object.entries(row).filter(([field]) => asked.includes(field)),
          ),
        );
        const answer = () => respond({ users: { total: data.length, data } });
        return gate ? gate.then(answer) : answer();
      },
    ) as unknown as typeof fetch;
    return {
      reads,
      hold() {
        gate = new Promise((resolve) => {
          open = resolve;
        });
      },
      release() {
        gate = null;
        open();
      },
    };
  }

  /** Captures each CSV download; `last()` reads the latest one's text. */
  function captureDownloads() {
    if (!URL.createObjectURL) {
      (URL as unknown as Record<string, unknown>).createObjectURL = () => '';
      (URL as unknown as Record<string, unknown>).revokeObjectURL = () => {};
    }
    const blobs: Blob[] = [];
    vi.spyOn(URL, 'createObjectURL').mockImplementation((blob) => {
      blobs.push(blob as Blob);
      return 'blob:mock';
    });
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {});
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
    return {
      count: () => blobs.length,
      last: () =>
        new Promise<string[]>((resolve) => {
          const reader = new FileReader();
          reader.onload = () =>
            resolve(
              String(reader.result)
                .replace(/^\uFEFF/, '')
                .split('\n'),
            );
          reader.readAsText(blobs.at(-1)!);
        }),
    };
  }

  it('draws and selects only the named columns, and shows the rest when the list grows', async () => {
    const server = createSelectingServer();
    const downloads = captureDownloads();
    let toolbar: TableToolbarActions | undefined;
    renderPage({
      initial: ['id', 'name'],
      toolbar: (actions) => {
        toolbar = actions;
      },
    });
    await loaded();

    expect(headerNames()).toEqual(['ID', 'Name']);
    expect(screen.queryByText('Red')).not.toBeInTheDocument();
    expect(server.reads.length).toBeGreaterThan(0);
    expect(server.reads.every((query) => !/\bteam\b/.test(query))).toBe(true);
    act(() => toolbar!.export());
    expect(await downloads.last()).toEqual([
      'ID,Name',
      '1,Alice',
      '2,Bob',
      '3,Cara',
      '4,Dan',
    ]);

    // The read with team waits: the rows read without it are not drawn under
    // the new header, and the page CSV has no row with a blank team.
    server.hold();
    fireEvent.click(screen.getByRole('button', { name: 'Show all' }));
    expect(screen.queryByText('Alice')).not.toBeInTheDocument();
    act(() => toolbar!.export());
    const whileLoading = await downloads.last();
    expect(whileLoading.slice(1)).toEqual([]);

    server.release();
    await waitFor(() => expect(screen.getAllByText('Red')).toHaveLength(3));
    expect(headerNames()).toEqual(['ID', 'Name', 'Team']);
    expect(server.reads.at(-1)).toMatch(/\bteam\b/);

    act(() => toolbar!.export());
    expect(await downloads.last()).toEqual([
      'ID,Name,Team',
      '1,Alice,Red',
      '2,Bob,Red',
      '3,Cara,Blue',
      '4,Dan,Red',
    ]);
    await act(async () => {
      await toolbar!.exportAll();
    });
    expect(await downloads.last()).toEqual([
      'ID,Name,Team',
      '1,Alice,Red',
      '2,Bob,Red',
      '3,Cara,Blue',
      '4,Dan,Red',
    ]);
  });

  it('keeps a hidden group column selected, so rows still group by it', async () => {
    const server = createSelectingServer();
    renderTable({
      visibleColumns: ['id', 'name'],
      groupBy: { field: 'team' },
    });
    await loaded();

    expect(headerNames()).toEqual(['ID', 'Name']);
    expect(server.reads.at(-1)).toMatch(/\bteam\b/);
    expect(bodyRowTexts()).toEqual([
      'Red',
      '1Alice',
      '2Bob',
      'Blue',
      '3Cara',
      'Red',
      '4Dan',
    ]);
  });

  it('gives renderToolbar the list, and its setter goes through onVisibleColumnsChange', async () => {
    createServer();
    const onChange = vi.fn();
    let toolbar: TableToolbarActions | undefined;
    renderPage({
      initial: ['id', 'name', 'team'],
      onChange,
      toolbar: (actions) => {
        toolbar = actions;
      },
    });
    await loaded();
    expect(toolbar!.visibleColumns).toEqual(['id', 'name', 'team']);

    // Columns order, whatever order the page names them in.
    act(() => toolbar!.setVisibleColumns(['team', 'name']));

    expect(onChange).toHaveBeenCalledWith(['name', 'team']);
    await waitFor(() => expect(headerNames()).toEqual(['Name', 'Team']));
    expect(toolbar!.visibleColumns).toEqual(['name', 'team']);
  });

  it('draws what the page passes, not what was asked for, until the page passes it', async () => {
    createServer();
    const onVisibleColumnsChange = vi.fn();
    let toolbar: TableToolbarActions | undefined;
    renderTable({
      visibleColumns: ['id', 'name'],
      onVisibleColumnsChange,
      renderToolbar: (actions) => {
        toolbar = actions;
        return null;
      },
    });
    await loaded();

    act(() => toolbar!.setVisibleColumns(['name']));

    expect(onVisibleColumnsChange).toHaveBeenCalledWith(['name']);
    expect(headerNames()).toEqual(['ID', 'Name']);
  });

  it('without the prop, keeps the toolbar setter itself and reports the change', async () => {
    const server = createServer();
    const onVisibleColumnsChange = vi.fn();
    let toolbar: TableToolbarActions | undefined;
    renderTable({
      onVisibleColumnsChange,
      renderToolbar: (actions) => {
        toolbar = actions;
        return null;
      },
    });
    await loaded();
    expect(headerNames()).toEqual(['ID', 'Name', 'Team']);
    expect(onVisibleColumnsChange).not.toHaveBeenCalled();
    const reads = server.userReads().length;

    act(() => toolbar!.setVisibleColumns(['id', 'name']));

    expect(headerNames()).toEqual(['ID', 'Name']);
    await waitFor(() =>
      expect(onVisibleColumnsChange).toHaveBeenCalledWith(['id', 'name']),
    );
    // A column the user hides this way is still selected: no new read.
    expect(server.userReads()).toHaveLength(reads);
  });
});

describe('TableTheme X-8 keys', () => {
  it('every built-in theme defines the new keys', () => {
    for (const name of ['modern', 'classic', 'minimal', 'dense'] as const) {
      const theme = getTheme(name);
      for (const key of [
        'groupRow',
        'selectCell',
        'actionMenu',
        'actionMenuItem',
        'searchInput',
        'searchNotice',
      ] as const) {
        expect(
          Object.keys(theme[key]).length,
          `${name}.${key}`,
        ).toBeGreaterThan(0);
      }
    }
  });
});
