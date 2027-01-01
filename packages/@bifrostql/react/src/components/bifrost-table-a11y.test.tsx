/**
 * WCAG 2.2 AA behaviour of BifrostTable and its parts, asserted through the
 * accessibility tree (roles, names, states) rather than test ids, so a test
 * fails when a screen-reader user would get something different.
 */
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import {
  render,
  screen,
  within,
  fireEvent,
  waitFor,
} from '@testing-library/react';
import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DbSchemaProjection } from '@bifrostql/types';
import { BifrostProvider } from './bifrost-provider';
import {
  BifrostTable,
  TableHeader,
  Pagination,
  ColumnSelector,
  FilterBuilder,
  ExportMenu,
} from './bifrost-table';
import type { BifrostTableProps } from './bifrost-table';
import type { ColumnConfig } from '../hooks/use-bifrost-table';

const ACCESS: DbSchemaProjection = {
  graphQlName: 'users',
  primaryKeys: ['id'],
  allowedActions: ['read', 'create', 'update', 'delete'],
  columns: ['id', 'name', 'email'].map((graphQlName) => ({
    graphQlName,
    readable: true,
    writable: true,
  })),
};

const COLUMNS: ColumnConfig[] = [
  { field: 'name', header: 'Name', sortable: true },
  { field: 'email', header: 'Email' },
];

const USERS = [
  { id: 1, name: 'Alice', email: 'alice@test.com' },
  { id: 2, name: 'Bob', email: 'bob@test.com' },
  { id: 3, name: 'Cara', email: 'cara@test.com' },
];

function serve(
  rows: Record<string, unknown>[] = USERS,
  total = rows.length,
  projection: DbSchemaProjection = ACCESS,
) {
  globalThis.fetch = vi.fn((_input: RequestInfo | URL, init?: RequestInit) => {
    const body = JSON.parse(String(init?.body)) as { query: string };
    const data = body.query.includes('_dbSchema')
      ? { _grants: [], _dbSchema: [projection] }
      : { users: { total, data: rows } };
    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data }),
    } as Response);
  }) as typeof fetch;
}

function Wrapper({ children }: { children: ReactNode }) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  });
  return (
    <QueryClientProvider client={client}>
      <BifrostProvider config={{ endpoint: 'http://localhost/graphql' }}>
        {children}
      </BifrostProvider>
    </QueryClientProvider>
  );
}

