import { Link, usePath } from './hooks/usePath';
import { useSchema } from './hooks/useSchema';
import { Table as SchemaTable } from './types/schema';
import { Loader2, Search, X, ChevronRight, ChevronDown, ChevronLeft, MoreVertical, Download } from 'lucide-react';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { Input } from '@/components/ui/input';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { useTableStats, TableStats } from './hooks/useTableStats';
import { abbreviateNumber } from './lib/format-value';
import { useEditorConfig } from './hooks/useEditorConfig';
import { useTableExport } from './hooks/useTableExport';
import { useToast } from './hooks/useToast';
import type { TableAction } from './lib/table-action';
import { useMemo, useState, useCallback, type KeyboardEvent, type FocusEvent } from 'react';

/** Tables shown per page. Caps the DOM size so the list stays fast with hundreds of tables. */
const TABLE_LIST_PAGE_SIZE = 50;

/**
 * Props for the TableStatsSparkline component.
 * @interface TableStatsSparklineProps
 */
interface TableStatsSparklineProps {
  /** Table statistics to display */
  stats: TableStats;
  /** Maximum row count for bar scaling */
  maxRowCount: number;
}

/** Row-count fill as a percentage (min 2% so any non-zero count stays visible). */
function rowCountPercent(count: number | null, maxCount: number): number {
  if (count === null || maxCount <= 0) return 0;
  return Math.max(2, Math.min(100, Math.round((count / maxCount) * 100)));
}

/**
 * A real, element-based bar — height in `em` (scales with the surrounding font
 * size) and width that flexes to fill the container — so the stat scales up with
 * both font size and panel width instead of being pinned to a fixed block string.
 */
function StatBar({ percent, label }: { percent: number; label: string }) {
  return (
    <span
      className="flex-1 min-w-[1.5em] h-[0.5em] rounded-full bg-muted/70 overflow-hidden"
      role="img"
      aria-label={label}
      title={label}
    >
      <span
        className="block h-full rounded-full bg-emerald-500/70 dark:bg-emerald-400/70"
        style={{ width: `${percent}%` }}
      />
    </span>
  );
}

function FkBadge({ count }: { count: number }) {
  if (count <= 0) return null;
  return (
    <span className="shrink-0 rounded px-1 py-px text-[0.85em] tabular-nums bg-blue-100 text-blue-700 dark:bg-blue-900/60 dark:text-blue-300">
      {count} FK
    </span>
  );
}

function safeDecodePathSegment(segment: string): string {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
}

/** The sidebar stats as one sentence for assistive tech: "8 columns, 252 rows, 2 foreign keys". */
export function statsSentence(columnCount: number, rows: string, fkCount: number): string {
  const parts = [`${columnCount} ${columnCount === 1 ? 'column' : 'columns'}`, rows];
  if (fkCount > 0) parts.push(`${fkCount} ${fkCount === 1 ? 'foreign key' : 'foreign keys'}`);
  return parts.join(', ');
}

/**
 * Renders a compact sparkline visualization for table statistics.
 *
 * @component
 */
