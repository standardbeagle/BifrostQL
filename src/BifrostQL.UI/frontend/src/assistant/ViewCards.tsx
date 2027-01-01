import { createContext, useCallback, useContext, useEffect, useId, useMemo, useRef, useState, type ReactNode } from "react";
import type { GraphQLFetcher, SavedObjectsClient } from "@standardbeagle/edit-db";
import { fetcherTransport } from "@standardbeagle/edit-db";
import { BifrostProvider, BifrostTable, formatCellForDisplay, type ColumnConfig, type TableFilter } from "@bifrostql/react";
import type { ChatPinProposal, ChatView } from "@bifrostql/react/chat";
import { runChart } from "../charts/ChartPane";
import { ChartPreview } from "../charts/ChartPreview";
import { ChartDataTable } from "../charts/ChartDataTable";
import { chartGroupFields, type ChartData, type ChartDefinitionV2, type ChartDrillFilter } from "../charts/chart-model";
import { andFilters, currentLevel, filterInput, pointFilter, pointForDrill } from "../charts/drill-model";
import { buildPivotQuery, parsePivotPayload, type PivotDefinition, type PivotPayload } from "../pivot/pivot-model";
import { labelPivotPayload, PivotGrid, pivotMeasureFormat } from "../pivot/PivotPane";
import { EmbeddedDashboard } from "../dashboards/DashboardPane";
import { foreignLinkSelections, isBinaryColumn, paneCellValue, paneColumnLabel, type PaneTable } from "../lib/pane-schema";
import { groupKeyLabel } from "../lib/group-key";
import { tableFilterTypeName } from "../lib/visual-filter";
import { useResolvedTheme } from "../hooks/useTheme";
import { clientFilterOf, GRID_PAGE_SIZE, shownView, type GridSpec, type ShownView } from "./view-spec";
import { savePin } from "./pin-model";
import { PinIcon } from "../lib/icons";

/** What every card reads from the pane: the profile-pinned fetcher, the schema, and where it says the data comes from. */
export interface AssistantCardContext {
  fetcher: GraphQLFetcher;
  /** The tables under the chat's profile; null while `_dbSchema` loads. */
  tables: PaneTable[] | null;
  database: string;
  profileLabel: string;
  /** Distinguishes the grids' query caches by profile. */
  cacheScope: string;
  store: SavedObjectsClient;
  onOpenTable?: (table: string, filters?: ChartDrillFilter[]) => void;
  /** The chart in the Charts pane, named as the card is. */
  onOpenChart?: (definition: ChartDefinitionV2, title?: string) => void;
  /** The pivot in the Pivot pane, named as the card is. */
  onOpenPivot?: (definition: PivotDefinition, title?: string) => void;
  /** The Dashboards pane, on the dashboard the card was saved or pinned to. */
  onOpenDashboards?: (dashboardId?: string) => void;
}

export const AssistantCards = createContext<AssistantCardContext | null>(null);
const useCards = () => {
  const context = useContext(AssistantCards);
  if (!context) throw new Error("A view card renders inside the Assistant pane.");
  return context;
};
const tableOf = (tables: PaneTable[] | null, name: string) => tables?.find((table) => table.graphQlName === name);
const message = (reason: unknown) => reason instanceof Error ? reason.message : String(reason);

const KIND_LABEL: Record<ShownView["kind"], string> = { grid: "Table", chart: "Chart", pivot: "Pivot", dashboard: "Dashboard" };

/**
 * The frame every view card shares: its kind and title, its actions, and the
 * footer that says where the rows come from. The footer is the proof of the
 * sanitized path: the card re-read its rows from this database, under this
 * profile, through the same GraphQL endpoint as the panes.
 */
function CardFrame({ kind, title, actions, children, tone }: { kind: string; title: string; actions?: ReactNode; children: ReactNode; tone?: "refusal" }) {
  const { database, profileLabel } = useCards();
  const titleId = useId();
  return <article className={`assistant-card${tone ? ` assistant-card--${tone}` : ""}`} aria-labelledby={titleId}>
    <header className="assistant-card__header">
      <span className="assistant-card__kind">{kind}</span>
      <h3 id={titleId} className="assistant-card__title" title={title}>{title}</h3>
      {actions && <div className="assistant-card__actions">{actions}</div>}
    </header>
    <div className="assistant-card__body">{children}</div>
    {tone !== "refusal" && <footer className="assistant-card__footer"><span className="assistant-live-dot" aria-hidden="true" /><span>Live from <strong>{database}</strong>, as <strong>{profileLabel}</strong></span></footer>}
  </article>;
}

