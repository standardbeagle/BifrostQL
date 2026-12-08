import { createContext, useContext, useEffect, useMemo, useState, type CSSProperties } from "react";
import type { GraphQLFetcher, SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { ChartPreview } from "../charts/ChartPane";
import { buildChartAggregateQuery, mapChartData, measureLabel, parseChartDefinition, type ChartData, type ChartDefinition } from "../charts/chart-model";
import { PANE_SCHEMA_QUERY, paneColumnLabel, toPaneTables, type PaneTable } from "../lib/pane-schema";
import { toFilter } from "../designer/designer-state";
import { parseQueryDefinition } from "../designer/saved-query";
import { resolveDesignerSource } from "../lib/visual-filter";
import { assertDashboardName, blankDashboard, type CountTileConfig, type DashboardDefinition, type DashboardLayout, type DashboardTile, type TableTileConfig } from "./dashboard-model";
import { openChart } from "../charts/chart-store";
import { dashboardStore, DASHBOARD_SAVED_OBJECT_TYPE, openDashboard, saveDashboard } from "./dashboard-store";
import "./dashboard.css";
import { usePaneReturn } from "../PaneDeck";
import { useDialogs } from "../lib/dialogs";
import { chooseSaveSlot, findNameClash } from "../lib/saved-names";
import { randomUuid, humanizeTableName, formatCellForDisplay, formatNumberForDisplay } from "@bifrostql/react";

type ResolvedTile = { kind: "chart"; config: ChartDefinition } | { kind: "count"; config: CountTileConfig } | { kind: "table"; config: TableTileConfig } | { error: string } | { pending: string };
type SchemaTable = PaneTable;

const TEMPORAL = /date|time/i;
const BOOLEAN = /bool|^bit$/i;
const TEXT = /char|text|string|enum|clob/i;

/**
 * The column a new chart tile groups by. The first column was the default:
 * usually the key (one bar per row) or a timestamp. A chart reads best on a
 * repeated value, so the order is: a yes/no column, a date or time (charted
 * by period, see bucketTimePoints), a text column, then any column that is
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
export function newDashboardTile(kind: DashboardTile["kind"], table: PaneTable, ordinal: number, cols: number, id: string): DashboardTile {
  const fields = table.columns.map((column) => column.graphQlName);
  const layout = { x: (ordinal * 3) % cols, y: Math.floor(ordinal / 4) * 4, w: kind === "table" ? 6 : 3, h: kind === "chart" ? 6 : 4 };
  if (kind === "chart") {
    const dimension = chartDimensionFor(table);
    const measures = [{ op: "count" as const }];
    const by = dimension ? ` by ${paneColumnLabel(table, dimension)}` : "";
    return { id, kind, layout, title: `${measureLabel(measures[0])} of ${table.label}${by}`, config: { kind: "bifrost.chart", version: 1, source: { kind: "table", table: table.graphQlName }, dimensions: dimension ? [dimension] : [], measures, chartType: "bar" } };
  }
  if (kind === "count") return { id, kind, layout, title: `Count of ${table.label}`, config: { table: table.graphQlName, label: `${table.label} rows` } };
  return { id, kind, layout, title: table.label, config: { table: table.graphQlName, columns: fields.slice(0, 4), limit: 10 } };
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
  if (tile.kind === "chart") {
    const chart = parseChartDefinition(tile.config);
    return chart ? { kind: "chart", config: chart } : { error: "Invalid chart tile configuration." };
  }
  const config = tile.config as CountTileConfig | TableTileConfig;
  if (typeof config.table !== "string") return { error: "Invalid tile configuration." };
  return tile.kind === "count" ? { kind: "count", config: config as CountTileConfig } : { kind: "table", config: config as TableTileConfig };
}

export function DashboardPane({ fetcher, store = dashboardStore, onOpenTable }: { fetcher: GraphQLFetcher; store?: SavedObjectsClient; onOpenTable?: (table: string) => void }) {
  const [objects, setObjects] = useState<SavedObject[]>([]);
  const [active, setActive] = useState<SavedObject | null>(null);
  const [definition, setDefinition] = useState<DashboardDefinition>(blankDashboard);
  const [name, setName] = useState("Untitled dashboard");
  const [editMode, setEditMode] = useState(true);
  const [reloadToken, setReloadToken] = useState(0);
  const [error, setError] = useState<string | null>(null);
  // null until _dbSchema answers: new tiles are seeded from it, so the add
  // buttons stay disabled until then rather than minting a tile with table "".
  const [schema, setSchema] = useState<SchemaTable[] | null>(null);
  const [schemaError, setSchemaError] = useState<string | null>(null);
  const { confirm, dialogs } = useDialogs();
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
  useEffect(() => {
    let live = true;
    setSchema(null); setSchemaError(null);
    fetcher.query<{ _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY)
      .then((result) => { if (live) setSchema(toPaneTables(result._dbSchema ?? [])); })
      .catch((reason) => { if (live) setSchemaError(reason instanceof Error ? reason.message : String(reason)); });
    return () => { live = false; };
  }, [fetcher]);
  const canAddTiles = schema !== null && schema.length > 0;
  const open = (object: SavedObject) => {
    const parsed = openDashboard(object);
    if (!parsed) return;
    setActive(object); setDefinition(parsed); setName(object.name); setEditMode(false); setError(null);
  };
  const save = async () => {
    try {
      const dashboardName = name || "Untitled dashboard";
      const choice = await chooseSaveSlot({ objects: dashboards, name: dashboardName, active, noun: "dashboard", confirm });
      if ("cancelled" in choice) return;
      if ("refused" in choice) { setError(choice.refused); return; }
      const object = await saveDashboard(store, { ...choice.slot, name: dashboardName, definition });
      setActive(object); setName(object.name); await reload();
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const rename = async () => {
    if (!active) return;
    const dashboardName = name || "Untitled dashboard";
    const clash = findNameClash(dashboards, dashboardName, active.id);
    if (clash) { setError(`Another dashboard is already named "${clash.name}". Choose a different name.`); return; }
    try { const object = await saveDashboard(store, { ...active, name: dashboardName, definition }); setActive(object); await reload(); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const removeDashboard = async () => {
    if (!active) return;
    // Every other pane confirms a delete; this one removed the dashboard on the click.
    if (!(await confirm({ title: "Delete dashboard?", description: `Delete the saved dashboard "${active.name}"? Its tiles go with it; saved charts it shows are kept. This cannot be undone.`, confirmLabel: "Delete", destructive: true }))) return;
    try { await store.remove(DASHBOARD_SAVED_OBJECT_TYPE, active.id); setActive(null); setDefinition(blankDashboard()); setName("Untitled dashboard"); await reload(); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const updateTile = (id: string, update: (tile: DashboardTile) => DashboardTile) => setDefinition((current) => ({ ...current, tiles: current.tiles.map((tile) => tile.id === id ? update(tile) : tile) }));
  const removeTile = (id: string) => setDefinition((current) => ({ ...current, tiles: current.tiles.filter((tile) => tile.id !== id) }));
  const addTile = (kind: DashboardTile["kind"]) => setDefinition((current) => {
    const table = schema?.[0];
    if (!table) return current;
    return { ...current, tiles: [...current.tiles, newDashboardTile(kind, table, current.tiles.length, current.grid.cols, randomUuid())] };
  });
  // Binding sets tile.ref (resolveTile prefers it); the tile keeps its built-in
  // config so clearing the binding falls back instead of erroring. The title
  // follows the chart name on bind — a tile named after a different chart than
  // it renders is a dashboard that lies.
  const bindChart = (id: string, ref: string) => updateTile(id, (tile) => ref
    ? { ...tile, ref, title: savedById.get(ref)?.name ?? tile.title }
    : { ...tile, ref: undefined });
  const move = (id: string, target: DashboardLayout) => updateTile(id, (tile) => ({ ...tile, layout: { ...tile.layout, x: target.x, y: target.y } }));
  const resize = (id: string) => updateTile(id, (tile) => ({ ...tile, layout: { ...tile.layout, w: Math.min(definition.grid.cols, tile.layout.w + 1), h: tile.layout.h + 1 } }));

  return <DashboardReload.Provider value={reloadToken}><section className="bifrost-dashboard-pane bifrost-controls" aria-label="Dashboards">{dialogs}
    <nav className="bifrost-dashboard-list" aria-label="Dashboards"><h2>Dashboards</h2>{editMode && <button type="button" onClick={() => { setActive(null); setDefinition(blankDashboard()); setName("Untitled dashboard"); }}>New dashboard</button>}{dashboards.map((object) => <button type="button" key={object.id} aria-pressed={active?.id === object.id} onClick={() => open(object)}>{object.name}</button>)}</nav>
    <section className="bifrost-dashboard-main" aria-label="Dashboard"><div className="bifrost-dashboard-toolbar">{editMode
      ? <><label>Name <input aria-label="Dashboard name" value={name} onChange={(event) => setName(event.target.value)} /></label><button type="button" onClick={() => void save()}>Save dashboard</button>{active && <button type="button" onClick={() => void rename()}>Rename dashboard</button>}{active && <button type="button" onClick={() => void removeDashboard()}>Delete dashboard</button>}</>
      : <h2 className="bifrost-dashboard-title">{name}</h2>}
      <button type="button" aria-pressed={editMode} onClick={() => setEditMode((value) => !value)}>{editMode ? "View dashboard" : "Edit dashboard"}</button><button type="button" aria-label="Refresh dashboard data" title="Re-run every tile over the current data" onClick={() => setReloadToken((token) => token + 1)}>Refresh</button>{editMode && <><button type="button" disabled={!canAddTiles} onClick={() => addTile("chart")}>Add chart</button><button type="button" disabled={!canAddTiles} onClick={() => addTile("count")}>Add count</button><button type="button" disabled={!canAddTiles} onClick={() => addTile("table")}>Add table</button></>}</div>
      {error && <p role="alert">{error}</p>}
      {editMode && schemaError && <p role="alert">Schema failed to load, so new tiles cannot be added: {schemaError}</p>}
      <div className="bifrost-dashboard-grid" style={{ "--dashboard-columns": definition.grid.cols } as CSSProperties} role="group" aria-label="Dashboard tile grid">
        {definition.tiles.map((tile) => <DashboardTileView key={tile.id} tile={tile} savedById={savedById} schema={schema} fetcher={fetcher} editMode={editMode} savedCharts={savedCharts} onBindChart={bindChart} onMove={move} onResize={resize} onRemove={removeTile} onOpenTable={onOpenTable} />)}
      </div>
    </section>
  </section></DashboardReload.Provider>;
}

function DashboardTileView({ tile, savedById, schema, fetcher, editMode, savedCharts, onBindChart, onMove, onResize, onRemove, onOpenTable }: { tile: DashboardTile; savedById: Map<string, SavedObject>; schema: readonly SchemaTable[] | null; fetcher: GraphQLFetcher; editMode: boolean; savedCharts: SavedObject[]; onBindChart: (id: string, ref: string) => void; onMove: (id: string, target: DashboardLayout) => void; onResize: (id: string) => void; onRemove: (id: string) => void; onOpenTable?: (table: string) => void }) {
  const [dragged, setDragged] = useState<string | null>(null);
  // Memoised on the tile and the saved-object map: resolveTile builds a fresh
  // config object, and a fresh config re-runs the tile's request effect. During
  // render it refetched every saved-query tile on each dashboard-name keystroke.
  const resolved = useMemo(() => resolveTile(tile, savedById, schema), [tile, savedById, schema]);
  const style = { gridColumn: `${tile.layout.x + 1} / span ${tile.layout.w}`, gridRow: `${tile.layout.y + 1} / span ${tile.layout.h}` };
  return <article className="bifrost-dashboard-tile" style={style} draggable={editMode} onDragStart={(event) => { event.dataTransfer.setData("text/plain", tile.id); setDragged(tile.id); }} onDragEnd={() => setDragged(null)} onDragOver={(event) => { if (editMode) event.preventDefault(); }} onDrop={(event) => { event.preventDefault(); const id = event.dataTransfer.getData("text/plain") || dragged; if (editMode && id && id !== tile.id) onMove(id, tile.layout); }} aria-label={`${tile.title} tile`}>
    {/* Title and controls share one wrapping header row, and the content gets
        the rest of the tile: the controls used to float absolutely over the
        title ("Chart tiBuilt-in config"), the resize glyph sat on "Remove", and
        content taller than the tile was clipped (R1-11). */}
    <header className="bifrost-dashboard-tile__header"><h3 title={tile.title}>{tile.title}</h3>{editMode && <div className="bifrost-dashboard-tile__controls">{tile.kind === "chart" && <select aria-label={`Saved chart for ${tile.title}`} value={tile.ref ?? ""} onChange={(event) => onBindChart(tile.id, event.target.value)}><option value="">Built-in config</option>{savedCharts.map((chart) => <option key={chart.id} value={chart.id}>{chart.name}</option>)}</select>}<span className="bifrost-dashboard-drag" role="img" aria-label={`Drag ${tile.title}`} title="Drag tile">⠿</span><button type="button" aria-label={`Remove ${tile.title}`} onClick={() => onRemove(tile.id)}>Remove</button><button type="button" className="bifrost-dashboard-resize" aria-label={`Resize ${tile.title}`} onClick={() => onResize(tile.id)}>↘</button></div>}</header>
    <div className="bifrost-dashboard-tile__body">{"error" in resolved ? <p className="bifrost-dashboard-error" role="alert">{resolved.error}</p> : "pending" in resolved ? <p>{resolved.pending}</p> : resolved.kind === "chart" ? <ChartTile fetcher={fetcher} definition={resolved.config} refreshSeconds={tile.refreshSeconds} /> : resolved.kind === "count" ? <CountTile fetcher={fetcher} config={resolved.config} refreshSeconds={tile.refreshSeconds} /> : <TableTile fetcher={fetcher} config={resolved.config} refreshSeconds={tile.refreshSeconds} onOpenTable={onOpenTable} table={schema?.find((item) => item.graphQlName === resolved.config.table)} />}</div>
  </article>;
}