function TableStatsSparkline({ stats, maxRowCount }: TableStatsSparklineProps) {
  const percent = rowCountPercent(stats.rowCount, maxRowCount);
  // All sizing is relative: `text-xs` is rem-based (scales with the host root font),
  // the bar height is `em` (scales with this row's font), and widths flex to the
  // container — so the stats grow with both font size and panel width.
  const base = "flex items-center gap-1.5 text-xs leading-none min-w-0";

  if (stats.isLoading) {
    return (
      <div className={`${base} text-muted-foreground`}>
        <span className="tabular-nums shrink-0">{stats.columnCount}c</span>
        <span className="flex-1 min-w-[1.5em] h-[0.5em] rounded-full bg-muted/70 overflow-hidden">
          <span className="block h-full w-1/3 rounded-full bg-muted-foreground/30 animate-pulse" />
        </span>
        <Loader2 className="size-[1em] shrink-0 animate-spin" />
        <FkBadge count={stats.fkCount} />
      </div>
    );
  }

  if (stats.error) {
    return (
      <div className={base}>
        <span className="tabular-nums shrink-0 text-muted-foreground">{stats.columnCount}c</span>
        <span className="flex-1 text-destructive truncate" title={stats.error}>err</span>
        <FkBadge count={stats.fkCount} />
      </div>
    );
  }

  // The glyphs ("8c", a bar, "252", "2 FK") are for the eye; a screen reader
  // gets one sentence instead of "8c 252 rows 252" (the bar's label repeated
  // the count beside it).
  const rows = `${stats.rowCount?.toLocaleString() ?? 'unknown'} rows`;
  return (
    <div className={base}>
      <span className="sr-only">{statsSentence(stats.columnCount, rows, stats.fkCount)}</span>
      <span className="tabular-nums shrink-0 text-muted-foreground" aria-hidden="true" title={`${stats.columnCount} columns`}>{stats.columnCount}c</span>
      <span className="contents" aria-hidden="true">
        <StatBar percent={percent} label={rows} />
      </span>
      <span className="tabular-nums shrink-0 text-right text-muted-foreground" aria-hidden="true" title={rows}>{abbreviateNumber(stats.rowCount)}</span>
      <span className="contents" aria-hidden="true">
        <FkBadge count={stats.fkCount} />
      </span>
    </div>
  );
}

/**
 * Props for the TableNameCell component.
 * @interface TableNameCellProps
 */
interface TableNameCellProps {
  /** Table data from schema */
  table: SchemaTable;
  /** Statistics for this table */
  stats: TableStats;
  /** Maximum row count for bar scaling */
  maxRowCount: number;
  /** Whether to render the stats sparkline row. */
  showStats: boolean;
  /** Whether this table is the one currently open. */
  active: boolean;
  /** Built-in + host-contributed actions rendered in the row's kebab menu. */
  actions?: TableAction[];
  /** The list's single Tab stop is this row's link (roving tabindex). */
  tabStop: boolean;
}

/**
 * Renders a table name link, optionally with the stats sparkline.
 *
 * The name uses rem-based type (scales with the host root font) and truncates
 * with ellipsis; `min-w-0` lets the truncation actually engage inside the flex
 * column instead of forcing the row to overflow.
 *
 * @component
 */
function TableNameCell({ table, stats, maxRowCount, showStats, active, actions, tabStop }: TableNameCellProps) {
  const applicable = (actions ?? []).filter((a) => a.enabled?.(table) ?? true);
  return (
    <div
      data-rove-row
      className={`group/tablerow flex items-stretch border-l-2 ${
        active
          ? 'bg-accent text-accent-foreground border-primary'
          : 'text-foreground border-transparent hover:bg-muted/50'
      }`}
    >
      <Link
        to={`/${table.name}`}
        aria-current={active ? 'page' : undefined}
        tabIndex={tabStop ? 0 : -1}
        data-rove-key={tableRoveKey(table)}
        className={`plain-link flex-1 min-w-0 no-underline py-1.5 px-2 text-sm font-medium ${
          active ? '' : 'hover:text-primary'
        }`}
      >
        <div className="flex flex-col gap-0.5 min-w-0">
          <span className="truncate" title={table.label}>{table.label}</span>
          {showStats && <TableStatsSparkline stats={stats} maxRowCount={maxRowCount} />}
        </div>
      </Link>
      {applicable.length > 0 && (
        // Outside the Link — an anchor may not contain a button. Hidden until
        // hover/focus so the list stays visually calm.
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <button
              type="button"
              aria-label={`Actions for ${table.label}`}
              // Off the Tab order: ArrowRight from the table's link reaches it.
              tabIndex={-1}
              data-rove-actions
              className="shrink-0 inline-flex items-center justify-center min-w-6 px-1 opacity-0 group-hover/tablerow:opacity-100 focus:opacity-100 data-[state=open]:opacity-100 text-muted-foreground hover:text-foreground"
            >
              <MoreVertical className="size-3.5" />
            </button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="start">
            {applicable.map((action) => {
              const Icon = action.icon;
              return (
                <DropdownMenuItem key={action.id} onSelect={() => void action.onSelect(table)}>
                  {Icon && <Icon className="size-3.5" />}
                  {action.label}
                </DropdownMenuItem>
              );
            })}
          </DropdownMenuContent>
        </DropdownMenu>
      )}
    </div>
  );
}

