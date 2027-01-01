import { useEffect, useState, type ReactNode } from 'react';
import { exportAllRows, DEFAULT_ROW_CAP, useRovingToolbar, type ExportResult, type GraphQLFetcher } from '@standardbeagle/edit-db';
import { formatCellForDisplay, formatNumberForDisplay, labelSortTokens, readSortMembers, sortEnumTypeName, SORT_MEMBERS_QUERY, type SortMembersAnswer } from '@bifrostql/react';
import { saveTextFile } from '../lib/save-file';
import { parseReportDefinition, reportTotalKey, reportTotalLabel, type ReportDefinition, type ReportTotal } from './report-definition';
import { binaryCellText, foreignLinkFields, foreignLinkSelections, isBinaryColumn, paneCellText, paneCellValue, paneColumnLabel, type PaneForeignLabel, type PaneTable } from '../lib/pane-schema';
import { groupKeyId, groupKeyLabel } from '../lib/group-key';

export interface ReportData {
  rows: Record<string, unknown>[];
  /** True when the row cap stopped the detail fetch before `total`. */
  truncated: boolean;
  /** One server aggregate map per group band, keyed by that band's columns. */
  bandTotals: Map<string, Record<string, unknown>>[];
  /** Compatibility alias for the deepest band's aggregate map. */
  groupTotals: Map<string, Record<string, unknown>>;
  grandTotals: Record<string, unknown>;
}

type PageFields = ReportDefinition['pageHeader'];

/** The run time as a reader writes it ("Dec 7, 2026, 11:05 PM"); the machine form stays in dateTime. */
export function formatReportTimestamp(now: Date): string {
  return new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(now);
}

/**
 * The page fields of a report header or footer. On screen the report is one
 * page, so it says "Page 1 of 1". In print that span is hidden and the page
 * box prints the real numbers: `counter(pages)` resolves only inside an @page
 * margin box, so the old in-flow `::after` printed "Page 0 of 0" on every page
 * (app.css, `@page bifrost-report-*`; the section opts in through
 * {@link reportPageClass}).
 */
export function ReportPageFields({ fields, now, heading = false }: { fields?: PageFields; now: Date; heading?: boolean }) {
  if (!fields) return null;
  const title = fields.title && (heading ? <h2>{fields.title}</h2> : <span className="bifrost-report__title">{fields.title}</span>);
  return <div className="bifrost-report__page-fields">
    {title}
    {fields.timestamp && <time dateTime={now.toISOString()}>{formatReportTimestamp(now)}</time>}
    {fields.pageNumber && <span className="bifrost-report__page-number">Page 1 of 1</span>}
  </div>;
}

/**
 * The class that puts a printed report on the named page carrying its page
 * numbers: top-right for a header page number, bottom-right for a footer one.
 */
export function reportPageClass(definition: Pick<ReportDefinition, 'pageHeader' | 'pageFooter'>): string | undefined {
  const top = definition.pageHeader?.pageNumber === true;
  const bottom = definition.pageFooter?.pageNumber === true;
  if (top && bottom) return 'bifrost-report--numbered-both';
  if (top) return 'bifrost-report--numbered-top';
  if (bottom) return 'bifrost-report--numbered-bottom';
  return undefined;
}

/**
 * A group heading's value: a NULL or empty group says so instead of printing
 * a bare "country:". Through lib/group-key, as in the Charts and Pivot panes:
 * NULL reads "(null)", the empty string "(empty)", and a text that reads like
 * either (or "NULL", "(blank)") is quoted, so it never passes for them. A
 * foreign key reads as its linked row.
 */
export function reportGroupValue(value: unknown, row?: Record<string, unknown>, column?: string, foreign?: Readonly<Record<string, PaneForeignLabel>>): string {
  if (row && column && foreign?.[column]) {
    const text = paneCellText(row, column, foreign);
    if (text !== '') return text;
  }
  return groupKeyLabel(value, formatCellForDisplay);
}