/** Bumped by the pane's Refresh: every tile re-runs its request. */
const DashboardReload = createContext(0);

function useTileRequest<T>(run: () => Promise<T>, refreshSeconds?: number): { value: T | null; error: string | null } {
  const [state, setState] = useState<{ value: T | null; error: string | null }>({ value: null, error: null });
  const reloadToken = useContext(DashboardReload);
  useEffect(() => {
    let live = true;
    // Promise.resolve().then(run): a request builder that throws synchronously
    // (an invalid table name, a chart with no dimension) becomes this tile's
    // error instead of escaping the effect and unmounting the whole app.
    const request = () => { void Promise.resolve().then(run).then((value) => live && setState({ value, error: null })).catch((reason) => live && setState({ value: null, error: reason instanceof Error ? reason.message : String(reason) })); };
    request(); const timer = refreshSeconds ? window.setInterval(request, refreshSeconds * 1000) : undefined;
    return () => { live = false; if (timer) window.clearInterval(timer); };
  }, [run, refreshSeconds, reloadToken]);
  return state;
}

function ChartTile({ fetcher, definition, refreshSeconds }: { fetcher: GraphQLFetcher; definition: ChartDefinition; refreshSeconds?: number }) {
  const request = useMemo(() => () => { const built = buildChartAggregateQuery(definition); return fetcher.query<Record<string, Record<string, unknown>[]>>(built.query, built.variables).then((data) => mapChartData(data[`${definition.source.table}Aggregate`] ?? [], definition)); }, [fetcher, definition]);
  const { value, error } = useTileRequest<ChartData>(request, refreshSeconds);
  if (error) return <p className="bifrost-dashboard-error" role="alert">Chart failed: {error}</p>;
  return value ? <ChartPreview type={definition.chartType} data={value} measures={definition.measures} fill /> : <p>Loading chart…</p>;
}

