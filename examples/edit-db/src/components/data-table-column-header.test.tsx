import { describe, it, expect, vi } from 'vitest';
import { cleanup, render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { DataTableColumnHeader } from './data-table-column-header';
import type { Column, Table } from '@tanstack/react-table';
import type { DataTableFeatures } from '@/lib/table-features';
import type { Column as ColumnSchema } from '@/types/schema';

type Row = Record<string, unknown>;
import { getFilterOperators } from '@/lib/query-builder';

// Mock the UI components
vi.mock('@/components/ui/button', () => ({
  Button: ({ children, ...props }: { children: React.ReactNode }) => (
    <button {...props}>{children}</button>
  ),
}));

vi.mock('@/components/ui/dropdown-menu', () => ({
  DropdownMenu: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  DropdownMenuTrigger: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  DropdownMenuContent: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  DropdownMenuItem: ({ children, onClick }: { children: React.ReactNode; onClick?: () => void }) => (
    <div onClick={onClick} role="menuitem">{children}</div>
  ),
  DropdownMenuLabel: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  DropdownMenuSeparator: () => <hr />,
  DropdownMenuSub: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  DropdownMenuSubTrigger: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  DropdownMenuSubContent: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
}));

vi.mock('@/components/ui/hover-card', () => ({
  HoverCard: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  HoverCardTrigger: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
  HoverCardContent: ({ children }: { children: React.ReactNode }) => (
    <div data-testid="hover-card-content">{children}</div>
  ),
}));

vi.mock('@/components/filters/text-filter', () => ({
  TextFilter: () => <div>TextFilter</div>,
}));

vi.mock('@/components/filters/number-filter', () => ({
  NumberFilter: () => <div>NumberFilter</div>,
}));

vi.mock('@/components/filters/date-filter', () => ({
  DateFilter: () => <div>DateFilter</div>,
}));

vi.mock('@/components/filters/boolean-filter', () => ({
  BooleanFilter: () => <div>BooleanFilter</div>,
}));

vi.mock('@/components/filters/fk-filter', () => ({
  FkFilter: () => <div>FkFilter</div>,
  FkTupleFilter: ({ sourceColumns }: { sourceColumns: string[] }) => <div>FkTupleFilter:{sourceColumns.join(',')}</div>,
}));

function createMockColumn(overrides: Partial<ColumnSchema> = {}): ColumnSchema {
  return {
    dbName: 'test_column',
    graphQlName: 'testColumn',
    name: 'test_column',
    label: 'Test Column',
    paramType: 'String',
    dbType: 'varchar',
    isPrimaryKey: false,
    isIdentity: false,
    isNullable: true,
    isReadOnly: false,
    metadata: {},
    ...overrides,
  };
}

function createMockTanStackColumn(
  columnSchema: ColumnSchema | undefined,
  options: { isSorted?: 'asc' | 'desc' | false; filterValue?: unknown } = {},
): Column<DataTableFeatures, Row, unknown> {
  return {
    id: 'test_column',
    columnDef: {
      meta: columnSchema
        ? {
            column: columnSchema,
            paramType: columnSchema.paramType,
            filterOperators: getFilterOperators(columnSchema.paramType),
          }
        : undefined,
    },
    getCanSort: () => true,
    getIsSorted: () => options.isSorted ?? false,
    getFilterValue: () => options.filterValue,
    getCanHide: () => true,
    toggleSorting: vi.fn(),
    clearSorting: vi.fn(),
    toggleVisibility: vi.fn(),
  } as unknown as Column<DataTableFeatures, Row, unknown>;
}

function createMockTable(): Table<DataTableFeatures, Row> {
  return {
    options: {
      meta: {},
    },
  } as unknown as Table<DataTableFeatures, Row>;
}

describe('DataTableColumnHeader', () => {
  it('renders the column title', () => {
    const columnSchema = createMockColumn();
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="Test Column" />);
    
    // Should find the title in the button
    const buttons = screen.getAllByText('Test Column');
    expect(buttons.length).toBeGreaterThan(0);
  });

  it('shows hover card content when column schema is available', () => {
    const columnSchema = createMockColumn();
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="Test Column" />);
    
    // Hover card content should be rendered when column schema exists
    expect(screen.getByTestId('hover-card-content')).toBeInTheDocument();
  });

  it('does not show hover card when column schema is not available', () => {
    const column = createMockTanStackColumn(undefined);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="Test Column" />);
    
    // Hover card content should not be rendered
    expect(screen.queryByTestId('hover-card-content')).not.toBeInTheDocument();
  });
});