/** Schema name a table belongs to, parsed from its `schema.table` dbName; null when unqualified. */
function tableSchema(table: SchemaTable): string | null {
  const dot = table.dbName.lastIndexOf('.');
  return dot > 0 ? table.dbName.slice(0, dot) : null;
}

/** A rendered row: either a collapsible schema header or a table link. */
type ListRow =
  | { kind: 'group'; schema: string | null; count: number; collapsed: boolean }
  | { kind: 'table'; schema: string | null; table: SchemaTable };

interface SchemaGroupHeaderProps {
  schema: string;
  count: number;
  collapsed: boolean;
  /** Context headers label the current page's leading group but can't be toggled. */
  context?: boolean;
  onToggle?: () => void;
  /** The list's single Tab stop is this header (roving tabindex). */
  tabStop?: boolean;
}

/** Collapsible (or static, when `context`) schema section header. */
function SchemaGroupHeader({ schema, count, collapsed, context, onToggle, tabStop = false }: SchemaGroupHeaderProps) {
  const Chevron = collapsed ? ChevronRight : ChevronDown;
  const inner = (
    <>
      <Chevron className="size-3.5 shrink-0 text-muted-foreground" />
      <span className="truncate font-semibold" title={schema}>{schema}</span>
      <span className="ml-auto shrink-0 tabular-nums text-[0.85em] text-muted-foreground">{count}</span>
    </>
  );
  const base =
    'flex items-center gap-1.5 w-full px-2 py-1 text-xs uppercase tracking-wide text-muted-foreground bg-muted/40 border-y border-border sticky top-0 z-10';
  if (context) {
    return <div className={base} aria-hidden="true">{inner}</div>;
  }
  return (
    <button
      type="button"
      onClick={onToggle}
      aria-expanded={!collapsed}
      tabIndex={tabStop ? 0 : -1}
      data-rove-key={groupRoveKey(schema)}
      className={`${base} hover:bg-muted/70 text-left`}
    >
      {inner}
    </button>
  );
}

/** Roving-tabindex keys: one per table link and per schema header. */
function tableRoveKey(table: SchemaTable): string {
  return `t:${table.name}`;
}
function groupRoveKey(schema: string): string {
  return `g:${schema}`;
}
function rowRoveKey(row: ListRow): string {
  return row.kind === 'table' ? tableRoveKey(row.table) : groupRoveKey(row.schema ?? '(no schema)');
}

/**
 * The list is one Tab stop (a roving tabindex): with every table a link plus
 * an "Actions for X" button, reaching the grid from quick search took 27 Tabs.
 * ArrowUp/ArrowDown/Home/End move between tables and schema headers,
 * ArrowRight goes to the row's actions button and ArrowLeft comes back.
 */