/** A band's identity: its values by lib/group-key's id, so a NULL group and an empty-text group keep their own subtotals. */
export function reportBandKey(row: Record<string, unknown>, columns: readonly string[]): string {
  return JSON.stringify(columns.map((column) => groupKeyId(row[column])));
}

/** A report cell's text: a binary column reads as its size, any other as the grid shows it. */
export function reportCellText(row: Record<string, unknown>, column: string, table?: Pick<PaneTable, 'columns' | 'foreignLabels'>): string {
  const field = table?.columns.find((candidate) => candidate.graphQlName === column);
  return isBinaryColumn(field) ? binaryCellText(row[column]) : paneCellText(row, column, table?.foreignLabels);
}

const opField = (total: ReportTotal) => `_${total.op}`;
const aggregateSelection = (totals: readonly ReportTotal[]) => [...new Set(totals.map((total) => total.op === 'count' ? '_count' : `${opField(total)} { ${total.column} }`))].join(' ');
const aggregateValue = (row: Record<string, unknown>, total: ReportTotal) => total.op === 'count' ? row._count : (row[opField(total)] as Record<string, unknown> | undefined)?.[total.column!];
const sourceOf = (definition: ReportDefinition) => definition.source;

function filterArgs(definition: ReportDefinition): { params: string; args: string; variables: Record<string, unknown> } {
  const source = sourceOf(definition);
  return source.filter ? { params: `$filter: ${source.filterType}`, args: 'filter: $filter, ', variables: { filter: source.filter } } : { params: '', args: '', variables: {} };
}

/** The detail-field list pageQuery selects, in order (columns + band keys). */
function detailFields(definition: ReportDefinition): string[] {
  const bands = definition.groupBands ?? [];
  // Band keys must be both selected and ordered. Without this, page order can
  // interleave one group around another and make a streamed table repeat bands.
  return [...new Set([...definition.columns.map((column) => column.column), ...bands.map((band) => band.column)])];
}

/**
 * The linked-row labels the report prints for its foreign-key fields: one
 * `field { labelColumn }` selection per shown or grouped key column that has
 * one (pane-schema's foreignLinkSelections, shared with the dashboard's table tile).
 */
function foreignSelections(definition: ReportDefinition, foreign: Readonly<Record<string, PaneForeignLabel>>): PaneForeignLabel[] {
  return foreignLinkSelections(detailFields(definition), foreign);
}

/**
 * How the detail rows are ordered: by each band in turn. A band on a foreign
 * key prints its linked row's label, so it sorts by that label and then by the
 * key (react's `labelSortTokens`), which keeps one key's rows together; it
 * used to sort by the key, so the band headers read out of order. Without the
 * server's label member (`members` null) a band sorts by its key.
 */
export function reportBandSort(definition: ReportDefinition, foreign: Readonly<Record<string, PaneForeignLabel>> = {}, members: ReadonlySet<string> | null = null): string[] {
  const seen = new Set<string>();
  return (definition.groupBands ?? []).flatMap((band) => {
    const direction = band.sortDir ?? 'asc';
    const link = foreign[band.column];
    return link
      ? labelSortTokens({ link: link.field, labelColumn: link.labelColumn, keyColumns: [band.column] }, direction, members)
      : [`${band.column}_${direction}`];
  }).filter((token) => {
    const stem = token.replace(/_(asc|desc)$/, '');
    if (seen.has(stem)) return false;
    seen.add(stem);
    return true;
  });
}

/**
 * The source table's sort-enum members, read only when a band sorts by a
 * foreign key's label. Null when none does, or when the server will not say
 * (introspection off): those bands then sort by their key.
 */
async function bandSortMembers(fetcher: GraphQLFetcher, definition: ReportDefinition, options: RunReportOptions): Promise<ReadonlySet<string> | null> {
  const foreign = options.foreignLabels ?? {};
  const name = sortEnumTypeName(sourceOf(definition).table);
  if (!name || !(definition.groupBands ?? []).some((band) => foreign[band.column])) return null;
  try {
    return readSortMembers(await fetcher.query<SortMembersAnswer>(SORT_MEMBERS_QUERY, { name }, { signal: options.signal }));
  } catch (reason) {
    if (options.signal?.aborted) throw reason;
    return null;
  }
}