/** A view whose spec failed the client's checks: said plainly, the spec never shown. */
export function RefusalCard({ title, reason }: { title: string; reason?: string }) {
  return <CardFrame kind="Not shown" title={title} tone="refusal">
    <p className="assistant-card__refusal" role="alert"><strong>This view could not be shown.</strong> {reason ?? "Its spec did not pass the checks every view passes before it reads data, so nothing was queried."}</p>
  </CardFrame>;
}

/** The SSE `view` event as a live card: the spec checked, then the kind's own renderer. */
export function ViewCard({ view }: { view: ChatView }) {
  const shown = useMemo(() => shownView(view), [view]);
  if (!shown) return <RefusalCard title={view.title} />;
  switch (shown.kind) {
    case "grid": return <GridCard title={view.title} spec={shown.spec} />;
    case "chart": return <ChartCard title={view.title} spec={shown.spec} />;
    case "pivot": return <PivotCard title={view.title} spec={shown.spec} />;
    case "dashboard": return <DashboardCard title={view.title} view={view} shown={shown} />;
  }
}

/** A spec's filter as Data-pane grid filters, when it is one operator per column (else null: no flat form). */
function flatFilters(filter: Record<string, unknown> | undefined): ChartDrillFilter[] | null {
  if (!filter) return [];
  const out: ChartDrillFilter[] = [];
  for (const [column, ops] of Object.entries(filter)) {
    if (column === "and" || column === "or" || !ops || typeof ops !== "object") return null;
    const entries = Object.entries(ops as Record<string, unknown>);
    if (entries.length !== 1 || !entries[0][0].startsWith("_")) return null;
    out.push({ column, operator: entries[0][0], value: entries[0][1] });
  }
  return out;
}

/**
 * `@bifrostql/react`'s server-paged grid over the pane's fetcher: one page of
 * `pageSize` rows at a time, sortable, under the spec's filter. Read-only.
 */
export function GridView({ spec }: { spec: GridSpec }) {
  const { fetcher, tables, cacheScope } = useCards();
  const theme = useResolvedTheme();
  const table = tableOf(tables, spec.table);
  const config = useMemo(() => ({ endpoint: "", transport: fetcherTransport(fetcher), cacheScope }), [fetcher, cacheScope]);
  const columns = useMemo<ColumnConfig[]>(() => spec.columns.map((field) => gridColumn(table, field)), [spec.columns, table]);
  const foreign = table?.foreignLabels;
  // A foreign key reads as its linked row's label, as in every other pane, and a NULL
  // says so: the drill grid printed customer ids, and nothing at all for a NULL (H-46).
  // NULL, the empty string and text that reads like a marker stay apart (lib/group-key):
  // "(null)", "(empty)" and 'NULL'. The cell read "" as NULL only by its printed text.
  const renderCell = useCallback((_value: unknown, row: Record<string, unknown>, column: ColumnConfig) => {
    const value = paneCellValue(row, column.field, foreign);
    return value === null || value === undefined || value === ""
      ? <span className="assistant-grid__null">{groupKeyLabel(value)}</span>
      : groupKeyLabel(value, formatCellForDisplay);
  }, [foreign]);
  const filter = useMemo(() => spec.filter ? clientFilterOf(spec.filter) as TableFilter : undefined, [spec.filter]);
  return <div className="assistant-grid">
    <BifrostProvider config={config}>
      <BifrostTable table={spec.table} columns={columns} renderCell={renderCell} filter={filter} defaultSort={spec.sort} pagination={{ pageSize: spec.pageSize }} editable={false} theme={theme === "dark" ? "minimal-dark" : "minimal"} striped hoverable emptyMessage="No rows match." loadingMessage="Loading rows…" />
    </BifrostProvider>
  </div>;
}

/**
 * A grid column: a foreign key also selects its link's label (`customer_id
 * customer { name }`), which the cell prints in place of the key.
 */