// `<table>Aggregate` returns a list; with no groupBy it is one row holding the count.
function CountTile({ fetcher, config, refreshSeconds }: { fetcher: GraphQLFetcher; config: CountTileConfig; refreshSeconds?: number }) {
  const request = useMemo(() => () => { assertDashboardName(config.table, "table"); if (config.filter && !config.filterType) throw new Error("Count filter is missing its schema-derived type."); if (config.filterType) assertDashboardName(config.filterType, "filter type"); const declaration = config.filter ? `($filter: ${config.filterType})` : ""; const argument = config.filter ? "(filter: $filter)" : ""; return fetcher.query<Record<string, Array<{ _count?: number }>>>(`query DashboardCount${declaration} { ${config.table}Aggregate${argument} { _count } }`, config.filter ? { filter: config.filter } : {}).then((data) => Number(data[`${config.table}Aggregate`]?.[0]?._count ?? 0)); }, [fetcher, config]);
  const { value, error } = useTileRequest<number>(request, refreshSeconds);
  if (error) return <p className="bifrost-dashboard-error" role="alert">Count failed: {error}</p>;
  return <div className="bifrost-dashboard-count-card" role="group" aria-label={config.label ?? humanizeTableName(config.table)}><p className="bifrost-dashboard-count">{value == null ? "…" : formatNumberForDisplay(value)}</p>{config.label && <p className="bifrost-dashboard-count__label">{config.label}</p>}</div>;
}