function pageQuery(definition: ReportDefinition, links: readonly PaneForeignLabel[] = [], sortTokens: readonly string[] = reportBandSort(definition)): string {
  const source = sourceOf(definition);
  const filter = filterArgs(definition);
  const fields = [...detailFields(definition), ...foreignLinkFields(links)];
  const sort = sortTokens.length ? `sort: [${sortTokens.join(', ')}], ` : '';
  return `query ReportPage($offset: Int!, $limit: Int!${filter.params ? `, ${filter.params}` : ''}) { ${source.table}(${filter.args}${sort}offset: $offset, limit: $limit) { total data { ${fields.join(' ')} } } }`;
}

/**
 * How a report names and shows its columns: the table's column labels
 * ("Customer Id", not `customer_id`) and, for a foreign key, the linked row's
 * label instead of its id (R2-12). Without one a report falls back to
 * humanized names and raw values.
 */
export interface ReportPresentation {
  table?: Pick<PaneTable, 'columns' | 'foreignLabels'>;
}

/**
 * The totals document, or null when the report has no bands and no grand
 * totals (nothing to aggregate). Empty argument lists and empty selection sets
 * are GraphQL syntax errors, so each part is emitted only when it has content.
 * `groupLimit` is sent on every band: `<table>Aggregate` is row-windowed like a
 * table field, and without it the server returns only the first 100 groups.
 */
function aggregateQuery(definition: ReportDefinition, groupLimit: number): string | null {
  const source = sourceOf(definition);
  const filter = filterArgs(definition);
  const filterArg = filter.args.replace(/, $/, '');
  const bands = definition.groupBands ?? [];
  const aggregates = bands.map((band, index) => {
    const groupColumns = bands.slice(0, index + 1).map((item) => item.column);
    const args = [`limit: ${groupLimit}`, filterArg, `groupBy: [${groupColumns.join(', ')}]`].filter(Boolean).join(', ');
    return `band${index}: ${source.table}Aggregate(${args}) { ${[...groupColumns, aggregateSelection(band.totals ?? [])].filter(Boolean).join(' ')} }`;
  });
  const grandSelection = aggregateSelection(definition.grandTotals ?? []);
  if (grandSelection) aggregates.push(`grand: ${source.table}Aggregate${filterArg ? `(${filterArg})` : ''} { ${grandSelection} }`);
  if (aggregates.length === 0) return null;
  const variables = filter.params ? `(${filter.params})` : '';
  return `query ReportTotals${variables} { ${aggregates.join(' ')} }`;
}

export interface RunReportOptions {
  /** Abort mid-run; the promise rejects and no further page is requested. */
  signal?: AbortSignal;
  /** Hard stop after this many detail rows; the result is marked truncated. */
  rowCap?: number;
  /** Foreign-key columns whose linked row's label the rows also carry (under the join field). */
  foreignLabels?: Readonly<Record<string, PaneForeignLabel>>;
  /** A column's header text when the definition names none (the table's column label). */
  columnLabel?: (column: string) => string;
}

/**
 * Drain the detail rows through the shared exporter so the report gets the
 * same row cap, abort handling, and lying-total guard as every other paged
 * surface. The exporter serializes; NDJSON lines parse straight back to row
 * objects keyed by field name.
 */