// Each scalar a type mapper can emit must reach its filter control. A type no
// predicate claims renders NO Filter submenu at all — and silently: the header
// still draws and its sort commands still work, so the column just looks like one
// nobody can filter. smallint/tinyint/bigint/decimal/datetimeoffset were all in
// that state.
describe('DataTableColumnHeader filter controls per column type', () => {
  const cases: [string, string][] = [
    ['String', 'TextFilter'],
    ['Int', 'NumberFilter'],
    ['Float', 'NumberFilter'],
    ['Short', 'NumberFilter'],
    ['Byte', 'NumberFilter'],
    ['BigInt', 'NumberFilter'],
    ['Decimal', 'NumberFilter'],
    ['Boolean', 'BooleanFilter'],
    ['DateTime', 'DateFilter'],
    ['DateTimeOffset', 'DateFilter'],
  ];

  it.each(cases)('offers a filter for a %s column', (paramType, expectedFilter) => {
    const column = createMockTanStackColumn(createMockColumn({ paramType }));

    render(<DataTableColumnHeader column={column} table={createMockTable()} title="Test Column" />);

    expect(screen.getByText(expectedFilter)).toBeInTheDocument();
  });

  it.each(cases)('offers a filter for a non-null %s column', (paramType, expectedFilter) => {
    const column = createMockTanStackColumn(createMockColumn({ paramType: `${paramType}!` }));

    render(<DataTableColumnHeader column={column} table={createMockTable()} title="Test Column" />);

    expect(screen.getByText(expectedFilter)).toBeInTheDocument();
  });
});

describe('DataTableColumnHeader composite FK filter', () => {
  function fkColumn(meta: Record<string, unknown>) {
    const schema = createMockColumn({ paramType: 'Int' });
    return {
      ...createMockTanStackColumn(schema),
      columnDef: { meta: { column: schema, paramType: 'Int', filterOperators: getFilterOperators('Int'), joinTable: 'orders', joinLabelColumn: 'title', ...meta } },
    } as unknown as Column<DataTableFeatures, Row, unknown>;
  }

  it('offers the tuple filter on a composite FK anchor instead of a one-column type filter', () => {
    render(<DataTableColumnHeader column={fkColumn({ isCompositeFk: true, fkSourceColumns: ['tenant_id', 'order_id'], fkDestinationColumns: ['tenant_id', 'id'] })} table={createMockTable()} title="Order" />);
    expect(screen.getByText('FkTupleFilter:tenant_id,order_id')).toBeInTheDocument();
    expect(screen.queryByText('NumberFilter')).not.toBeInTheDocument();
    expect(screen.queryByText('FkFilter')).not.toBeInTheDocument();
  });

  it('keeps the type filter on a composite FK member column', () => {
    render(<DataTableColumnHeader column={fkColumn({ isCompositeFk: true, isCompositeFkMember: true })} table={createMockTable()} title="Order part" />);
    expect(screen.getByText('NumberFilter')).toBeInTheDocument();
    expect(screen.queryByText(/FkTupleFilter/)).not.toBeInTheDocument();
  });
});

describe('DataTableColumnHeader sort commands', () => {
  it('sorts ascending, descending, and clears', () => {
    const column = createMockTanStackColumn(createMockColumn(), { isSorted: 'asc' });

    render(<DataTableColumnHeader column={column} table={createMockTable()} title="Test Column" />);

    fireEvent.click(screen.getByText('Asc'));
    expect(column.toggleSorting).toHaveBeenCalledWith(false);

    fireEvent.click(screen.getByText('Desc'));
    expect(column.toggleSorting).toHaveBeenCalledWith(true);

    fireEvent.click(screen.getByText('Clear'));
    expect(column.clearSorting).toHaveBeenCalled();
  });

  // Clear is the only command that would do nothing on an unsorted column, so it
  // is the one that must not be offered there.
  it('offers no Clear command when the column is not sorted', () => {
    const column = createMockTanStackColumn(createMockColumn());

    render(<DataTableColumnHeader column={column} table={createMockTable()} title="Test Column" />);

    expect(screen.getByText('Asc')).toBeInTheDocument();
    expect(screen.queryByText('Clear')).not.toBeInTheDocument();
  });
});