/**
 * A table root field is paged: `<table>(limit, offset) { total data { ... } }`.
 * Selecting the columns straight under it asked the paged type for fields it
 * does not have, so every Table tile failed with "Cannot query field 'x' on
 * type '<table>_paged'" (UI-032).
 */
export function buildTableTileQuery(table: string, columns: readonly string[], declaration = "", argument = ""): string {
  return `query DashboardTable($limit: Int!, $offset: Int!${declaration}) { ${table}(limit: $limit, offset: $offset${argument}) { data { ${columns.join(" ")} } } }`;
}

function TableTile({ fetcher, config, refreshSeconds, onOpenTable, table }: { fetcher: GraphQLFetcher; config: TableTileConfig; refreshSeconds?: number; onOpenTable?: (table: string) => void; table?: PaneTable }) {
  const columns = config.columns;
  const request = useMemo(() => () => { if (columns.length === 0) throw new Error("Table tile has no columns to show."); assertDashboardName(config.table, "table"); columns.forEach((column) => assertDashboardName(column, "table field")); if (config.filter && !config.filterType) throw new Error("Table filter is missing its schema-derived type."); if (config.filterType) assertDashboardName(config.filterType, "filter type"); const declaration = config.filter ? `, $filter: ${config.filterType}` : ""; const argument = config.filter ? ", filter: $filter" : ""; return fetcher.query<Record<string, { data?: Record<string, unknown>[] }>>(buildTableTileQuery(config.table, columns, declaration, argument), { limit: Math.min(Math.max(config.limit ?? 10, 1), 100), offset: 0, ...(config.filter ? { filter: config.filter } : {}) }).then((data) => data[config.table]?.data ?? []); }, [fetcher, config, columns]);
  const { value, error } = useTileRequest<Record<string, unknown>[]>(request, refreshSeconds);
  if (error) return <p className="bifrost-dashboard-error" role="alert">Table failed: {error}</p>;
  if (!value) return <p>Loading table…</p>;
  return <><table className="bifrost-dashboard-table"><thead><tr>{columns.map((column) => <th key={column}>{paneColumnLabel(table, column)}</th>)}</tr></thead><tbody>{value.map((row, index) => <tr key={index}>{columns.map((column) => <td key={column}>{formatCellForDisplay(row[column])}</td>)}</tr>)}</tbody></table>{onOpenTable && <button type="button" onClick={() => onOpenTable(config.table)}>Open full grid</button>}</>;
}