async function fetchRows(
  fetcher: GraphQLFetcher,
  definition: ReportDefinition,
  pageSize: number,
  options: RunReportOptions,
): Promise<{ rows: Record<string, unknown>[]; truncated: boolean }> {
  const source = sourceOf(definition);
  const filter = filterArgs(definition);
  const links = foreignSelections(definition, options.foreignLabels ?? {});
  const fields = [...detailFields(definition), ...links.map((link) => link.field)];
  const sortTokens = reportBandSort(definition, options.foreignLabels, await bandSortMembers(fetcher, definition, options));
  const result = await exportAllRows({
    headers: fields,
    format: 'json',
    json: { mode: 'lines' },
    pageSize,
    rowCap: options.rowCap ?? DEFAULT_ROW_CAP,
    signal: options.signal,
    fetchPage: async (offset, limit) => {
      // The signal reaches the transport too, so an unmount cancels the page
      // already in flight and not only the next one.
      const response = await fetcher.query<Record<string, { total: number; data: Record<string, unknown>[] }>>(pageQuery(definition, links, sortTokens), { offset, limit, ...filter.variables }, { signal: options.signal });
      const page = response[source.table];
      return { total: page?.total ?? 0, rows: (page?.data ?? []).map((row) => fields.map((field) => row[field])) };
    },
  });
  const rows = result.content
    ? result.content.split('\n').map((line) => JSON.parse(line) as Record<string, unknown>)
    : [];
  return { rows, truncated: result.truncated };
}

/** The definition a query can be built from. A saved query is read by the pane first: running one unread would show unfiltered rows. */
function runnableDefinition(input: ReportDefinition): ReportDefinition {
  const definition = parseReportDefinition(input);
  if (!definition) throw new Error('Invalid report definition.');
  if (definition.source.kind === 'saved-query') throw new Error("The report's saved query has not been read.");
  return definition;
}

/** Fetch detail pages and totals independently. Totals are never calculated from detail rows. */
export async function runReport(fetcher: GraphQLFetcher, definitionInput: ReportDefinition, pageSize = definitionInput.pageSize ?? 500, options: RunReportOptions = {}): Promise<ReportData> {
  const definition = runnableDefinition(definitionInput);
  const filter = filterArgs(definition);
  // A band can hold at most as many groups as the detail rows it prints, so the
  // group window matches the row cap (the server still clamps it to its own
  // max-query-rows ceiling; a group past that renders "subtotal unavailable").
  const totalsQuery = aggregateQuery(definition, (options.rowCap ?? DEFAULT_ROW_CAP) + 1);
  const aggregate = totalsQuery
    ? await fetcher.query<Record<string, Record<string, unknown>[]>>(totalsQuery, filter.variables, { signal: options.signal })
    : {};
  const bands = definition.groupBands ?? [];
  const bandTotals = bands.map((band, index) => {
    const columns = bands.slice(0, index + 1).map((item) => item.column);
    const totals = new Map<string, Record<string, unknown>>();
    for (const row of aggregate[`band${index}`] ?? []) {
      const values: Record<string, unknown> = {};
      for (const total of band.totals ?? []) values[reportTotalKey(total)] = aggregateValue(row, total);
      totals.set(reportBandKey(row, columns), values);
    }
    return totals;
  });
  const groupTotals = bandTotals[bandTotals.length - 1] ?? new Map<string, Record<string, unknown>>();
  const grandTotals: Record<string, unknown> = {};
  for (const total of definition.grandTotals ?? []) grandTotals[reportTotalKey(total)] = aggregateValue(aggregate.grand?.[0] ?? {}, total);
  const detail = await fetchRows(fetcher, definition, pageSize, options);
  return { rows: detail.rows, truncated: detail.truncated, bandTotals, groupTotals, grandTotals };
}