function renderTable(props: Partial<BifrostTableProps> = {}) {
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

async function loaded() {
  await waitFor(() => expect(screen.getByText('Alice')).toBeInTheDocument());
}

let originalFetch: typeof fetch;
beforeEach(() => {
  originalFetch = globalThis.fetch;
});
afterEach(() => {
  globalThis.fetch = originalFetch;
  vi.restoreAllMocks();
});

describe('column headers', () => {
  it('names every header and puts aria-sort only on sortable columns', async () => {
    serve();
    renderTable({
      selectable: true,
      expandable: true,
      rowActionsMenu: { label: 'Actions' },
      rowActions: [{ label: 'Edit', onClick: vi.fn() }],
    });
    await loaded();

    const headers = screen.getAllByRole('columnheader');
    // select, expand, name, email, actions
    expect(headers).toHaveLength(5);
    for (const header of headers) expect(header).toHaveAccessibleName();
    const [select, expand, name, email, actions] = headers;
    expect(select).toHaveAccessibleName(/^Select/);
    expect(expand).toHaveAccessibleName('Expand');
    expect(actions).toHaveAccessibleName('Actions');

    expect(name).toHaveAttribute('aria-sort', 'none');
    for (const header of [select, expand, email, actions]) {
      expect(header).not.toHaveAttribute('aria-sort');
    }
  });

  it('sorts through a named button inside the th, whose glyph is hidden', async () => {
    serve();
    renderTable();
    await loaded();

    const name = screen.getByRole('columnheader', { name: 'Name' });
    const button = within(name).getByRole('button', { name: 'Name' });
    fireEvent.click(button);
    expect(name).toHaveAttribute('aria-sort', 'ascending');
    fireEvent.click(button);
    expect(name).toHaveAttribute('aria-sort', 'descending');
    // The arrow is drawn, not announced: the state is the header's aria-sort.
    expect(button.querySelector('[data-sort-direction]')).toHaveAttribute(
      'aria-hidden',
      'true',
    );
  });

  it('names a data column given an empty header by its field', () => {
    render(
      <table>
        <TableHeader columns={[{ field: 'notes', header: '' }]} />
      </table>,
    );
    expect(screen.getByRole('columnheader')).toHaveAccessibleName('notes');
  });

  it('names an empty-header column by its headerLabel, hidden, and draws a nonempty header', () => {
    render(
      <table>
        <TableHeader
          columns={[
            {
              field: 'project_budget_status.percent_used',
              header: '',
              headerLabel: 'Budget used',
            },
            { field: 'grant_count', header: '' },
            { field: 'name', header: 'Name', headerLabel: 'Person' },
          ]}
        />
      </table>,
    );
    const [budget, grants, name] = screen.getAllByRole('columnheader');

    expect(budget).toHaveAccessibleName('Budget used');
    expect(budget).not.toHaveTextContent('project_budget_status');
    // Named but not drawn: the label sits in the visually hidden span.
    const hidden = within(budget).getByText('Budget used');
    expect(hidden).toHaveStyle({ position: 'absolute', overflow: 'hidden' });

    expect(grants).toHaveAccessibleName('grant_count');

    expect(name).toHaveAccessibleName('Name');
    expect(name).toHaveTextContent(/^Name$/);
    expect(within(name).getByText('Name')).not.toHaveStyle({
      position: 'absolute',
    });
  });

  it('names a BifrostTable column by its headerLabel and lists it so in ColumnSelector', async () => {
    serve();
    renderTable({
      columns: [
        { field: 'name', header: 'Name' },
        { field: 'email', header: '', headerLabel: 'Email address' },
      ],
    });
    await loaded();
    expect(
      screen.getByRole('columnheader', { name: 'Email address' }),
    ).toBeInTheDocument();
    expect(
      screen.queryByRole('columnheader', { name: 'email' }),
    ).not.toBeInTheDocument();

    const selector = within(
      render(
        <ColumnSelector
          columns={[
            { field: 'email', header: '', headerLabel: 'Email address' },
          ]}
          visibleFields={new Set(['email'])}
          onToggle={vi.fn()}
        />,
      ).container,
    );
    fireEvent.click(selector.getByRole('button', { name: 'Columns' }));
    expect(
      selector.getByRole('checkbox', { name: 'Email address' }),
    ).toBeChecked();
  });
});

describe('row selection', () => {
  it('names each checkbox by its row and shows the header checkbox mixed', async () => {
    serve();
    renderTable({ selectable: true });
    await loaded();

    const all = screen.getByRole('checkbox', {
      name: 'Select all rows on this page',
    });
    expect(all).not.toBeChecked();
    expect(all).not.toBePartiallyChecked();

    fireEvent.click(screen.getByRole('checkbox', { name: 'Select Alice' }));
    expect(all).toBePartiallyChecked();

    fireEvent.click(screen.getByRole('checkbox', { name: 'Select Bob' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Select Cara' }));
    expect(all).toBeChecked();
    expect(all).not.toBePartiallyChecked();
  });

  it('uses rowLabel and labels to name the controls', async () => {
    serve();
    renderTable({
      selectable: true,
      expandable: true,
      rowLabel: (row) => `user ${(row as { id: number }).id}`,
      labels: { selectRow: (name) => `Choose ${name}` },
    });
    await loaded();

    expect(
      screen.getByRole('checkbox', { name: 'Choose user 2' }),
    ).toBeInTheDocument();
    expect(
      screen.getByRole('button', { name: 'Expand user 2' }),
    ).toBeInTheDocument();
  });

  it('gives each checkbox a 24x24 click target', async () => {
    serve();
    renderTable({ selectable: true });
    await loaded();

    const box = screen.getByRole('checkbox', { name: 'Select Alice' });
    expect(box.closest('label')).toHaveStyle({
      minWidth: '24px',
      minHeight: '24px',
    });
  });
});

describe('expand toggles', () => {
  it('reports aria-expanded and controls the details row it opens', async () => {
    serve();
    renderTable({
      expandable: true,
      renderExpandedRow: (row) => <p>details of {String(row.name)}</p>,
    });
    await loaded();

    const toggle = screen.getByRole('button', { name: 'Expand Alice' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(toggle).not.toHaveAttribute('aria-controls');
    expect(toggle).toHaveStyle({ minWidth: '24px', minHeight: '24px' });

    fireEvent.click(toggle);
    const open = screen.getByRole('button', { name: 'Collapse Alice' });
    expect(open).toHaveAttribute('aria-expanded', 'true');
    const details = document.getElementById(
      open.getAttribute('aria-controls')!,
    );
    expect(details).toHaveTextContent('details of Alice');
  });
});

describe('row actions menu', () => {
  const props = (edit = vi.fn(), remove = vi.fn()) => ({
    rowActionsMenu: true as const,
    rowActions: [
      { label: 'Edit', onClick: edit },
      { label: 'Mark paid', onClick: remove },
    ],
  });

  it('is a menu button named for its row', async () => {
    serve();
    renderTable(props());
    await loaded();

    const trigger = screen.getByRole('button', { name: 'Actions for Alice' });
    expect(trigger).toHaveAttribute('aria-haspopup', 'menu');
    expect(trigger).toHaveAttribute('aria-expanded', 'false');
    expect(trigger).toHaveTextContent('Actions');
    expect(trigger).toHaveStyle({ minHeight: '24px' });
  });

  it('moves focus into the menu, between items, and back on Escape', async () => {
    serve();
    renderTable(props());
    await loaded();

    const trigger = screen.getByRole('button', { name: 'Actions for Alice' });
    fireEvent.click(trigger);
    const menu = screen.getByRole('menu', { name: 'Actions for Alice' });
    expect(trigger).toHaveAttribute('aria-controls', menu.id);
    const [edit, paid] = within(menu).getAllByRole('menuitem');
    expect(edit).toHaveFocus();

    fireEvent.keyDown(edit, { key: 'ArrowDown' });
    expect(paid).toHaveFocus();
    fireEvent.keyDown(paid, { key: 'ArrowDown' });
    expect(edit).toHaveFocus();
    fireEvent.keyDown(edit, { key: 'End' });
    expect(paid).toHaveFocus();
    fireEvent.keyDown(paid, { key: 'Home' });
    expect(edit).toHaveFocus();

    fireEvent.keyDown(edit, { key: 'Escape' });
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
  });

  it('opens on ArrowUp at the last item and returns focus after a choice', async () => {
    serve();
    const remove = vi.fn();
    renderTable(props(vi.fn(), remove));
    await loaded();

    const trigger = screen.getByRole('button', { name: 'Actions for Bob' });
    fireEvent.keyDown(trigger, { key: 'ArrowUp' });
    const paid = screen.getByRole('menuitem', { name: 'Mark paid' });
    expect(paid).toHaveFocus();

    fireEvent.click(paid);
    expect(remove).toHaveBeenCalledWith(USERS[1]);
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
  });

  it('describes a disabled action whose label has a space', async () => {
    serve();
    renderTable({
      rowActions: [
        {
          label: 'Mark paid',
          onClick: vi.fn(),
          disabled: () => 'Already paid',
        },
      ],
    });
    await loaded();

    const [first] = screen.getAllByRole('button', { name: 'Mark paid' });
    expect(first).toHaveAccessibleDescription('Already paid');
    expect(first).toHaveStyle({ minHeight: '24px' });
  });
});

describe('inline cell editor', () => {
  const withMaxLength: DbSchemaProjection = {
    ...ACCESS,
    columns: ACCESS.columns.map((column) =>
      column.graphQlName === 'name' ? { ...column, maxLength: 5 } : column,
    ),
  } as DbSchemaProjection;

  it('opens from the keyboard and returns focus to the cell on Escape', async () => {
    serve();
    renderTable({ editable: true, onRowUpdate: vi.fn() });
    await loaded();

    const cell = screen.getByRole('cell', { name: 'Alice' });
    expect(cell).toHaveAttribute('tabindex', '0');
    expect(cell).toHaveAccessibleDescription('Press Enter to edit');

    cell.focus();
    fireEvent.keyDown(cell, { key: 'Enter' });
    const input = screen.getByRole('textbox', { name: 'Name' });
    expect(input).toHaveFocus();

    fireEvent.keyDown(input, { key: 'Escape' });
    expect(screen.queryByRole('textbox', { name: 'Name' })).toBeNull();
    expect(screen.getByRole('cell', { name: 'Alice' })).toHaveFocus();
  });

  it('marks an invalid value and describes the editor by the error', async () => {
    serve(USERS, USERS.length, withMaxLength);
    renderTable({ editable: true, onRowUpdate: vi.fn() });
    await loaded();

    fireEvent.doubleClick(screen.getByText('Alice'));
    const input = screen.getByRole('textbox', { name: 'Name' });
    expect(input).not.toHaveAttribute('aria-invalid');
    fireEvent.change(input, { target: { value: 'Alexandria' } });
    fireEvent.keyDown(input, { key: 'Enter' });

    const error = await screen.findByRole('alert');
    expect(error).toHaveTextContent('name must be at most 5 characters.');
    const editor = screen.getByRole('textbox', { name: 'Name' });
    expect(editor).toHaveAttribute('aria-invalid', 'true');
    expect(editor).toHaveAccessibleDescription(
      'name must be at most 5 characters.',
    );
  });

  it('returns focus to the cell after Enter commits', async () => {
    serve();
    const onRowUpdate = vi.fn().mockResolvedValue(undefined);
    renderTable({ editable: true, onRowUpdate });
    await loaded();

    fireEvent.doubleClick(screen.getByText('Alice'));
    const input = screen.getByRole('textbox', { name: 'Name' });
    fireEvent.change(input, { target: { value: 'Alicia' } });
    fireEvent.keyDown(input, { key: 'Enter' });

    await waitFor(() =>
      expect(screen.queryByRole('textbox', { name: 'Name' })).toBeNull(),
    );
    const cell = document.activeElement as HTMLElement;
    expect(cell.tagName).toBe('TD');
    expect(cell).toHaveAttribute('tabindex', '0');
  });
});

describe('reflow and naming', () => {
  it('scrolls the table inside a focusable region named by its caption', async () => {
    serve();
    renderTable({ tableLabel: 'Team members' });
    await loaded();

    const table = screen.getByRole('table', { name: 'Team members' });
    const region = screen.getByRole('region', { name: 'Team members' });
    expect(region).toContainElement(table);
    expect(region).toHaveAttribute('tabindex', '0');
    expect(region).toHaveStyle({ overflowX: 'auto' });
  });

  it('defaults the name to the table name', async () => {
    serve();
    renderTable();
    await loaded();

    expect(
      screen.getByRole('region', { name: 'users data table' }),
    ).toBeInTheDocument();
  });
});

describe('status region', () => {
  it('announces loading, then the rows shown', async () => {
    serve(USERS, 40);
    renderTable();

    const status = screen.getByTestId('table-status');
    expect(status).toHaveAttribute('role', 'status');
    expect(status).toHaveAttribute('aria-live', 'polite');
    expect(status).toHaveTextContent('Loading rows');
    expect(screen.getByRole('table')).toHaveAttribute('aria-busy', 'true');

    await loaded();
    expect(status).toHaveTextContent('Showing 3 rows of 40, page 1');
    expect(screen.getByRole('table')).not.toHaveAttribute('aria-busy');
  });

  it('announces an empty result', async () => {
    serve([]);
    renderTable();
    await waitFor(() =>
      expect(screen.getByTestId('table-status')).toHaveTextContent(
        'No rows to show',
      ),
    );
  });
});

describe('pagination', () => {
  it('is a named navigation landmark with the current page marked', async () => {
    serve(USERS, 6);
    renderTable({ pagination: { pageSize: 3 } });
    await loaded();

    const nav = screen.getByRole('navigation', {
      name: 'users data table, Pagination',
    });
    expect(within(nav).getByText('Page 1')).toHaveAttribute(
      'aria-current',
      'page',
    );
    const prev = within(nav).getByRole('button', { name: 'Previous page' });
    const next = within(nav).getByRole('button', { name: 'Next page' });
    expect(prev).toBeDisabled();
    expect(next).toBeEnabled();
    expect(prev).toHaveStyle({ minWidth: '24px', minHeight: '24px' });
  });

  it('moves focus to Previous when Next disables itself', () => {
    const { rerender } = render(
      <Pagination
        page={0}
        pageSize={3}
        dataLength={3}
        onPrevious={vi.fn()}
        onNext={vi.fn()}
      />,
    );
    const next = screen.getByRole('button', { name: 'Next page' });
    next.focus();
    fireEvent.click(next);
    rerender(
      <Pagination
        page={1}
        pageSize={3}
        dataLength={1}
        onPrevious={vi.fn()}
        onNext={vi.fn()}
      />,
    );
    expect(screen.getByRole('button', { name: 'Next page' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Previous page' })).toHaveFocus();
  });
});

describe('row click from the keyboard', () => {
  it('runs onRowClick on Enter on the focused row', async () => {
    serve();
    const onRowClick = vi.fn();
    renderTable({ onRowClick });
    await loaded();

    const row = screen.getByTestId('table-row-2');
    expect(row).toHaveAttribute('tabindex', '0');
    fireEvent.keyDown(row, { key: 'Enter' });
    expect(onRowClick).toHaveBeenCalledWith(USERS[1]);
  });
});

describe('FilterBuilder', () => {
  it('groups and labels its controls', () => {
    render(
      <FilterBuilder
        columns={[{ field: 'name', header: 'Name', filterable: true }]}
        onApply={vi.fn()}
      />,
    );
    const group = screen.getByRole('group', { name: 'Filter' });
    const field = within(group).getByRole('combobox', {
      name: 'Filter column',
    });
    const value = within(group).getByRole('textbox', { name: 'Filter value' });
    expect(value.style.outline).toBe('');
    for (const control of [
      field,
      value,
      within(group).getByRole('button', { name: 'Apply' }),
    ]) {
      expect(control).toHaveStyle({ minHeight: '24px' });
    }
  });

  it('takes translated labels', () => {
    render(
      <FilterBuilder
        columns={[{ field: 'name', header: 'Name', filterable: true }]}
        onApply={vi.fn()}
        labels={{ group: 'Filtre', value: 'Valeur', apply: 'Appliquer' }}
      />,
    );
    const group = screen.getByRole('group', { name: 'Filtre' });
    expect(
      within(group).getByRole('textbox', { name: 'Valeur' }),
    ).toBeVisible();
    expect(
      within(group).getByRole('button', { name: 'Appliquer' }),
    ).toBeVisible();
  });
});

describe('toolbar disclosures', () => {
  it('ColumnSelector reports expanded state and Escape returns focus', () => {
    render(
      <ColumnSelector
        columns={COLUMNS}
        visibleFields={new Set(['name'])}
        onToggle={vi.fn()}
      />,
    );
    const toggle = screen.getByRole('button', { name: 'Columns' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    const panel = screen.getByRole('group', { name: 'Columns' });
    expect(toggle).toHaveAttribute('aria-controls', panel.id);

    const box = within(panel).getByRole('checkbox', { name: 'Email' });
    box.focus();
    fireEvent.keyDown(box, { key: 'Escape' });
    expect(screen.queryByRole('group', { name: 'Columns' })).toBeNull();
    expect(toggle).toHaveFocus();
  });

  it('ExportMenu reports expanded state and closes on Escape', () => {
    render(<ExportMenu data={[]} columns={COLUMNS} queryName="users" />);
    const toggle = screen.getByRole('button', { name: 'Export' });
    fireEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    const csv = screen.getByRole('button', { name: 'CSV' });
    csv.focus();
    fireEvent.keyDown(csv, { key: 'Escape' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(toggle).toHaveFocus();
  });
});