function onListKeyDown(event: KeyboardEvent<HTMLDivElement>) {
  const target = event.target as HTMLElement;
  const items = [...event.currentTarget.querySelectorAll<HTMLElement>('[data-rove-key]')];
  const actions = target.hasAttribute('data-rove-actions');
  const from = actions
    ? target.closest('[data-rove-row]')?.querySelector<HTMLElement>('[data-rove-key]') ?? null
    : target.closest<HTMLElement>('[data-rove-key]');
  const index = from ? items.indexOf(from) : -1;
  let next: HTMLElement | null | undefined = null;
  switch (event.key) {
    case 'ArrowDown': next = items[Math.min(items.length - 1, index + 1)]; break;
    case 'ArrowUp': next = items[Math.max(0, index - 1)]; break;
    case 'Home': next = items[0]; break;
    case 'End': next = items[items.length - 1]; break;
    case 'ArrowRight':
      if (!actions) next = from?.closest('[data-rove-row]')?.querySelector<HTMLElement>('[data-rove-actions]');
      break;
    case 'ArrowLeft':
      if (actions) next = from;
      break;
    default: return;
  }
  if (index < 0 || !next) return;
  event.preventDefault();
  next.focus();
}

/**
 * TableList — searchable, paged, schema-grouped sidebar of database tables.
 *
 * Scales to several hundred tables:
 * - Search filters by label, raw db name, and schema.
 * - Tables group under collapsible schema headers (only when >1 schema exists).
 * - The visible rows (headers + tables) are paged at {@link TABLE_LIST_PAGE_SIZE} so the DOM
 *   stays small regardless of total table count.
 *
 * @component
 */