async function exportReportCsv(fetcher: GraphQLFetcher, definitionInput: ReportDefinition, pageSize: number, options: RunReportOptions = {}): Promise<ExportResult> {
  const definition = runnableDefinition(definitionInput);
  const source = sourceOf(definition);
  const filter = filterArgs(definition);
  // The same row order as the run on screen.
  const sortTokens = reportBandSort(definition, options.foreignLabels, await bandSortMembers(fetcher, definition, options));
  return exportAllRows({
    headers: definition.columns.map((column) => column.label ?? options.columnLabel?.(column.column) ?? column.column), format: 'csv', pageSize, csv: { bom: true },
    rowCap: options.rowCap, signal: options.signal,
    fetchPage: async (offset, limit) => {
      // The CSV names a linked row as the screen does (its label), not by its key.
      const response = await fetcher.query<Record<string, { total: number; data: Record<string, unknown>[] }>>(pageQuery(definition, foreignSelections(definition, options.foreignLabels ?? {}), sortTokens), { offset, limit, ...filter.variables }, { signal: options.signal });
      const page = response[source.table];
      return { total: page.total, rows: page.data.map((row) => definition.columns.map((column) => paneCellValue(row, column.column, options.foreignLabels))) };
    },
  });
}

/** Full-result CSV export; the shared exporter owns paging and RFC4180 escaping. */
export async function buildReportCsv(fetcher: GraphQLFetcher, definitionInput: ReportDefinition, pageSize = definitionInput.pageSize ?? 500): Promise<string> {
  return (await exportReportCsv(fetcher, definitionInput, pageSize)).content;
}

/** The CSV download's file name, without `.csv`: the title (or table) with anything but `[0-9A-Za-z_-]` turned into `-`. */
export function reportFileBase(definition: ReportDefinition): string {
  const slug = (definition.pageHeader?.title ?? definition.source.table).trim().replace(/[^0-9A-Za-z_-]+/g, '-');
  // Edge dashes trimmed by index: an unanchored `/-+$/` rescans every run of
  // dashes to its end, quadratic on `---…-x` (CodeQL js/polynomial-redos).
  let start = 0;
  let end = slug.length;
  while (start < end && slug.charCodeAt(start) === 45) start++;
  while (end > start && slug.charCodeAt(end - 1) === 45) end--;
  return slug.slice(start, end) || 'report';
}