export function gridColumn(table: PaneTable | undefined, field: string): ColumnConfig {
  const [link] = foreignLinkSelections([field], table?.foreignLabels);
  const column: ColumnConfig = { field, header: paneColumnLabel(table, field), sortable: true };
  return link ? { ...column, selection: [field, { name: link.field, fields: [link.labelColumn] }] } : column;
}

function GridCard({ title, spec }: { title: string; spec: GridSpec }) {
  const { onOpenTable } = useCards();
  const filters = flatFilters(spec.filter);
  const actions = onOpenTable && filters ? <button type="button" className="bifrost-btn" onClick={() => onOpenTable(spec.table, filters)}>Open in Data</button> : undefined;
  return <CardFrame kind={KIND_LABEL.grid} title={title} actions={actions}><GridView spec={spec} /></CardFrame>;
}

/**
 * The columns a drill-through grid shows: the keys, then the columns the view
 * is about (its dimension, series and measured column), then the table's
 * others up to eight; never a binary column. It took the table's first eight,
 * so "Show rows" under "Sum of total" left Total out (H-46). Exported for tests.
 */
export function drillColumns(table: PaneTable | undefined, wanted: readonly string[]): string[] {
  if (!table) return [...new Set(wanted)];
  const readable = table.columns.filter((column) => !isBinaryColumn(column)).map((column) => column.graphQlName);
  const keys = table.columns.filter((column) => column.isPrimaryKey && readable.includes(column.graphQlName)).map((column) => column.graphQlName);
  const first = [...new Set([...keys, ...wanted.filter((name) => readable.includes(name))])];
  return [...first, ...readable.filter((name) => !first.includes(name))].slice(0, Math.max(8, first.length));
}

/** The rows behind a mark or cell, beneath the card, brought into view when opened or changed. */
function DrillRows({ label, spec, onClose }: { label: string; spec: GridSpec; onClose: () => void }) {
  const region = useRef<HTMLElement>(null);
  // Opened under a tall chart, the grid sat below the fold with nothing to say it was there.
  useEffect(() => { region.current?.scrollIntoView?.({ block: "nearest", behavior: "smooth" }); }, [label]);
  return <section ref={region} className="assistant-drill" aria-label={`Rows for ${label}`}>
    <div className="assistant-drill__bar"><h4>Rows for {label}</h4><button type="button" className="bifrost-btn" aria-label={`Close the rows for ${label}`} onClick={onClose}>Close</button></div>
    <GridView key={JSON.stringify(spec.filter)} spec={spec} />
  </section>;
}

type Loaded<T> = { value: T; error: null } | { value: null; error: string } | null;

/** Runs `load` once its inputs are ready, and again when they change. */
export function useLoad<T>(load: (() => Promise<T>) | null): Loaded<T> {
  const [state, setState] = useState<Loaded<T>>(null);
  useEffect(() => {
    if (!load) return;
    let live = true;
    setState(null);
    void Promise.resolve().then(load)
      .then((value) => { if (live) setState({ value, error: null }); })
      .catch((reason) => { if (live) setState({ value: null, error: message(reason) }); });
    return () => { live = false; };
  }, [load]);
  return state;
}

/**
 * A chart view: the Charts pane's runner and visual over the spec, re-read
 * through the pane's fetcher. A click on a mark (or "Show rows" in the data
 * table) opens the rows behind it in a grid beneath the chart.
 */