describe('ColumnMetadataTooltip', () => {
  it('displays correct data type for varchar column', () => {
    const columnSchema = createMockColumn({
      dbType: 'varchar',
      paramType: 'String',
      maxLength: 255,
    });
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="Test Column" />);
    
    const hoverContent = screen.getByTestId('hover-card-content');
    expect(hoverContent.textContent).toContain('VARCHAR(255)');
  });

  // R2-16: _dbSchema sends an unset length or bound as null; the card printed
  // "Max Length", "Min" and "Max" rows with nothing beside them for a REAL column.
  it('leaves out a length or bound the schema sends as null, and shows a real one', () => {
    const real = createMockColumn({ dbType: 'REAL', paramType: 'Float', maxLength: null, min: null, max: null, defaultValue: null });
    const { unmount } = render(<DataTableColumnHeader column={createMockTanStackColumn(real)} table={createMockTable()} title="Price" />);
    const terms = () => Array.from(screen.getByTestId('hover-card-content').querySelectorAll('dt')).map((dt) => dt.textContent);
    expect(terms()).toEqual(['Type', 'Nullable']);
    unmount();
    // Control: present values still get their rows, zero included.
    const bounded = createMockColumn({ dbType: 'int', paramType: 'Int', maxLength: 10, min: 0, max: 5 });
    render(<DataTableColumnHeader column={createMockTanStackColumn(bounded)} table={createMockTable()} title="Rating" />);
    expect(terms()).toEqual(['Type', 'Nullable', 'Max Length', 'Min', 'Max']);
  });

  it('displays primary key indicator', () => {
    const columnSchema = createMockColumn({
      isPrimaryKey: true,
      isNullable: false,
    });
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="ID" />);
    
    const hoverContent = screen.getByTestId('hover-card-content');
    expect(hoverContent.textContent).toContain('Primary Key');
    expect(hoverContent.textContent).toContain('Yes');
  });

  it('displays auto increment indicator', () => {
    const columnSchema = createMockColumn({
      isIdentity: true,
    });
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="ID" />);
    
    const hoverContent = screen.getByTestId('hover-card-content');
    expect(hoverContent.textContent).toContain('Auto Increment');
  });

  it('displays nullable status', () => {
    const columnSchema = createMockColumn({
      isNullable: false,
    });
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="Required" />);
    
    const hoverContent = screen.getByTestId('hover-card-content');
    expect(hoverContent.textContent).toContain('Nullable');
    expect(hoverContent.textContent).toContain('No');
  });

  it('displays default value', () => {
    const columnSchema = createMockColumn({
      defaultValue: 'CURRENT_TIMESTAMP',
    });
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="Created At" />);
    
    const hoverContent = screen.getByTestId('hover-card-content');
    expect(hoverContent.textContent).toContain('Default');
    expect(hoverContent.textContent).toContain('CURRENT_TIMESTAMP');
  });

  it('displays foreign key relationship', () => {
    const columnSchema = createMockColumn({
      paramType: 'Int',
      dbType: 'int',
    });
    const column = {
      ...createMockTanStackColumn(columnSchema),
      columnDef: {
        meta: { 
          column: columnSchema, 
          paramType: 'Int',
          joinTable: 'users',
          joinLabelColumn: 'name',
        },
      },
    } as unknown as Column<DataTableFeatures, Row, unknown>;
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="User ID" />);
    
    const hoverContent = screen.getByTestId('hover-card-content');
    expect(hoverContent.textContent).toContain('Foreign Key');
    expect(hoverContent.textContent).toContain('users');
  });

  it('displays numeric constraints', () => {
    const columnSchema = createMockColumn({
      paramType: 'Int',
      dbType: 'int',
      min: 0,
      max: 100,
    });
    const column = createMockTanStackColumn(columnSchema);
    const table = createMockTable();

    render(<DataTableColumnHeader column={column} table={table} title="Score" />);
    
    const hoverContent = screen.getByTestId('hover-card-content');
    expect(hoverContent.textContent).toContain('Min');
    expect(hoverContent.textContent).toContain('0');
    expect(hoverContent.textContent).toContain('Max');
    expect(hoverContent.textContent).toContain('100');
  });
});

