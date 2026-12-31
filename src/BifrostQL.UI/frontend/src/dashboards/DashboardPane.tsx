import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from "react";
import type { GraphQLFetcher, SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { runChart } from "../charts/ChartPane";
import { ChartPreview } from "../charts/ChartPreview";
import { aggregateCapabilitiesFor, chartGroupFields, measureLabel, parseChartDefinition, type ChartData, type ChartDefinition, type ChartDrillFilter } from "../charts/chart-model";
import { ChartDataTable, type ChartRowAction } from "../charts/ChartDataTable";
import { DrillBreadcrumb } from "../charts/DrillBreadcrumb";
import { andFilters, canDrillDown, currentLevel, drilledDefinition, drillLevels, drillThroughFilters, pointFilter, pointForDrill, pointSpokenName } from "../charts/drill-model";
import { useDrillPath } from "../charts/use-drill-path";
import { groupKeyLabel } from "../lib/group-key";
import { tableFilterTypeName } from "../lib/visual-filter";
import { isTemporalColumn } from "../lib/filter-value";
import { columnFilter, describeFilter, filtersForTable, filterKey, isSelected, toggleSelection, type ActiveFilter } from "./filter-context";
import { SlicerTile, type SlicerValue } from "./slicers/SlicerTile";
import { slicerFilter, withSlicerValue } from "./slicers/slicer-model";
import { foreignLinkFields, foreignLinkSelections, PANE_SCHEMA_QUERY, paneCellText, paneColumnLabel, toPaneTables, type PaneTable } from "../lib/pane-schema";
import { toFilter } from "../designer/designer-state";
import { parseQueryDefinition } from "../designer/saved-query";
import { resolveDesignerSource, resolveDesignerTable } from "../lib/visual-filter";
import { assertDashboardName, blankDashboard, SLICER_CONTROLS, type SlicerControl, type SlicerTileConfig, type CountTileConfig, type DashboardDefinition, type DashboardLayout, type DashboardTile, type TableTileConfig } from "./dashboard-model";
import { openChart } from "../charts/chart-store";
import { arrangeTiles, freePlace, shrunk } from "./dashboard-layout";
import { dashboardStore, DASHBOARD_SAVED_OBJECT_TYPE, openDashboard, saveDashboard } from "./dashboard-store";
import "./dashboard.css";
import { DashboardExportActions } from "./DashboardExportActions";
import { usePaneReturn } from "../PaneDeck";
import { useDialogs } from "../lib/dialogs";
import { useDraftGuard } from "../lib/draft-guard";
import { chooseSaveSlot, findNameClash } from "../lib/saved-names";
import { randomUuid, humanizeTableName, formatNumberForDisplay } from "@bifrostql/react";

type ResolvedTile = { kind: "chart"; config: ChartDefinition } | { kind: "count"; config: CountTileConfig } | { kind: "table"; config: TableTileConfig } | { kind: "slicer"; config: SlicerTileConfig } | { error: string } | { pending: string };
type SchemaTable = PaneTable;

const TEMPORAL = /date|time/i;
const BOOLEAN = /bool|^bit$/i;
const TEXT = /char|text|string|enum|clob/i;

/**
 * The column a new chart tile groups by. The first column was the default:
 * usually the key (one bar per row) or a timestamp. A chart reads best on a
 * repeated value, so the order is: a yes/no column, a date or time (charted
 * by period, see runAtTimeGrain), a text column, then any column that is
 * not a key or unique. Exported for tests.
 */
export function chartDimensionFor(table: Pick<PaneTable, "columns">): string | undefined {
  const candidates = table.columns.filter((column) => !column.isPrimaryKey && !column.isUnique);
  const pick = (test: RegExp) => candidates.find((column) => test.test(column.dbType ?? ""));
  return (pick(BOOLEAN) ?? pick(TEMPORAL) ?? pick(TEXT) ?? candidates[0] ?? table.columns[0])?.graphQlName;
}

/**
 * A new tile, titled for what it shows (R2-13): "Count of Audit Log by
 * Happened At", "Count of Audit Log", "Audit Log". The defaults were "Chart
 * tile", "Count tile" and "Table tile" over a bare number. Exported for tests.
 */
export function newDashboardTile(kind: DashboardTile["kind"], table: PaneTable, cols: number, id: string): DashboardTile {
  const fields = table.columns.map((column) => column.graphQlName);
  // The tile's size; the pane puts it on the first free place.
  const layout = { x: 0, y: 0, w: Math.min(kind === "table" ? 6 : 3, cols), h: kind === "chart" ? 6 : 4 };
  if (kind === "chart") {
    const dimension = chartDimensionFor(table);
    const measures = [{ op: "count" as const }];
    const by = dimension ? ` by ${paneColumnLabel(table, dimension)}` : "";
    return { id, kind, layout, title: `${measureLabel(measures[0])} of ${table.label}${by}`, config: { kind: "bifrost.chart", version: 1, source: { kind: "table", table: table.graphQlName }, dimensions: dimension ? [dimension] : [], measures, chartType: "bar" } };
  }
  if (kind === "slicer") {
    // A date column gets a date range; anything else a dropdown of its values.
    const temporal = table.columns.find((column) => !column.isPrimaryKey && isTemporalColumn(column));
    const column = temporal?.graphQlName ?? chartDimensionFor(table) ?? table.columns[0]?.graphQlName ?? "";
    return { id, kind, layout: { ...layout, h: 3 }, title: paneColumnLabel(table, column), config: { target: { table: table.graphQlName, column }, control: temporal ? "date-range" : "dropdown" } };
  }
  if (kind === "count") return { id, kind, layout, title: `Count of ${table.label}`, config: { table: table.graphQlName, label: `${table.label} rows` } };
  return { id, kind, layout, title: table.label, config: { table: table.graphQlName, columns: fields.slice(0, 4), limit: 10 } };
}

/**
 * The same tile pointed at another table (T-03): config and title rebuilt as
 * for a new tile, layout and refresh kept, any saved-object binding dropped
 * (a binding names its own table). Exported for tests.
 */
export function retargetDashboardTile(tile: DashboardTile, table: PaneTable, cols: number): DashboardTile {
  const fresh = newDashboardTile(tile.kind, table, cols, tile.id);
  return { ...fresh, layout: tile.layout, ...(tile.refreshSeconds !== undefined ? { refreshSeconds: tile.refreshSeconds } : {}) };
}

/** The GraphQL table a tile reads, bound or built in; undefined when it cannot be resolved. */
function shownTable(tile: DashboardTile, resolved: ResolvedTile): string | undefined {
  if ("kind" in resolved) return resolved.kind === "chart" ? resolved.config.source.table : resolved.kind === "slicer" ? resolved.config.target.table : resolved.config.table;
  return builtInTable(tile);
}

function builtInTable(tile: DashboardTile): string | undefined {
  const config = tile.config as { table?: unknown; source?: { table?: unknown }; target?: { table?: unknown } } | undefined;
  const table = tile.kind === "chart" ? config?.source?.table : tile.kind === "slicer" ? config?.target?.table : config?.table;
  return typeof table === "string" ? table : undefined;
}

/** The GraphQL table of a saved single-table query, the only kind a count or table tile can show. */
function savedQueryTable(object: SavedObject, schema: readonly SchemaTable[]): string | undefined {
  const query = object.type === "query" ? parseQueryDefinition(object.definition) : null;
  if (!query || query.state.tables.length !== 1 || query.state.joins.length !== 0) return undefined;
  try { return resolveDesignerTable(query.state.tables[0].table, schema).graphQlName; } catch { return undefined; }
}

function configFromSaved(tile: DashboardTile, object: SavedObject, schema: readonly SchemaTable[] | null): ResolvedTile {
  if (tile.kind === "chart") {
    const chart = parseChartDefinition(object.definition);
    return chart ? { kind: "chart", config: chart } : { error: `Saved object ${object.id} is not a chart.` };
  }
  const query = parseQueryDefinition(object.definition);
  if (query?.state.tables.length === 1 && query.state.joins.length === 0) {
    // A saved query holds DB names; the tile queries GraphQL, so it waits for
    // _dbSchema to map them (see resolveDesignerSource).
    if (!schema) return { pending: "Loading schema…" };
    try {
      const { table, filter, filterType, names } = resolveDesignerSource(query.state.tables[0], query.state.filter ?? toFilter(query.state), schema);
      const source = filter ? { filter, filterType } : {};
      if (tile.kind === "count") return { kind: "count", config: { table, label: object.name, ...source } };
      return { kind: "table", config: { table, columns: query.state.columns.filter((column) => column.show).map((column) => names.column(column.column)), limit: query.state.rowLimit ?? 10, ...source } };
    } catch (reason) { return { error: reason instanceof Error ? reason.message : String(reason) }; }
  }
  const config = object.definition;
  if (config && typeof config === "object" && "table" in config && typeof (config as { table?: unknown }).table === "string") {
    return tile.kind === "count"
      ? { kind: "count", config: config as CountTileConfig }
      : { kind: "table", config: config as TableTileConfig };
  }
  return { error: `Saved object ${object.id} cannot be rendered as a ${tile.kind} tile.` };
}

function resolveTile(tile: DashboardTile, saved: Map<string, SavedObject>, schema: readonly SchemaTable[] | null): ResolvedTile {
  if (tile.ref) {
    const object = saved.get(tile.ref);
    if (!object) return { error: `Missing saved object: ${tile.ref}` };
    return configFromSaved(tile, object, schema);
  }
  if (!tile.config) return { error: "Tile has no configuration." };
  if (tile.kind === "slicer") return { kind: "slicer", config: tile.config as SlicerTileConfig };
  if (tile.kind === "chart") {
    const chart = parseChartDefinition(tile.config);
    return chart ? { kind: "chart", config: chart } : { error: "Invalid chart tile configuration." };
  }
  const config = tile.config as CountTileConfig | TableTileConfig;
  if (typeof config.table !== "string") return { error: "Invalid tile configuration." };
  return tile.kind === "count" ? { kind: "count", config: config as CountTileConfig } : { kind: "table", config: config as TableTileConfig };
}

/**
 * What makes a dashboard unsaved: its name and design. A slicer's chosen value
 * is left out: picking one while viewing is filtering, not editing, and View
 * mode has no Save.
 */
export function dashboardDesign(name: string, definition: DashboardDefinition): { name: string; definition: DashboardDefinition } {
  return { name, definition: { ...definition, tiles: definition.tiles.map((tile) => tile.kind === "slicer" && tile.config && "default" in tile.config ? { ...tile, config: { ...(tile.config as SlicerTileConfig), default: undefined } } : tile) } };
}

const UNTITLED_DASHBOARD = "Untitled dashboard";

export function DashboardPane({ fetcher, store = dashboardStore, openDashboardId, onOpenDashboardConsumed, onOpenTable, onDrill }: { fetcher: GraphQLFetcher; store?: SavedObjectsClient; /** A saved dashboard to show (one the Assistant just saved or pinned to), opened once it is listed. */ openDashboardId?: string | null; onOpenDashboardConsumed?: () => void; onOpenTable?: (table: string) => void; onDrill?: (table: string, filters: ChartDrillFilter[]) => void }) {
  const [objects, setObjects] = useState<SavedObject[]>([]);
  const [active, setActive] = useState<SavedObject | null>(null);
  const [definition, setDefinition] = useState<DashboardDefinition>(blankDashboard);
  const [name, setName] = useState("Untitled dashboard");
  const [editMode, setEditMode] = useState(true);
  const [reloadToken, setReloadToken] = useState(0);
  const [error, setError] = useState<string | null>(null);
  // null until _dbSchema answers: new tiles are seeded from it, so the add
  // buttons stay disabled until then rather than minting a tile with table "".
  const { schema, schemaError } = useDashboardSchema(fetcher);
  const { confirm, dialogs } = useDialogs();
  // A-20: New dashboard and opening another one dropped the draft on the click.
  const draft = useDraftGuard(dashboardDesign(name, definition), dashboardDesign(UNTITLED_DASHBOARD, blankDashboard()), "dashboard design", confirm, "The dashboard");
  const filtering = useDashboardFilters(fetcher, definition, setDefinition, schema, onDrill);
  const { setSelections, crossFilter, filterContext } = filtering;
  const dashboards = useMemo(() => objects.filter((object) => openDashboard(object) !== null), [objects]);
  const savedById = useMemo(() => new Map(objects.map((object) => [object.id, object])), [objects]);
  const savedCharts = useMemo(() => objects.filter((object) => openChart(object) !== null), [objects]);

  const reload = async () => {
    try { setObjects(await store.list()); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  useEffect(() => { void reload(); }, [store]);
  // Kept mounted across pane switches: pick up charts and queries saved elsewhere meanwhile.
  usePaneReturn(() => { void reload(); });
  const canAddTiles = schema !== null && schema.length > 0;
  const show = (object: SavedObject, parsed: DashboardDefinition) => {
    setActive(object); setDefinition(parsed); setName(object.name); setEditMode(false); setError(null); setSelections([]);
    draft.settle(dashboardDesign(object.name, parsed));
  };
  // Opening a dashboard over unsaved changes asks first (A-20's sibling).
  const open = async (object: SavedObject) => {
    const parsed = openDashboard(object);
    if (!parsed) return;
    await draft.replaceDraft(() => show(object, parsed), { action: `open "${object.name}"`, confirmLabel: "Discard and open" });
  };
  const startNew = () => {
    setActive(null); setDefinition(blankDashboard()); setName(UNTITLED_DASHBOARD); setSelections([]); setError(null);
    draft.settle(dashboardDesign(UNTITLED_DASHBOARD, blankDashboard()));
  };
  // "Open in Dashboards" on an Assistant card landed on whatever dashboard was open (H-48).
  // The pane reloads its list on return, so the id waits until the saved dashboard is in it.
  useEffect(() => {
    if (!openDashboardId) return;
    const object = objects.find((candidate) => candidate.id === openDashboardId);
    if (!object) return;
    onOpenDashboardConsumed?.();
    void open(object);
  }, [openDashboardId, objects]);
  const save = async () => {
    try {
      const dashboardName = name || "Untitled dashboard";
      const choice = await chooseSaveSlot({ objects: dashboards, name: dashboardName, active, noun: "dashboard", confirm });
      if ("cancelled" in choice) return;
      if ("refused" in choice) { setError(choice.refused); return; }
      const object = await saveDashboard(store, { ...choice.slot, name: dashboardName, definition });
      setActive(object); setName(object.name); draft.settle(dashboardDesign(object.name, definition)); await reload();
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const rename = async () => {
    if (!active) return;
    const dashboardName = name || "Untitled dashboard";
    const clash = findNameClash(dashboards, dashboardName, active.id);
    if (clash) { setError(`Another dashboard is already named "${clash.name}". Choose a different name.`); return; }
    try { const object = await saveDashboard(store, { ...active, name: dashboardName, definition }); setActive(object); setName(object.name); draft.settle(dashboardDesign(object.name, definition)); await reload(); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const removeDashboard = async () => {
    if (!active) return;
    // Every other pane confirms a delete; this one removed the dashboard on the click.
    if (!(await confirm({ title: "Delete dashboard?", description: `Delete the saved dashboard "${active.name}"? Its tiles go with it; saved charts it shows are kept. This cannot be undone.`, confirmLabel: "Delete", destructive: true }))) return;
    try { await store.remove(DASHBOARD_SAVED_OBJECT_TYPE, active.id); startNew(); await reload(); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const updateTile = (id: string, update: (tile: DashboardTile) => DashboardTile) => setDefinition((current) => ({ ...current, tiles: current.tiles.map((tile) => tile.id === id ? update(tile) : tile) }));
  const removeTile = (id: string) => setDefinition((current) => ({ ...current, tiles: arrangeTiles(current.tiles.filter((tile) => tile.id !== id), current.grid.cols) }));
  // A new tile starts on the first table, and focus goes to its table picker
  // so the next keystrokes choose the table it should show (T-03: count and
  // table tiles were stuck on the first table, with no way to change it).
  const [focusTable, setFocusTable] = useState<string | null>(null);
  const clearFocusTable = useCallback(() => setFocusTable(null), []);
  const addTile = (kind: DashboardTile["kind"]) => {
    const table = schema?.[0];
    if (!table) return;
    const id = randomUuid();
    setDefinition((current) => {
      const tile = newDashboardTile(kind, table, current.grid.cols, id);
      return { ...current, tiles: [...current.tiles, { ...tile, layout: freePlace(current.tiles, tile.layout, current.grid.cols) }] };
    });
    setFocusTable(id);
  };
  const tableByName = (graphQlName: string | undefined) => schema?.find((table) => table.graphQlName === graphQlName);
  const retarget = (id: string, graphQlName: string) => {
    const table = tableByName(graphQlName);
    if (table) updateTile(id, (tile) => retargetDashboardTile(tile, table, definition.grid.cols));
  };
  // Clearing a binding rebuilds the built-in config for the table the tile
  // shows: an old tile saved with only a ref has no config to fall back on,
  // and the bound object's name must not stay on as the title.
  const unbind = (tile: DashboardTile, shown: string | undefined) => {
    const table = tableByName(builtInTable(tile)) ?? tableByName(shown);
    updateTile(tile.id, (current) => table ? retargetDashboardTile(current, table, definition.grid.cols) : { ...current, ref: undefined });
  };
  // Binding sets tile.ref (resolveTile prefers it); the tile keeps its built-in
  // config so clearing the binding falls back instead of erroring. The title
  // follows the chart name on bind — a tile named after a different chart than
  // it renders is a dashboard that lies.
  const bind = (tile: DashboardTile, ref: string, shown: string | undefined) => ref
    ? updateTile(tile.id, (current) => ({ ...current, ref, title: savedById.get(ref)?.name ?? current.title }))
    : unbind(tile, shown);
  const savedQueriesByTable = useMemo(() => {
    const byTable = new Map<string, SavedObject[]>();
    if (!schema) return byTable;
    for (const object of objects) {
      const table = savedQueryTable(object, schema);
      if (table) byTable.set(table, [...(byTable.get(table) ?? []), object]);
    }
    return byTable;
  }, [objects, schema]);
  const setTileConfig = (id: string, config: SlicerTileConfig) => updateTile(id, (tile) => ({ ...tile, config, title: paneColumnLabel(tableByName(config.target.table), config.target.column) }));
  const place = (id: string, layoutOf: (tile: DashboardTile) => DashboardLayout) => setDefinition((current) => {
    const tile = current.tiles.find((item) => item.id === id);
    return tile ? { ...current, tiles: arrangeTiles(current.tiles, current.grid.cols, { id, layout: layoutOf(tile) }) } : current;
  });
  const move = (id: string, target: DashboardLayout) => place(id, (tile) => ({ ...tile.layout, x: target.x, y: target.y }));
  const resize = (id: string) => place(id, (tile) => ({ ...tile.layout, w: tile.layout.w + 1, h: tile.layout.h + 1 }));
  const shrink = (id: string) => place(id, (tile) => shrunk(tile.kind, tile.layout));

  return <DashboardProviders filterContext={filterContext} reloadToken={reloadToken} schemaAnswered={schema !== null || schemaError !== null}><section className="bifrost-dashboard-pane bifrost-split bifrost-controls" aria-label="Dashboards">{dialogs}
    <nav className="bifrost-dashboard-list bifrost-split__side" aria-label="Dashboards"><h2>Dashboards</h2>{editMode && <button type="button" onClick={() => void draft.replaceDraft(startNew, { action: "start a new dashboard", confirmLabel: "Discard and start new" })}>New dashboard</button>}{dashboards.map((object) => <button type="button" key={object.id} aria-pressed={active?.id === object.id} onClick={() => void open(object)}>{object.name}</button>)}</nav>
    <section className="bifrost-dashboard-main bifrost-split__main" aria-label="Dashboard"><div className="bifrost-dashboard-toolbar">{editMode
      ? <><label>Name <input aria-label="Dashboard name" value={name} onChange={(event) => setName(event.target.value)} /></label><button type="button" onClick={() => void save()}>Save dashboard</button>{active && <button type="button" onClick={() => void rename()}>Rename dashboard</button>}{active && <button type="button" onClick={() => void removeDashboard()}>Delete dashboard</button>}</>
      : <h2 className="bifrost-dashboard-title">{name}</h2>}
      <button type="button" aria-pressed={editMode} onClick={() => setEditMode((value) => !value)}>{editMode ? "View dashboard" : "Edit dashboard"}</button><button type="button" aria-label="Refresh dashboard data" title="Re-run every tile over the current data" onClick={() => setReloadToken((token) => token + 1)}>Refresh</button><DashboardExportActions name={name} definition={definition} objects={objects} store={store} onError={setError} onImported={(object) => { void reload().then(() => open(object)); }} />{editMode && <><button type="button" disabled={!canAddTiles} onClick={() => addTile("chart")}>Add chart</button><button type="button" disabled={!canAddTiles} onClick={() => addTile("count")}>Add count</button><button type="button" disabled={!canAddTiles} onClick={() => addTile("table")}>Add table</button><button type="button" disabled={!canAddTiles} onClick={() => addTile("slicer")}>Add slicer</button><label className="bifrost-dashboard-toggle"><input type="checkbox" checked={crossFilter} onChange={(event) => setDefinition((current) => ({ ...current, interactions: { crossFilter: event.target.checked } }))} />Click filters other tiles</label></>}</div>
      <DashboardFilterBar filtering={filtering} schema={schema} tiles={definition.tiles} />
      {error && <p role="alert">{error}</p>}
      {editMode && schemaError && <p role="alert">Schema failed to load, so new tiles cannot be added: {schemaError}</p>}
      <div className="bifrost-dashboard-grid" style={{ "--dashboard-columns": definition.grid.cols } as CSSProperties} role="group" aria-label="Dashboard tile grid">
        {definition.tiles.map((tile) => <DashboardTileView key={tile.id} tile={tile} savedById={savedById} schema={schema} fetcher={fetcher} editMode={editMode} savedCharts={savedCharts} savedQueriesByTable={savedQueriesByTable} focusTable={focusTable === tile.id} onFocused={clearFocusTable} onConfig={setTileConfig} onBind={bind} onRetarget={retarget} onMove={move} onResize={resize} onShrink={shrink} onRemove={removeTile} onOpenTable={onOpenTable} />)}
      </div>
    </section>
  </section></DashboardProviders>;
}

/** The pane schema for a fetcher: null until `_dbSchema` answers, or its error. */
export function useDashboardSchema(fetcher: GraphQLFetcher): { schema: SchemaTable[] | null; schemaError: string | null } {
  const [schema, setSchema] = useState<SchemaTable[] | null>(null);
  const [schemaError, setSchemaError] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    setSchema(null); setSchemaError(null);
    fetcher.query<{ _maxQueryRows?: number; _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY)
      .then((result) => { if (live) setSchema(toPaneTables(result._dbSchema ?? [], result._maxQueryRows)); })
      .catch((reason) => { if (live) setSchemaError(reason instanceof Error ? reason.message : String(reason)); });
    return () => { live = false; };
  }, [fetcher]);
  return { schema, schemaError };
}

type DashboardFiltering = ReturnType<typeof useDashboardFilters>;

/**
 * A dashboard's filter context: every slicer's value, then the click
 * selections of tiles still on it, and the moves that change them. One home
 * for the Dashboards pane and an embedded dashboard (the Assistant's).
 */
export function useDashboardFilters(fetcher: GraphQLFetcher, definition: DashboardDefinition, setDefinition: (update: (current: DashboardDefinition) => DashboardDefinition) => void, schema: readonly SchemaTable[] | null, onDrill?: (table: string, filters: ChartDrillFilter[]) => void) {
  // What clicks on visuals selected. Never saved: a dashboard opens with only its slicers' values.
  const [selections, setSelections] = useState<ActiveFilter[]>([]);
  const [orderByCount, setOrderByCount] = useState(false);
  // A new fetcher's capabilities are not the old one's until it says so; a failed read leaves ordering off.
  useEffect(() => {
    let live = true;
    setOrderByCount(false);
    void aggregateCapabilitiesFor(fetcher).then((value) => { if (live) setOrderByCount(value.orderBy); }, () => {});
    return () => { live = false; };
  }, [fetcher]);
  const activeFilters = useMemo(() => {
    const ids = new Set(definition.tiles.map((tile) => tile.id));
    return [...definition.tiles.flatMap((tile) => slicerFilter(tile) ?? []), ...selections.filter((filter) => ids.has(filter.origin))];
  }, [definition.tiles, selections]);
  const crossFilter = definition.interactions?.crossFilter ?? true;
  const setSlicerValue = useCallback((id: string, value: SlicerValue) => setDefinition((current) => ({ ...current, tiles: current.tiles.map((tile) => tile.id === id && tile.kind === "slicer" && tile.config ? { ...tile, config: withSlicerValue(tile.config as SlicerTileConfig, value) } : tile) })), [setDefinition]);
  const select = useCallback((filter: ActiveFilter, additive: boolean) => setSelections((current) => toggleSelection(current, filter, additive)), []);
  const removeFilter = (filter: ActiveFilter) => {
    if (definition.tiles.some((tile) => tile.id === filter.origin && tile.kind === "slicer")) setSlicerValue(filter.origin, null);
    else setSelections((current) => current.filter((item) => item !== filter));
  };
  // Clear all: every click selection and every slicer's value.
  const clearFilters = () => { setSelections([]); setDefinition((current) => ({ ...current, tiles: current.tiles.map((tile) => tile.kind === "slicer" && tile.config ? { ...tile, config: withSlicerValue(tile.config as SlicerTileConfig, null) } : tile) })); };
  const filterContext = useMemo<DashboardFilterContext>(() => ({ filters: activeFilters, schema: schema ?? [], select, crossFilter, onDrill, orderByCount, setSlicerValue }), [activeFilters, schema, select, crossFilter, onDrill, orderByCount, setSlicerValue]);
  return { setSelections, activeFilters, crossFilter, filterContext, removeFilter, clearFilters };
}

function DashboardProviders({ filterContext, reloadToken, schemaAnswered, children }: { filterContext: DashboardFilterContext; reloadToken: number; schemaAnswered: boolean; children: ReactNode }) {
  return <DashboardFilters.Provider value={filterContext}><DashboardReload.Provider value={reloadToken}><DashboardSchemaAnswered.Provider value={schemaAnswered}>{children}</DashboardSchemaAnswered.Provider></DashboardReload.Provider></DashboardFilters.Provider>;
}

/** Every filter that applies, each removable and named by the tile it came from, then Clear all. */
function DashboardFilterBar({ filtering, schema, tiles }: { filtering: DashboardFiltering; schema: readonly SchemaTable[] | null; tiles: readonly DashboardTile[] }) {
  const { activeFilters, removeFilter, clearFilters } = filtering;
  const originName = (origin: string) => { const tile = tiles.find((item) => item.id === origin); return tile ? (tile.kind === "slicer" ? `${tile.title} slicer` : tile.title) : ""; };
  return <section className="bifrost-dashboard-filters" aria-label="Dashboard filters">
    <h3>Filters</h3>
    {activeFilters.length === 0
      ? <p role="status">None: every tile shows all its rows.</p>
      : <><p role="status" className="bifrost-sr-only">{activeFilters.length === 1 ? "1 filter applies" : `${activeFilters.length} filters apply`}</p><ul>{activeFilters.map((filter, index) => { const text = describeFilter(filter, schema ?? undefined); return <li key={`${filter.origin}-${index}`}><span>{text}</span><span className="bifrost-dashboard-filters__origin">from {originName(filter.origin)}</span><button type="button" aria-label={`Remove filter ${text}`} onClick={() => removeFilter(filter)}>×</button></li>; })}</ul></>}
    <button type="button" disabled={activeFilters.length === 0} onClick={clearFilters}>Clear all filters</button>
  </section>;
}

const NO_SAVED_OBJECTS = new Map<string, SavedObject>();
const NO_SAVED_QUERIES = new Map<string, SavedObject[]>();
const ignore = () => {};

/**
 * A dashboard shown read-only inside another pane (the Assistant's dashboard
 * card): the Dashboards pane's own tiles, filter context and cross-filter,
 * with no list, toolbar or edit controls. Slicer values and click selections
 * live here and are never saved. `label` names the region.
 */
export function EmbeddedDashboard({ fetcher, definition: initial, label, onDrill, onOpenTable }: { fetcher: GraphQLFetcher; definition: DashboardDefinition; label: string; onDrill?: (table: string, filters: ChartDrillFilter[]) => void; onOpenTable?: (table: string) => void }) {
  const [definition, setDefinition] = useState(initial);
  useEffect(() => setDefinition(initial), [initial]);
  const { schema, schemaError } = useDashboardSchema(fetcher);
  const filtering = useDashboardFilters(fetcher, definition, setDefinition, schema, onDrill);
  return <DashboardProviders filterContext={filtering.filterContext} reloadToken={0} schemaAnswered={schema !== null || schemaError !== null}>
    <section className="bifrost-dashboard-embedded" aria-label={label}>
      <DashboardFilterBar filtering={filtering} schema={schema} tiles={definition.tiles} />
      <div className="bifrost-dashboard-grid" style={{ "--dashboard-columns": definition.grid.cols } as CSSProperties} role="group" aria-label={`${label} tiles`}>
        {definition.tiles.map((tile) => <DashboardTileView key={tile.id} tile={tile} savedById={NO_SAVED_OBJECTS} schema={schema} fetcher={fetcher} editMode={false} savedCharts={[]} savedQueriesByTable={NO_SAVED_QUERIES} focusTable={false} onFocused={ignore} onConfig={ignore} onBind={ignore} onRetarget={ignore} onMove={ignore} onResize={ignore} onShrink={ignore} onRemove={ignore} onOpenTable={onOpenTable} />)}
      </div>
    </section>
  </DashboardProviders>;
}

function DashboardTileView({ tile, savedById, schema, fetcher, editMode, savedCharts, savedQueriesByTable, focusTable, onFocused, onConfig, onBind, onRetarget, onMove, onResize, onShrink, onRemove, onOpenTable }: { tile: DashboardTile; savedById: Map<string, SavedObject>; schema: readonly SchemaTable[] | null; fetcher: GraphQLFetcher; editMode: boolean; savedCharts: SavedObject[]; savedQueriesByTable: Map<string, SavedObject[]>; focusTable: boolean; onFocused: () => void; onConfig: (id: string, config: SlicerTileConfig) => void; onBind: (tile: DashboardTile, ref: string, shown: string | undefined) => void; onRetarget: (id: string, table: string) => void; onMove: (id: string, target: DashboardLayout) => void; onResize: (id: string) => void; onShrink: (id: string) => void; onRemove: (id: string) => void; onOpenTable?: (table: string) => void }) {
  const [dragged, setDragged] = useState<string | null>(null);
  // Memoised on the tile and the saved-object map: resolveTile builds a fresh
  // config object, and a fresh config re-runs the tile's request effect. During
  // render it refetched every saved-query tile on each dashboard-name keystroke.
  const resolved = useMemo(() => resolveTile(tile, savedById, schema), [tile, savedById, schema]);
  const shown = shownTable(tile, resolved);
  const tablePicker = useRef<HTMLSelectElement>(null);
  useEffect(() => { if (focusTable && editMode && tablePicker.current) { tablePicker.current.focus(); onFocused(); } }, [focusTable, editMode, onFocused]);
  // A chart binds to saved charts; a count or table tile to the saved
  // single-table queries (the Query Builder's saved views) on its table.
  const bindable = tile.kind === "chart" ? savedCharts : tile.kind === "slicer" ? [] : (shown ? savedQueriesByTable.get(shown) ?? [] : []);
  const { filters, schema: tables } = useContext(DashboardFilters);
  // The dashboard's filters as they reach this tile, as text: an unchanged filter is the same key, so the tile does not re-query.
  const context = useMemo(() => shown ? filtersForTable(shown, filters, tables, tile.id) : { filter: undefined, unaffected: [] as ActiveFilter[] }, [shown, filters, tables, tile.id]);
  const contextKey = filterKey(context.filter);
  const savedLabel = tile.kind === "chart" ? "Saved chart" : "Saved query";
  const style = { gridColumn: `${tile.layout.x + 1} / span ${tile.layout.w}`, gridRow: `${tile.layout.y + 1} / span ${tile.layout.h}` };
  return <article className="bifrost-dashboard-tile" style={style} draggable={editMode} onDragStart={(event) => { event.dataTransfer.setData("text/plain", tile.id); setDragged(tile.id); }} onDragEnd={() => setDragged(null)} onDragOver={(event) => { if (editMode) event.preventDefault(); }} onDrop={(event) => { event.preventDefault(); const id = event.dataTransfer.getData("text/plain") || dragged; if (editMode && id && id !== tile.id) onMove(id, tile.layout); }} aria-label={`${tile.title} tile`}>
    {/* Title and controls share one wrapping header row, and the content gets
        the rest of the tile: the controls used to float absolutely over the
        title ("Chart tiBuilt-in config"), the resize glyph sat on "Remove", and
        content taller than the tile was clipped (R1-11). */}
    <header className="bifrost-dashboard-tile__header"><h3 title={tile.title}>{tile.title}</h3>{editMode && <div className="bifrost-dashboard-tile__controls">{schema && schema.length > 0 && <select ref={tablePicker} aria-label={`Table for ${tile.title}`} value={shown ?? ""} onChange={(event) => onRetarget(tile.id, event.target.value)}>{!schema.some((table) => table.graphQlName === shown) && <option value="" disabled>Choose a table</option>}{schema.map((table) => <option key={`${table.schema}.${table.dbName}`} value={table.graphQlName}>{table.label}</option>)}</select>}{(tile.kind === "chart" || bindable.length > 0 || tile.ref) && <select aria-label={`${savedLabel} for ${tile.title}`} value={tile.ref ?? ""} onChange={(event) => onBind(tile, event.target.value, shown)}><option value="">{tile.kind === "chart" ? "Built-in config" : "All rows"}</option>{tile.ref && !bindable.some((object) => object.id === tile.ref) && <option value={tile.ref}>{savedById.get(tile.ref)?.name ?? tile.ref}</option>}{bindable.map((object) => <option key={object.id} value={object.id}>{object.name}</option>)}</select>}{tile.kind === "slicer" && "kind" in resolved && resolved.kind === "slicer" && <SlicerControls config={resolved.config} title={tile.title} table={schema?.find((item) => item.graphQlName === shown)} onChange={(config) => onConfig(tile.id, config)} />}<span className="bifrost-dashboard-drag" role="img" aria-label={`Drag ${tile.title}`} title="Drag tile">⠿</span><button type="button" aria-label={`Remove ${tile.title}`} onClick={() => onRemove(tile.id)}>Remove</button><button type="button" className="bifrost-dashboard-resize" aria-label={`Shrink ${tile.title}`} title="Make smaller" disabled={shrunk(tile.kind, tile.layout).w === tile.layout.w && shrunk(tile.kind, tile.layout).h === tile.layout.h} onClick={() => onShrink(tile.id)}>↖</button><button type="button" className="bifrost-dashboard-resize" aria-label={`Resize ${tile.title}`} title="Make larger" onClick={() => onResize(tile.id)}>↘</button></div>}
      {context.unaffected.length > 0 && tile.kind !== "slicer" && <p className="bifrost-dashboard-chip" title="No many-to-one link from this tile's table reaches the filtered table, so these filters do not apply to it.">Not affected by: {[...new Set(context.unaffected.map((filter) => paneColumnLabel(tables.find((item) => item.graphQlName === filter.target.table), filter.target.column)))].join(", ")}</p>}</header>
    <div className="bifrost-dashboard-tile__body">{"error" in resolved ? <p className="bifrost-dashboard-error" role="alert">{resolved.error}</p> : "pending" in resolved ? <p>{resolved.pending}</p> : resolved.kind === "chart" ? <ChartTile id={tile.id} title={tile.title} fetcher={fetcher} definition={resolved.config} refreshSeconds={tile.refreshSeconds} contextKey={contextKey} table={schema?.find((item) => item.graphQlName === resolved.config.source.table)} /> : resolved.kind === "count" ? <CountTile fetcher={fetcher} config={resolved.config} refreshSeconds={tile.refreshSeconds} contextKey={contextKey} /> : resolved.kind === "slicer" ? <SlicerBody id={tile.id} fetcher={fetcher} config={resolved.config} contextKey={contextKey} table={schema?.find((item) => item.graphQlName === resolved.config.target.table)} /> : <TableTile fetcher={fetcher} config={resolved.config} refreshSeconds={tile.refreshSeconds} contextKey={contextKey} onOpenTable={onOpenTable} table={schema?.find((item) => item.graphQlName === resolved.config.table)} />}</div>
  </article>;
}

/** Bumped by the pane's Refresh: every tile re-runs its request. */
const DashboardReload = createContext(0);
/**
 * Whether the schema has answered. Tiles wait for it: chart and table tiles
 * name a foreign key by its linked row's label, which the schema says how to
 * read, and a tile run before it would run again once it arrived.
 */
const DashboardSchemaAnswered = createContext(true);

/** The dashboard's filter context, as tiles read it and change it. */
interface DashboardFilterContext {
  filters: readonly ActiveFilter[];
  schema: readonly SchemaTable[];
  /** A click selection: replace the tile's, or with `additive` add to it. */
  select: (filter: ActiveFilter, additive: boolean) => void;
  /** A click on a visual filters the other tiles; off, it opens the rows behind it. */
  crossFilter: boolean;
  onDrill?: (table: string, filters: ChartDrillFilter[]) => void;
  /** The server can order groups by a measure: a dropdown slicer lists the most frequent values first. */
  orderByCount: boolean;
  setSlicerValue: (id: string, value: SlicerValue) => void;
}
const DashboardFilters = createContext<DashboardFilterContext>({ filters: [], schema: [], select: () => {}, crossFilter: true, orderByCount: false, setSlicerValue: () => {} });

/** The context filter a tile runs under, back from its key. */
const contextOf = (contextKey: string) => contextKey ? JSON.parse(contextKey) as Record<string, unknown> : undefined;

/** A tile's own filter ANDed with the context's, with the filter type the table's input has. */
function withContext<T extends { filter?: Record<string, unknown>; filterType?: string }>(config: T, table: string, contextKey: string): T {
  const context = contextOf(contextKey);
  if (!context) return config;
  return { ...config, filter: andFilters(config.filter, context), filterType: config.filterType ?? tableFilterTypeName(table) };
}

/**
 * Runs a tile's request, and again on Refresh, on its refresh timer, and
 * whenever `run` changes. A change after the first run (a new filter context)
 * waits 150 ms, so a burst of slicer changes sends one query per tile.
 */
export function useTileRequest<T>(run: () => Promise<T>, refreshSeconds?: number): { value: T | null; error: string | null } {
  const [state, setState] = useState<{ value: T | null; error: string | null }>({ value: null, error: null });
  const reloadToken = useContext(DashboardReload);
  const schemaAnswered = useContext(DashboardSchemaAnswered);
  const ran = useRef(false);
  useEffect(() => {
    if (!schemaAnswered) return;
    let live = true;
    // The latest request this effect run sent is the one shown: a slow refresh answering after a
    // later one replaced newer data with older.
    let sent = 0;
    // Promise.resolve().then(run): a request builder that throws synchronously
    // (an invalid table name, a chart with no dimension) becomes this tile's
    // error instead of escaping the effect and unmounting the whole app.
    const request = () => {
      const mine = ++sent;
      const current = () => live && mine === sent;
      void Promise.resolve().then(run).then((value) => current() && setState({ value, error: null })).catch((reason) => current() && setState({ value: null, error: reason instanceof Error ? reason.message : String(reason) }));
    };
    const delay = ran.current ? window.setTimeout(request, 150) : (request(), undefined);
    ran.current = true;
    const timer = refreshSeconds ? window.setInterval(request, refreshSeconds * 1000) : undefined;
    return () => { live = false; if (delay) window.clearTimeout(delay); if (timer) window.clearInterval(timer); };
  }, [run, refreshSeconds, reloadToken, schemaAnswered]);
  return state;
}

/** A selected value as a click selection: the op and values of the point's filter. */
function selectionOf(filter: ChartDrillFilter, table: string, label: string, origin: string): ActiveFilter {
  const op = filter.operator as ActiveFilter["op"];
  const values = op === "_between" ? [...filter.value as unknown[]] : [filter.value];
  return { target: { table, column: filter.column }, op, values, labels: op === "_between" ? [label, label] : [label], origin };
}

/** Grid filters for the context filters on `table` itself (a link filter has no grid column). */
function gridFiltersFor(filters: readonly ActiveFilter[], table: string, self: string): ChartDrillFilter[] {
  return filters.filter((filter) => filter.target.table === table && filter.origin !== self).map((filter) => {
    const input = columnFilter(filter)[filter.target.column] as Record<string, unknown>;
    return { column: filter.target.column, operator: filter.op, value: input[filter.op] };
  });
}

function ChartTile({ id, title, fetcher, definition, refreshSeconds, contextKey, table }: { id: string; title: string; fetcher: GraphQLFetcher; definition: ChartDefinition; refreshSeconds?: number; contextKey: string; table?: PaneTable }) {
  const { filters, select, crossFilter, onDrill } = useContext(DashboardFilters);
  // Drill state is the tile's own: a drill never filters the other tiles (Power BI's default).
  const [path, setPath] = useDrillPath(definition);
  const [drillMode, setDrillMode] = useState(false);
  const [showData, setShowData] = useState(false);
  // Ctrl/Cmd held on the click a visual reports (visuals pass only the filter).
  const additive = useRef(false);
  const shown = useMemo(() => { const drilled = drilledDefinition(definition, path); return { ...drilled, source: withContext(drilled.source, drilled.source.table, contextKey) }; }, [definition, path, contextKey]);
  // The Charts pane's runner: a tile names a foreign-key category by its linked row's label, as the pane does.
  const request = useMemo(() => () => runChart(fetcher, shown, table), [fetcher, shown, table]);
  const { value, error } = useTileRequest<ChartData>(request, refreshSeconds);
  const tableName = definition.source.table;
  const levels = drillLevels(definition);
  const level = currentLevel(definition, path);
  const drillable = !!level && canDrillDown(definition, path);
  const column = (name: string | undefined) => table?.columns.find((item) => item.graphQlName === name);
  const filterOf = (point: Parameters<typeof pointFilter>[1]) => level ? pointFilter(level, point, column(level.column)) : undefined;
  const drillInto = (point: Parameters<typeof pointFilter>[1]) => { const filter = filterOf(point); if (filter) setPath([...path, { label: point.category, filter }]); };
  const showRows = onDrill ? (marks: ChartDrillFilter[]) => onDrill(tableName, [...gridFiltersFor(filters, tableName, id), ...drillThroughFilters(path, marks)]) : undefined;
  const choose = (point: Parameters<typeof pointFilter>[1], add: boolean) => { const filter = filterOf(point); if (filter) select(selectionOf(filter, tableName, point.category, id), add); };
  // A click drills down in drill mode, filters the dashboard when cross-filtering is on, else opens the rows.
  const onMark = (marks: ChartDrillFilter[]) => {
    const point = value && marks[0] ? pointForDrill(value, marks[0]) : undefined;
    if (drillMode && drillable) { if (point) drillInto(point); return; }
    if (crossFilter && point) { choose(point, additive.current); return; }
    if (crossFilter && marks[0]) { select(selectionOf(marks[0], tableName, groupKeyLabel(marks[0].operator === "_null" ? null : marks[0].value), id), additive.current); return; }
    showRows?.(marks);
  };
  const selection = filters.filter((filter) => filter.origin === id);
  const drillAction: ChartRowAction = { name: "Drill down", describe: (point) => `Drill down into ${pointSpokenName(point)}`, run: (point) => drillInto(point) };
  const filterAction: ChartRowAction = {
    name: "Filter", describe: (point) => `Filter the dashboard by ${pointSpokenName(point)}`,
    pressed: (point) => { const filter = filterOf(point); return !!filter && filter.operator !== "_between" && isSelected(filters, id, filter.column, filter.value); },
    run: (point, event) => choose(point, event.ctrlKey || event.metaKey),
  };
  const actions: ChartRowAction[] = [
    ...(drillable ? [drillAction] : []),
    ...(crossFilter && level ? [filterAction] : []),
  ];
  const columns = chartGroupFieldsOf(shown);
  return <div className="bifrost-dashboard-chart" onClickCapture={(event) => { additive.current = event.ctrlKey || event.metaKey; }}>
    <div className="bifrost-dashboard-chart__bar">
      {levels.length > 1 && <DrillBreadcrumb levels={levels} path={path} table={table} onPath={setPath} label={`Drill levels of ${title}`} />}
      {drillable && crossFilter && <button type="button" aria-pressed={drillMode} title="When on, a click on a mark drills down instead of filtering the dashboard" onClick={() => setDrillMode((on) => !on)}>Drill on click</button>}
      <button type="button" aria-pressed={showData} aria-label={`Data for ${title}`} onClick={() => setShowData((on) => !on)}>Data</button>
      {selection.map((filter, index) => <span key={index} className="bifrost-dashboard-chip">Selected: {filter.labels.join(", ")}<button type="button" aria-label={`Clear the selection in ${title}`} onClick={() => select(filter, false)}>×</button></span>)}
    </div>
    {error ? <p className="bifrost-dashboard-error" role="alert">Chart failed: {error}</p>
      : !value ? <p>Loading chart…</p>
      : <>
        <ChartPreview type={definition.chartType} data={value} measures={shown.measures} dimensions={columns} definition={shown} onDrill={onMark} fill />
        {showData && <ChartDataTable data={value} measures={shown.measures} dimensions={columns} caption={title} onDrill={showRows} actions={actions} />}
      </>}
  </div>;
}

const chartGroupFieldsOf = (definition: ChartDefinition) => chartGroupFields(definition).map((field) => field.column);

// `<table>Aggregate` returns a list; with no groupBy it is one row holding the count.
function CountTile({ fetcher, config: own, refreshSeconds, contextKey }: { fetcher: GraphQLFetcher; config: CountTileConfig; refreshSeconds?: number; contextKey: string }) {
  const config = useMemo(() => withContext(own, own.table, contextKey), [own, contextKey]);
  const request = useMemo(() => () => { assertDashboardName(config.table, "table"); if (config.filter && !config.filterType) throw new Error("Count filter is missing its schema-derived type."); if (config.filterType) assertDashboardName(config.filterType, "filter type"); const declaration = config.filter ? `($filter: ${config.filterType})` : ""; const argument = config.filter ? "(filter: $filter)" : ""; return fetcher.query<Record<string, Array<{ _count?: number }>>>(`query DashboardCount${declaration} { ${config.table}Aggregate${argument} { _count } }`, config.filter ? { filter: config.filter } : {}).then((data) => Number(data[`${config.table}Aggregate`]?.[0]?._count ?? 0)); }, [fetcher, config]);
  const { value, error } = useTileRequest<number>(request, refreshSeconds);
  if (error) return <p className="bifrost-dashboard-error" role="alert">Count failed: {error}</p>;
  return <div className="bifrost-dashboard-count-card" role="group" aria-label={config.label ?? humanizeTableName(config.table)}><p className="bifrost-dashboard-count">{value == null ? "…" : formatNumberForDisplay(value)}</p>{config.label && <p className="bifrost-dashboard-count__label">{config.label}</p>}</div>;
}

/**
 * A table root field is paged: `<table>(limit, offset) { total data { ... } }`.
 * Selecting the columns straight under it asked the paged type for fields it
 * does not have, so every Table tile failed with "Cannot query field 'x' on
 * type '<table>_paged'" (UI-032). `total` says how many rows match, so a
 * tile that shows fewer says so.
 */
export function buildTableTileQuery(table: string, columns: readonly string[], declaration = "", argument = "", links: readonly string[] = []): string {
  return `query DashboardTable($limit: Int!, $offset: Int!${declaration}) { ${table}(limit: $limit, offset: $offset${argument}) { total data { ${[...columns, ...links].join(" ")} } } }`;
}

/** The note under a table tile that shows only some of its rows, or null when it shows them all. */
export function tableTileNote(shown: number, total: number | null | undefined): string | null {
  return typeof total === "number" && total > shown ? `Showing ${formatNumberForDisplay(shown)} of ${formatNumberForDisplay(total)} rows.` : null;
}

function TableTile({ fetcher, config: own, refreshSeconds, contextKey, onOpenTable, table }: { fetcher: GraphQLFetcher; config: TableTileConfig; refreshSeconds?: number; contextKey: string; onOpenTable?: (table: string) => void; table?: PaneTable }) {
  const config = useMemo(() => withContext(own, own.table, contextKey), [own, contextKey]);
  const columns = config.columns;
  const request = useMemo(() => () => { if (columns.length === 0) throw new Error("Table tile has no columns to show."); assertDashboardName(config.table, "table"); columns.forEach((column) => assertDashboardName(column, "table field")); if (config.filter && !config.filterType) throw new Error("Table filter is missing its schema-derived type."); if (config.filterType) assertDashboardName(config.filterType, "filter type"); const declaration = config.filter ? `, $filter: ${config.filterType}` : ""; const argument = config.filter ? ", filter: $filter" : ""; return fetcher.query<Record<string, { total?: number | null; data?: Record<string, unknown>[] }>>(buildTableTileQuery(config.table, columns, declaration, argument, foreignLinkFields(foreignLinkSelections(columns, table?.foreignLabels))), { limit: Math.min(Math.max(config.limit ?? 10, 1), 100), offset: 0, ...(config.filter ? { filter: config.filter } : {}) }).then((data) => ({ rows: data[config.table]?.data ?? [], total: data[config.table]?.total ?? null })); }, [fetcher, config, columns, table]);
  const { value, error } = useTileRequest<{ rows: Record<string, unknown>[]; total: number | null }>(request, refreshSeconds);
  if (error) return <p className="bifrost-dashboard-error" role="alert">Table failed: {error}</p>;
  if (!value) return <p>Loading table…</p>;
  // A tile showing 25 of 30 rows said nothing about the other 5.
  const note = tableTileNote(value.rows.length, value.total);
  return <><table className="bifrost-dashboard-table"><thead><tr>{columns.map((column) => <th key={column}>{paneColumnLabel(table, column)}</th>)}</tr></thead><tbody>{value.rows.map((row, index) => <tr key={index}>{columns.map((column) => <td key={column}>{paneCellText(row, column, table?.foreignLabels)}</td>)}</tr>)}</tbody></table>{note && <p className="bifrost-dashboard-table__note" role="status">{note}</p>}{onOpenTable && <button type="button" onClick={() => onOpenTable(config.table)}>Open full grid</button>}</>;
}

/** A slicer tile's control, its values listed under the dashboard's other filters. */
function SlicerBody({ id, fetcher, config, contextKey, table }: { id: string; fetcher: GraphQLFetcher; config: SlicerTileConfig; contextKey: string; table?: PaneTable }) {
  const { orderByCount, setSlicerValue } = useContext(DashboardFilters);
  const onChange = useCallback((value: SlicerValue) => setSlicerValue(id, value), [id, setSlicerValue]);
  const contextFilter = useMemo(() => contextOf(contextKey), [contextKey]);
  return <SlicerTile fetcher={fetcher} config={config} table={table} contextFilter={contextFilter} orderByCount={orderByCount} onChange={onChange} />;
}

const CONTROL_LABEL: Record<SlicerControl, string> = { "date-range": "Date range", dropdown: "Dropdown", search: "Search" };

/** Edit mode: the column a slicer filters and its control. Changing either clears its value. */
function SlicerControls({ config, title, table, onChange }: { config: SlicerTileConfig; title: string; table?: PaneTable; onChange: (config: SlicerTileConfig) => void }) {
  const column = table?.columns.find((item) => item.graphQlName === config.target.column);
  const controls = SLICER_CONTROLS.filter((control) => control !== "date-range" || isTemporalColumn(column));
  return <>
    <select aria-label={`Column for ${title}`} value={config.target.column} onChange={(event) => { const next = table?.columns.find((item) => item.graphQlName === event.target.value); onChange({ target: { table: config.target.table, column: event.target.value }, control: isTemporalColumn(next) ? "date-range" : config.control === "date-range" ? "dropdown" : config.control }); }}>{table?.columns.map((item) => <option key={item.graphQlName} value={item.graphQlName}>{item.label}</option>)}</select>
    <select aria-label={`Control for ${title}`} value={config.control} onChange={(event) => onChange({ target: config.target, control: event.target.value as SlicerControl })}>{controls.map((control) => <option key={control} value={control}>{CONTROL_LABEL[control]}</option>)}</select>
  </>;
}