function ChartCard({ title, spec }: { title: string; spec: ChartDefinitionV2 }) {
  const { fetcher, tables, onOpenChart } = useCards();
  const table = tableOf(tables, spec.source.table);
  const load = useMemo(() => tables === null ? null : () => runChart(fetcher, spec, table), [fetcher, spec, table, tables]);
  const result = useLoad<ChartData>(load);
  const [showData, setShowData] = useState(false);
  const [drill, setDrill] = useState<{ label: string; spec: GridSpec } | null>(null);
  const dimensions = chartGroupFields(spec).map((field) => field.column);
  const level = currentLevel(spec, []);
  const showRows = (marks: ChartDrillFilter[]) => {
    const data = result?.value;
    const point = data && marks[0] ? pointForDrill(data, marks[0]) : undefined;
    const column = table?.columns.find((item) => item.graphQlName === level?.column);
    // The point's own filter (its key, typed as the column) for the category axis; a sankey's two marks as they come.
    const filters = point && level && marks.length === 1 ? [pointFilter(level, point, column)] : marks;
    const label = point?.category ?? filters.map((filter) => String(filter.value)).join(" → ");
    const filter = andFilters(spec.source.filter, ...filters.map(filterInput));
    setDrill({ label, spec: { table: spec.source.table, columns: drillColumns(table, [...dimensions, ...spec.measures.flatMap((measure) => measure.column ? [measure.column] : [])]), ...(filter ? { filter, filterType: tableFilterTypeName(spec.source.table) } : {}), pageSize: GRID_PAGE_SIZE } });
  };
  const actions = <>
    <button type="button" className="bifrost-btn" aria-pressed={showData} onClick={() => setShowData((on) => !on)}>Data</button>
    {onOpenChart && <button type="button" className="bifrost-btn" onClick={() => onOpenChart(spec, title)}>Open in Charts</button>}
  </>;
  const data = result?.value;
  return <CardFrame kind={KIND_LABEL.chart} title={title} actions={actions}>
    {result === null ? <p className="assistant-card__loading" role="status">Reading the chart's groups…</p>
      : result.error !== null ? <p className="assistant-card__error" role="alert">{result.error}</p>
      : <>
        {data?.kind === "cartesian" && data.truncated && !data.incomplete && <p className="assistant-card__note" role="status">Showing the top {data.points.length} groups; more groups exist. Ask a narrower question to see the rest.</p>}
        <div className="assistant-chart"><ChartPreview type={spec.chartType} data={data!} measures={spec.measures} dimensions={dimensions} definition={spec} onDrill={showRows} fill /></div>
        {showData && <ChartDataTable data={data!} measures={spec.measures} dimensions={dimensions} caption={title} onDrill={showRows} />}
        {!showData && <p className="assistant-card__hint">Click a mark to see the rows behind it.</p>}
      </>}
    {drill && <DrillRows label={drill.label} spec={drill.spec} onClose={() => setDrill(null)} />}
  </CardFrame>;
}

/** A pivot view: the server cross-tabs it (`<table>Pivot`), the Pivot pane's grid draws it. */
function PivotCard({ title, spec }: { title: string; spec: PivotDefinition }) {
  const { fetcher, tables, onOpenPivot } = useCards();
  const table = tableOf(tables, spec.source.table);
  const load = useMemo(() => tables === null ? null : async () => {
    const { query, variables } = buildPivotQuery(spec);
    const data = await fetcher.query<Record<string, unknown>>(query, variables);
    return labelPivotPayload(fetcher, parsePivotPayload(data[`${spec.source.table}Pivot`]), table);
  }, [fetcher, spec, table, tables]);
  const result = useLoad<PivotPayload>(load);
  const [drill, setDrill] = useState<{ label: string; spec: GridSpec } | null>(null);
  const measure = pivotMeasureFormat(spec.aggregate, table?.columns.find((column) => column.graphQlName === spec.valueColumn));
  const showRows = (filters: ChartDrillFilter[]) => {
    const filter = andFilters(spec.source.filter, ...filters.map(filterInput));
    setDrill({ label: filters.map((filter) => String(filter.value)).join(", "), spec: { table: spec.source.table, columns: drillColumns(table, [...spec.rowKeys, spec.pivotColumn, spec.valueColumn]), ...(filter ? { filter, filterType: tableFilterTypeName(spec.source.table) } : {}), pageSize: GRID_PAGE_SIZE } });
  };
  // A pivot cannot be pinned to a dashboard; the Pivot pane is where it is saved and worked on.
  const actions = onOpenPivot ? <button type="button" className="bifrost-btn" onClick={() => onOpenPivot(spec, title)}>Open in Pivot</button> : undefined;
  return <CardFrame kind={KIND_LABEL.pivot} title={title} actions={actions}>
    {result === null ? <p className="assistant-card__loading" role="status">Reading the pivot…</p>
      : result.error !== null ? <p className="assistant-card__error" role="alert">{result.error}</p>
      : <div className="assistant-pivot"><PivotGrid result={result.value} measure={measure} label={(column) => paneColumnLabel(table, column)} onDrill={showRows} /></div>}
    {drill && <DrillRows label={drill.label} spec={drill.spec} onClose={() => setDrill(null)} />}
  </CardFrame>;
}