export function TableList() {
  const { showStats, tableActions } = useEditorConfig();
  const { loading: schemaLoading, error: schemaError, data } = useSchema();
  const exportTable = useTableExport();
  const { toast } = useToast();

  // Built-in Download actions use the SAME extension shape hosts contribute
  // through, so the kebab renders one uniform menu.
  const runDownload = useCallback(async (table: SchemaTable, format: 'csv' | 'json') => {
    try {
      const result = await exportTable(table, format);
      toast(result.truncated
        ? `${table.label} exported (truncated to ${result.rowCount.toLocaleString()} of ${result.total.toLocaleString()} rows)`
        : `${table.label} exported (${result.rowCount.toLocaleString()} rows)`);
    } catch (e: unknown) {
      toast(`Export failed: ${(e as Error).message}`, 'error');
    }
  }, [exportTable, toast]);

  const rowActions = useMemo<TableAction[]>(() => [
    { id: 'download-csv', label: 'Download CSV', icon: Download, onSelect: (t) => runDownload(t, 'csv') },
    { id: 'download-json', label: 'Download JSON', icon: Download, onSelect: (t) => runDownload(t, 'json') },
    ...(tableActions ?? []),
  ], [runDownload, tableActions]);
  // Only fetch per-table row counts when stats are enabled.
  const { stats, isLoading: statsLoading } = useTableStats(showStats);

  const [query, setQuery] = useState('');
  // Keyed by schema, with null for the unqualified-table group: the same key
  // the grouping map uses, so the header toggles the group it labels.
  const [collapsed, setCollapsed] = useState<Set<string | null>>(new Set());
  const [page, setPage] = useState(0);
  // The roving Tab stop: the last list item that had focus.
  const [roveKey, setRoveKey] = useState<string | null>(null);

  const path = usePath();
  const activeName = safeDecodePathSegment(path.split('/')[1] ?? '');

  const maxRowCount = useMemo(() => {
    const counts = Object.values(stats)
      .map((s) => s.rowCount)
      .filter((c): c is number => c !== null);
    return counts.length > 0 ? Math.max(...counts) : 0;
  }, [stats]);

  // Filter by search across label, db name, and schema.
  const searching = query.trim().length > 0;
  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    if (!q) return data;
    return data.filter((t) => {
      const schema = tableSchema(t);
      return (
        t.label.toLowerCase().includes(q) ||
        t.dbName.toLowerCase().includes(q) ||
        (schema?.toLowerCase().includes(q) ?? false)
      );
    });
  }, [data, query]);

  // Group filtered tables by schema (preserving server order within a group).
  const { schemas, grouped, multiSchema } = useMemo(() => {
    const grouped = new Map<string | null, SchemaTable[]>();
    for (const t of filtered) {
      const schema = tableSchema(t);
      const list = grouped.get(schema) ?? [];
      list.push(t);
      grouped.set(schema, list);
    }
    const named = [...grouped.keys()].filter((s): s is string => s !== null).sort((a, b) => a.localeCompare(b));
    // Distinct *named* schemas decide grouping; an unqualified-only db stays flat.
    return { schemas: named, grouped, multiSchema: named.length > 1 };
  }, [filtered]);

  // Flatten into the rendered row sequence (headers + visible tables). Collapsed
  // groups contribute only their header — unless a search is active, which forces
  // every matching group open so results are never hidden.
  const rows = useMemo<ListRow[]>(() => {
    const out: ListRow[] = [];
    if (multiSchema) {
      const order: (string | null)[] = [...schemas, ...(grouped.has(null) ? [null] : [])];
      for (const schema of order) {
        const tables = grouped.get(schema) ?? [];
        const isCollapsed = !searching && collapsed.has(schema);
        out.push({ kind: 'group', schema, count: tables.length, collapsed: isCollapsed });
        if (!isCollapsed) {
          for (const t of tables) out.push({ kind: 'table', schema, table: t });
        }
      }
    } else {
      for (const t of filtered) out.push({ kind: 'table', schema: tableSchema(t), table: t });
    }
    return out;
  }, [multiSchema, schemas, grouped, filtered, collapsed, searching]);

  // Reset to the first page whenever the result set changes shape — adjusted
  // while rendering so a stale page of the new results never paints.
  const [pagedQuery, setPagedQuery] = useState(query);
  if (pagedQuery !== query) {
    setPagedQuery(query);
    setPage(0);
  }

  const totalPages = Math.max(1, Math.ceil(rows.length / TABLE_LIST_PAGE_SIZE));
  const clampedPage = Math.min(page, totalPages - 1);
  const start = clampedPage * TABLE_LIST_PAGE_SIZE;
  const pageRows = rows.slice(start, start + TABLE_LIST_PAGE_SIZE);

  // When a page begins mid-group, label it with a non-toggle context header so
  // the user always knows which schema the leading tables belong to.
  const leadContext =
    multiSchema && pageRows[0]?.kind === 'table' && pageRows[0].schema
      ? pageRows[0].schema
      : null;

  // The Tab stop: the item last focused while it is still on this page, else
  // the open table, else the first item, so Tab always lands somewhere.
  const pageKeys = pageRows.map(rowRoveKey);
  const activeKey = pageRows.find((row) => row.kind === 'table' && row.table.name === activeName);
  const stopKey = roveKey && pageKeys.includes(roveKey)
    ? roveKey
    : activeKey ? rowRoveKey(activeKey) : pageKeys[0] ?? null;
  const onListFocus = (event: FocusEvent<HTMLDivElement>) => {
    const target = event.target as HTMLElement;
    const item = target.hasAttribute('data-rove-actions')
      ? target.closest('[data-rove-row]')?.querySelector<HTMLElement>('[data-rove-key]')
      : target.closest<HTMLElement>('[data-rove-key]');
    const key = item?.dataset.roveKey;
    if (key && key !== roveKey) setRoveKey(key);
  };

  const toggle = (schema: string | null) =>
    setCollapsed((prev) => {
      const next = new Set(prev);
      if (next.has(schema)) next.delete(schema); else next.add(schema);
      return next;
    });

  if (schemaLoading) return (
    <div className="flex items-center justify-center gap-2 p-4">
      <Loader2 className="size-4 animate-spin text-muted-foreground" />
      <span className="text-sm text-muted-foreground">Loading...</span>
    </div>
  );

  if (schemaError) return (
    <Alert variant="destructive" className="m-2">
      <AlertDescription>Error: {schemaError.message}</AlertDescription>
    </Alert>
  );

  if (data.length === 0) return (
    <div className="p-4 text-center text-sm text-muted-foreground">
      <p className="font-medium">No tables found</p>
      <p className="mt-1">The database may be empty or the connection may have failed.</p>
    </div>
  );

  return (
    // @container so cells adapt to the sidebar's own width; min-w-0 lets descendant
    // truncation engage instead of overflowing. Column flex layout pins the search
    // box on top and the pager on the bottom with the list scrolling between them.
    <div className="@container min-w-0 flex flex-col h-full">
      {/* Search */}
      <div className="sticky top-0 z-20 bg-background p-2 border-b border-border">
        <div className="relative">
          <Search className="absolute left-2 top-1/2 -translate-y-1/2 size-4 text-muted-foreground pointer-events-none" />
          <Input
            type="search"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="Search tables..."
            aria-label="Search tables"
            className="pl-8 pr-8 h-8 text-sm"
          />
          {searching && (
            <button
              type="button"
              onClick={() => setQuery('')}
              aria-label="Clear search"
              className="absolute right-1.5 top-1/2 -translate-y-1/2 p-0.5 rounded text-muted-foreground hover:text-foreground hover:bg-muted"
            >
              <X className="size-4" />
            </button>
          )}
        </div>
        {searching && (
          <p className="mt-1 px-0.5 text-xs text-muted-foreground">
            {filtered.length} match{filtered.length !== 1 ? 'es' : ''}
          </p>
        )}
      </div>

      {/* List */}
      <div className="flex-1 overflow-y-auto min-h-0" onKeyDown={onListKeyDown} onFocus={onListFocus}>
        {rows.length === 0 ? (
          <p className="p-4 text-center text-sm text-muted-foreground">No tables match “{query}”.</p>
        ) : (
          <>
            {leadContext && (
              <SchemaGroupHeader schema={leadContext} count={grouped.get(leadContext)?.length ?? 0} collapsed={false} context />
            )}
            {pageRows.map((row) =>
              row.kind === 'group' ? (
                <SchemaGroupHeader
                  key={row.schema === null ? 'g-none' : `g:${row.schema}`}
                  schema={row.schema ?? '(no schema)'}
                  count={row.count}
                  collapsed={row.collapsed}
                  onToggle={() => toggle(row.schema)}
                  tabStop={rowRoveKey(row) === stopKey}
                />
              ) : (
                <TableNameCell
                  key={`t:${row.table.name}`}
                  table={row.table}
                  stats={
                    stats[row.table.name] ?? {
                      columnCount: row.table.columns.length,
                      rowCount: null,
                      fkCount: row.table.singleJoins.length,
                      isLoading: statsLoading,
                      error: null,
                    }
                  }
                  maxRowCount={maxRowCount}
                  showStats={showStats}
                  active={row.table.name === activeName}
                  actions={rowActions}
                  tabStop={rowRoveKey(row) === stopKey}
                />
              )
            )}
          </>
        )}
      </div>

      {/* Pager */}
      {totalPages > 1 && (
        <div className="sticky bottom-0 z-20 bg-background border-t border-border flex items-center justify-between gap-2 px-2 py-1.5">
          <button
            type="button"
            onClick={() => setPage((p) => Math.max(0, p - 1))}
            disabled={clampedPage === 0}
            aria-label="Previous page"
            className="p-1 rounded text-muted-foreground hover:text-foreground hover:bg-muted disabled:opacity-40 disabled:pointer-events-none"
          >
            <ChevronLeft className="size-4" />
          </button>
          <span className="text-xs text-muted-foreground tabular-nums">
            {start + 1}–{Math.min(start + TABLE_LIST_PAGE_SIZE, rows.length)} of {rows.length}
          </span>
          <button
            type="button"
            onClick={() => setPage((p) => Math.min(totalPages - 1, p + 1))}
            disabled={clampedPage >= totalPages - 1}
            aria-label="Next page"
            className="p-1 rounded text-muted-foreground hover:text-foreground hover:bg-muted disabled:opacity-40 disabled:pointer-events-none"
          >
            <ChevronRight className="size-4" />
          </button>
        </div>
      )}
    </div>
  );
}