export function ReportRunner({ definition, fetcher, now = new Date(), presentation = {} }: { definition: ReportDefinition; fetcher: GraphQLFetcher; now?: Date; presentation?: ReportPresentation }) {
  const foreign = presentation.table?.foreignLabels;
  const [data, setData] = useState<ReportData | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [exporting, setExporting] = useState(false);
  const [exportStatus, setExportStatus] = useState<string | null>(null);
  // One Tab stop with arrows along it, as role="toolbar" promises (APG).
  const { ref: toolbarRef, toolbarProps } = useRovingToolbar<HTMLDivElement>();
  // Bumped by Re-run: the report reads the current data again.
  const [reloadToken, setReloadToken] = useState(0);
  const exportCsv = async () => {
    setExporting(true);
    setExportStatus(null);
    try {
      // The UI export is bounded like the on-screen run; the programmatic
      // buildReportCsv helper keeps paging every matching row.
      const result = await exportReportCsv(fetcher, definition, definition.pageSize ?? 500, { rowCap: DEFAULT_ROW_CAP, foreignLabels: foreign, columnLabel: (column) => paneColumnLabel(presentation.table, column) });
      const path = await saveTextFile(`${reportFileBase(definition)}.csv`, result.content, 'text/csv;charset=utf-8;');
      const saved = path ? `Saved ${path}.` : null;
      if (result.truncated) setExportStatus(`CSV export stopped at the first ${result.rowCount} rows (row cap reached).${saved ? ` ${saved}` : ''}`);
      else if (saved) setExportStatus(saved);
    } catch (reason) {
      setExportStatus(`CSV export failed: ${reason instanceof Error ? reason.message : String(reason)}`);
    } finally {
      setExporting(false);
    }
  };
  useEffect(() => {
    const controller = new AbortController();
    let cancelled = false;
    runReport(fetcher, definition, undefined, { signal: controller.signal, foreignLabels: foreign })
      .then((result) => { if (!cancelled) setData(result); })
      .catch((reason) => { if (!cancelled) setError(String(reason)); });
    return () => { cancelled = true; controller.abort(); };
  }, [fetcher, definition, reloadToken, foreign]);
  if (error) return <div role="alert">{error}</div>;
  if (!data) return <div>Running report…</div>;
  const bands = definition.groupBands ?? [];
  const columnLabel = (column: string) => definition.columns.find((item) => item.column === column)?.label ?? paneColumnLabel(presentation.table, column);
  const totalText = (totals: readonly ReportTotal[], values: Record<string, unknown>) => totals
    .map((total) => { const value = values[reportTotalKey(total)]; return `${reportTotalLabel(total, columnLabel)}: ${formatNumberForDisplay(value) ?? String(value ?? '')}`; })
    .join(', ');
  const groupKey = (row: Record<string, unknown>, depth: number) => reportBandKey(row, bands.slice(0, depth + 1).map((band) => band.column));
  const subtotal = (row: Record<string, unknown>, depth: number): ReactNode => {
    const band = bands[depth];
    const values = data.bandTotals[depth]?.get(groupKey(row, depth));
    // A group the server's group window cut off has no aggregate row: say so
    // rather than print a subtotal line with no numbers.
    const text = values ? totalText(band.totals ?? [], values) : 'unavailable (server group limit reached)';
    return <tr className="bifrost-report__subtotal" key={`subtotal-${depth}-${groupKey(row, depth)}`}><th colSpan={definition.columns.length}>{columnLabel(band.column)}: {reportGroupValue(row[band.column], row, band.column, foreign)}, Subtotal {text}</th></tr>;
  };
  const body: ReactNode[] = [];
  let previous: Record<string, unknown> | null = null;
  for (const [index, row] of data.rows.entries()) {
    const changed = previous ? bands.findIndex((band) => row[band.column] !== previous![band.column]) : 0;
    if (previous && changed >= 0) for (let depth = bands.length - 1; depth >= changed; depth--) body.push(subtotal(previous, depth));
    if (changed >= 0) for (let depth = changed; depth < bands.length; depth++) body.push(<tr className="bifrost-report__band" key={`band-${depth}-${groupKey(row, depth)}-header`}><th colSpan={definition.columns.length}>{columnLabel(bands[depth].column)}: {reportGroupValue(row[bands[depth].column], row, bands[depth].column, foreign)}</th></tr>);
    body.push(<tr key={`row-${index}`}>{definition.columns.map((column) => <td key={column.column}>{reportCellText(row, column.column, presentation.table)}</td>)}</tr>);
    previous = row;
  }
  if (previous) for (let depth = bands.length - 1; depth >= 0; depth--) body.push(subtotal(previous, depth));
  const grand = definition.grandTotals ?? [];
  return <section className={['bifrost-report', reportPageClass(definition)].filter(Boolean).join(' ')}>
    <header className="bifrost-report__page-header"><ReportPageFields fields={definition.pageHeader} now={now} heading />
      <div ref={toolbarRef} {...toolbarProps} className="bifrost-pane-toolbar bifrost-report-actions" role="toolbar" aria-label="Report actions">
        <button type="button" className="bifrost-btn" onClick={() => window.print()}>Print</button>
        <button type="button" className="bifrost-btn" aria-label="Re-run report" title="Re-run the report over the current data" onClick={() => { setData(null); setError(null); setReloadToken((token) => token + 1); }}>Re-run</button>
        <button type="button" className="bifrost-btn" disabled={exporting} onClick={() => void exportCsv()}>Export CSV</button>
        {exportStatus && <span role="status">{exportStatus}</span>}
      </div>
    </header>
    <table><thead><tr>{definition.columns.map((column) => <th key={column.column}>{columnLabel(column.column)}</th>)}</tr></thead><tbody>
      {body}
    </tbody></table>
    <footer className="bifrost-report__page-footer"><ReportPageFields fields={definition.pageFooter} now={now} />{data.truncated && <span className="bifrost-report__truncated">Showing the first {data.rows.length} rows (row cap reached).</span>}{grand.length > 0 && <span className="bifrost-report__grand-total">Total {totalText(grand, data.grandTotals)}</span>}</footer>
  </section>;
}