/** A dashboard view: the Dashboards pane's tiles, filter context and cross-filter, read-only. */
function DashboardCard({ title, view, shown }: { title: string; view: ChatView; shown: Extract<ShownView, { kind: "dashboard" }> }) {
  const { fetcher, onOpenTable, store, onOpenDashboards } = useCards();
  const [saved, setSaved] = useState<{ id: string; name: string } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const save = async () => {
    try { setError(null); const object = await savePin(store, view.title, shown, view.title); setSaved({ id: object.id, name: object.name }); }
    catch (reason) { setError(message(reason)); }
  };
  const actions = saved
    ? <>{onOpenDashboards && <button type="button" className="bifrost-btn" onClick={() => onOpenDashboards(saved.id)}>Open in Dashboards</button>}</>
    : <button type="button" className="bifrost-btn" onClick={() => void save()}>Save to Dashboards</button>;
  return <CardFrame kind={KIND_LABEL.dashboard} title={title} actions={actions}>
    {saved && <p className="assistant-card__note" role="status">Saved as the dashboard "{saved.name}".</p>}
    {error && <p className="assistant-card__error" role="alert">{error}</p>}
    <EmbeddedDashboard fetcher={fetcher} definition={shown.spec} label={title} onDrill={onOpenTable} onOpenTable={onOpenTable} />
  </CardFrame>;
}

/**
 * `pin_to_dashboard`: a proposal, never a write (D12). The card names the
 * view and the dashboard; one click saves it through the saved-objects store
 * under the user's identity, as a normal dashboard of the Dashboards pane.
 */
export function PinCard({ pin, view }: { pin: ChatPinProposal; view: ChatView | undefined }) {
  const { store, onOpenDashboards } = useCards();
  const shown = useMemo(() => view ? shownView(view) : null, [view]);
  const [state, setState] = useState<{ phase: "asking" | "saving" | "dismissed" } | { phase: "saved"; id: string; name: string } | { phase: "failed"; error: string }>({ phase: "asking" });
  const titleId = useId();
  const title = pin.title ?? view?.title ?? "this view";
  if (!view) return <RefusalCard title={`Pin to ${pin.dashboard}`} reason="The view it names is not in this conversation, so there is nothing to pin." />;
  if (!shown) return <RefusalCard title={`Pin to ${pin.dashboard}`} reason="The view it names could not be shown, so it is not pinned." />;
  const pinIt = async () => {
    setState({ phase: "saving" });
    try { const object = await savePin(store, pin.dashboard, shown, title); setState({ phase: "saved", id: object.id, name: object.name }); }
    catch (reason) { setState({ phase: "failed", error: message(reason) }); }
  };
  return <article className="assistant-pin" aria-labelledby={titleId}>
    <span className="assistant-pin__icon"><PinIcon size={18} /></span>
    <div className="assistant-pin__text">
      <h3 id={titleId}>Pin “{title}” to “{pin.dashboard}”?</h3>
      {state.phase === "saved" ? <p role="status">Pinned. “{state.name}” is in the Dashboards pane.</p>
        : state.phase === "dismissed" ? <p role="status">Not pinned.</p>
        : state.phase === "failed" ? <p role="alert">The pin was not saved: {state.error}</p>
        : <p>The assistant proposed this; nothing is saved until you choose.</p>}
    </div>
    <div className="assistant-pin__actions">
      {state.phase === "saved" ? onOpenDashboards && <button type="button" className="bifrost-btn" onClick={() => onOpenDashboards(state.id)}>Open in Dashboards</button>
        : state.phase === "dismissed" ? null
        : <>
          <button type="button" className="bifrost-btn bifrost-btn--primary" disabled={state.phase === "saving"} onClick={() => void pinIt()}>{state.phase === "saving" ? "Pinning…" : `Pin to “${pin.dashboard}”`}</button>
          <button type="button" className="bifrost-btn" disabled={state.phase === "saving"} onClick={() => setState({ phase: "dismissed" })}>Not now</button>
        </>}
    </div>
  </article>;
}