// G-20: the header label sorts on a single click; Shift adds a further key.
describe('DataTableColumnHeader single-click and multi-column sort', () => {
  function sortTable(sorting: { id: string; desc: boolean }[]) {
    const setSorting = vi.fn();
    const table = {
      options: { meta: { sorting, onSortingChange: setSorting } },
    } as unknown as Table<DataTableFeatures, Row>;
    return { table, setSorting };
  }
  const sortButton = () => screen.getByTitle(/^Sort by Test Column/);

  it('cycles the column asc, desc, off on a plain click, replacing other keys', () => {
    const column = createMockTanStackColumn(createMockColumn());
    const unsorted = sortTable([{ id: 'other', desc: false }]);
    const { unmount } = render(<DataTableColumnHeader column={column} table={unsorted.table} title="Test Column" />);
    fireEvent.click(sortButton());
    expect(unsorted.setSorting).toHaveBeenCalledWith([{ id: 'test_column', desc: false }]);
    unmount();

    const asc = sortTable([{ id: 'test_column', desc: false }]);
    const second = render(<DataTableColumnHeader column={column} table={asc.table} title="Test Column" />);
    fireEvent.click(sortButton());
    expect(asc.setSorting).toHaveBeenCalledWith([{ id: 'test_column', desc: true }]);
    second.unmount();

    const desc = sortTable([{ id: 'test_column', desc: true }]);
    render(<DataTableColumnHeader column={column} table={desc.table} title="Test Column" />);
    fireEvent.click(sortButton());
    expect(desc.setSorting).toHaveBeenCalledWith([]);
  });

  it('appends the column as the next sort key on Shift+click', () => {
    const column = createMockTanStackColumn(createMockColumn());
    const { table, setSorting } = sortTable([{ id: 'other', desc: true }]);
    render(<DataTableColumnHeader column={column} table={table} title="Test Column" />);
    fireEvent.click(sortButton(), { shiftKey: true });
    expect(setSorting).toHaveBeenCalledWith([{ id: 'other', desc: true }, { id: 'test_column', desc: false }]);
  });

  it('adds the key from the keyboard with Shift+Enter', () => {
    const column = createMockTanStackColumn(createMockColumn());
    const { table, setSorting } = sortTable([{ id: 'other', desc: false }]);
    render(<DataTableColumnHeader column={column} table={table} title="Test Column" />);
    fireEvent.keyDown(sortButton(), { key: 'Enter', shiftKey: true });
    expect(setSorting).toHaveBeenCalledWith([{ id: 'other', desc: false }, { id: 'test_column', desc: false }]);
  });

  it('numbers each key of a multi-column sort, and none of a single sort', () => {
    const column = createMockTanStackColumn(createMockColumn(), { isSorted: 'desc' });
    const multi = sortTable([{ id: 'other', desc: false }, { id: 'test_column', desc: true }]);
    const { unmount } = render(<DataTableColumnHeader column={column} table={multi.table} title="Test Column" />);
    expect(screen.getByTestId('sort-rank')).toHaveTextContent('2');
    expect(sortButton()).toHaveAccessibleName('Test Column');
    expect(sortButton()).toHaveAccessibleDescription('Sort key 2, descending');
    unmount();

    const single = sortTable([{ id: 'test_column', desc: true }]);
    render(<DataTableColumnHeader column={column} table={single.table} title="Test Column" />);
    expect(screen.queryByTestId('sort-rank')).not.toBeInTheDocument();
  });

  it('keeps the column menu on its own named button', () => {
    const column = createMockTanStackColumn(createMockColumn());
    render(<DataTableColumnHeader column={column} table={sortTable([]).table} title="Test Column" />);
    expect(screen.getByRole('button', { name: 'Test Column column actions' })).toBeInTheDocument();
  });

  // axe target-size (serious): the menu button was 20 px wide, flagged once a
  // header filter widened the header next to it.
  it('gives the column menu button a 24 px wide target', () => {
    const column = createMockTanStackColumn(createMockColumn());
    render(<DataTableColumnHeader column={column} table={sortTable([]).table} title="Test Column" />);
    const menu = screen.getByRole('button', { name: 'Test Column column actions' });
    expect(menu).toHaveClass('w-6');
    expect(menu).not.toHaveClass('w-5');
  });

  // R2-17: a filter mark, the arrow and the sort number sat side by side after
  // the label, about 36 px of a 150 px header, so "First Name" read "First…".
  // The label's button holds only the arrow (the number rides on it), and the
  // filter mark replaces the menu button's chevron.
  it('adds no marker beside the label: the rank rides on the arrow and the filter mark is the menu icon', () => {
    const column = createMockTanStackColumn(createMockColumn(), { isSorted: 'asc', filterValue: { op: '_contains', value: 'a' } });
    const sorting = [{ id: 'other', desc: false }, { id: 'test_column', desc: false }];
    render(<DataTableColumnHeader column={column} table={sortTable(sorting).table} title="Test Column" />);
    const label = sortButton();
    expect(label.querySelectorAll('svg')).toHaveLength(1);
    const rank = screen.getByTestId('sort-rank');
    expect(rank).toHaveTextContent('2');
    expect(rank.parentElement!.querySelector('svg')).not.toBeNull();
    expect(rank).toHaveClass('absolute');
    const menu = screen.getByRole('button', { name: 'Test Column column actions' });
    expect(menu).toHaveAttribute('data-filtered', 'true');
    expect(menu).toHaveAccessibleDescription('Filtered');
    // Control: unfiltered, the menu button is the plain chevron.
    cleanup();
    render(<DataTableColumnHeader column={createMockTanStackColumn(createMockColumn())} table={sortTable([]).table} title="Test Column" />);
    expect(screen.getByRole('button', { name: 'Test Column column actions' })).not.toHaveAttribute('data-filtered');
  });
});
