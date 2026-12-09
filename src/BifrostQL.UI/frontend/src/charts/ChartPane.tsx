import { useEffect, useMemo, useState, type ReactElement } from "react";
import type { GraphQLFetcher } from "@standardbeagle/edit-db";
import { Area, AreaChart, Bar, BarChart, CartesianGrid, Legend, Line, LineChart, Pie, PieChart, ResponsiveContainer, Sankey, Tooltip, XAxis, YAxis } from "recharts";
import { buildChartAggregateQuery, chartDefinitionProblem, drillFilter, mapChartData, measureKey, measureLabel, type ChartData, type ChartDefinition, type ChartDrillFilter, type ChartMeasure, type ChartType } from "./chart-model";
import { CATEGORY_TICK_FONT_PX, categoryAxisLayout, shortenLabel } from "./chart-axis";
import { chartStore, CHART_SAVED_OBJECT_TYPE, openChart, saveChart } from "./chart-store";
import type { SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { formatNumberForDisplay } from "@bifrostql/react";
import { usePaneReturn } from "../PaneDeck";
import { useDialogs } from "../lib/dialogs";
import { chooseSaveSlot } from "../lib/saved-names";
import { PANE_SCHEMA_QUERY, resolveForeignLabels, toPaneTables, type PaneColumn, type PaneTable } from "../lib/pane-schema";

/** Axis ticks and tooltips show measures through the shared number formatter. */
const showNumber = (value: unknown): string => formatNumberForDisplay(value) ?? String(value);

const palette = ["var(--accent-action)", "var(--accent-success)", "var(--accent-warning)", "var(--text-secondary)"];
/**
 * Run a chart's aggregate and map it, with its foreign-key dimensions named by
 * their linked rows' labels (a bar per customer reads "Ada Lovelace", not
 * `7`), as the grid names them. One runner for the Charts pane and a
 * dashboard's chart tile.
 */
export async function runChart(fetcher: GraphQLFetcher, definition: ChartDefinition, table: Pick<PaneTable, "foreignLabels"> | undefined): Promise<ChartData> {
  const { query, variables } = buildChartAggregateQuery(definition);
  const result = await fetcher.query<Record<string, Record<string, unknown>[]>>(query, variables);
  const rows = result[`${definition.source.table}Aggregate`] ?? [];
  const labels = await resolveForeignLabels(fetcher, table, definition.chartType === "sankey" ? definition.dimensions.slice(0, 2) : definition.dimensions.slice(0, 1), (column) => rows.map((row) => row[column]));
  return mapChartData(rows, definition, labels);
}

const emptyDefinition = (table: string): ChartDefinition => ({ kind: "bifrost.chart", version: 1, source: { kind: "table", table }, dimensions: [], measures: [{ op: "count" }], chartType: "bar", limit: 100 });

export function ChartPane({ fetcher, initialDefinition, onInitialDefinitionConsumed, onDrill, store = chartStore }: { fetcher: GraphQLFetcher; initialDefinition?: ChartDefinition | null; onInitialDefinitionConsumed?: () => void; onDrill?: (table: string, filters: ChartDrillFilter[]) => void; store?: SavedObjectsClient }) {
  const [definition, setDefinition] = useState<ChartDefinition>(() => initialDefinition ?? emptyDefinition(""));
  const [tables, setTables] = useState<PaneTable[]>([]);
  const [savedCharts, setSavedCharts] = useState<SavedObject[]>([]);
  const [chartName, setChartName] = useState("Untitled chart");
  // The saved chart being edited: re-saving updates it (same id + version)
  // instead of minting a duplicate. Null for a chart not saved yet.
  const [activeChart, setActiveChart] = useState<SavedObject | null>(null);
  const [data, setData] = useState<ChartData | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Bumped by Refresh: the chart re-runs its aggregate over data changed elsewhere.
  const [reloadToken, setReloadToken] = useState(0);
  const [status, setStatus] = useState<string | null>(null);
  const { confirm, dialogs } = useDialogs();
  // What the chart still needs; while it needs anything there is no preview.
  const problem = chartDefinitionProblem(definition);
  const columns = useMemo(() => definition.dimensions, [definition.dimensions]);
  const selectedTable = tables.find((table) => table.graphQlName === definition.source.table);
  // Pickers show column labels (R2-12's sibling: they listed raw GraphQL names);
  // the chart definition keeps the GraphQL names.
  const fail = (reason: unknown) => setError(reason instanceof Error ? reason.message : String(reason));
  // The chart runs once the schema has answered: its foreign-key labels come
  // from it, and running before would send every aggregate twice.
  const [schemaAnswered, setSchemaAnswered] = useState(false);
  useEffect(() => { void fetcher.query<{ _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY).then((value) => setTables(toPaneTables(value._dbSchema ?? []))).catch(fail).finally(() => setSchemaAnswered(true)); }, [fetcher]);
  const listCharts = () => { void store.list(CHART_SAVED_OBJECT_TYPE).then((objects) => setSavedCharts(objects.filter((object) => openChart(object) !== null))).catch(fail); };
  useEffect(listCharts, [store]);
  // The pane stays mounted across switches; a chart saved from a dashboard or
  // another window shows up when the user comes back.
  usePaneReturn(listCharts);
  // Consuming the seed lets the shell clear it (mirrors the query builder's
  // onOpenHandled) — otherwise a later visit to the Charts pane re-seeds the
  // stale definition from the last Visualize.
  useEffect(() => { if (initialDefinition) { setDefinition(initialDefinition); setActiveChart(null); onInitialDefinitionConsumed?.(); } }, [initialDefinition]);
  useEffect(() => {
    // An incomplete chart clears the preview. Returning early with the old data
    // left the previous chart on screen under the new settings: a sankey with
    // no Flow to column drew the last area chart, and a Sum with no column drew
    // a "sum:undefined" series.
    if (chartDefinitionProblem(definition)) { setData(null); setError(null); return; }
    if (!schemaAnswered) return;
    try { buildChartAggregateQuery(definition); }
    catch (reason) { setData(null); setError(reason instanceof Error ? reason.message : String(reason)); return; }
    let live = true;
    setData(null); setError(null);
    void runChart(fetcher, definition, selectedTable).then((value) => {
      if (live) setData(value);
    }).catch((reason) => live && setError(reason instanceof Error ? reason.message : String(reason)));
    return () => { live = false; };
  }, [fetcher, definition, reloadToken, selectedTable, schemaAnswered]);
  const update = (patch: Partial<ChartDefinition>) => setDefinition((value) => ({ ...value, ...patch }));
  const addMeasure = () => update({ measures: [...definition.measures, { op: "count" }] });
  const save = async () => {
    setStatus(null);
    if (problem) { setError(`The chart can't be saved yet. ${problem}`); return; }
    try {
      const name = chartName || "Untitled chart";
      const choice = await chooseSaveSlot({ objects: savedCharts, name, active: activeChart, noun: "saved chart", confirm });
      if ("cancelled" in choice) return;
      if ("refused" in choice) { setError(choice.refused); return; }
      const object = await saveChart(store, { ...choice.slot, name, definition });
      setActiveChart(object);
      setSavedCharts((current) => [...current.filter((item) => item.id !== object.id), object]);
      setError(null);
      setStatus(`Saved "${object.name}".`);
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  // Saved charts had no delete (UI-035).
  const remove = async () => {
    if (!activeChart) return;
    if (!(await confirm({ title: "Delete chart?", description: `Delete the saved chart "${activeChart.name}"? Dashboard tiles bound to it will show it as missing. This cannot be undone.`, confirmLabel: "Delete", destructive: true }))) return;
    try {
      await store.remove(CHART_SAVED_OBJECT_TYPE, activeChart.id);
      setSavedCharts((current) => current.filter((item) => item.id !== activeChart.id));
      setStatus(`Deleted "${activeChart.name}".`);
      setActiveChart(null);
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const load = (id: string) => {
    const chart = savedCharts.find((object) => object.id === id);
    const parsed = chart && openChart(chart);
    if (parsed) { setDefinition(parsed); setChartName(chart.name); setActiveChart(chart); setStatus(null); }
  };
  return <section className="bifrost-chart-pane bifrost-controls" aria-label="Chart panel">
    {dialogs}
    <header><h2>Chart</h2><label>Table <select aria-label="Chart table" value={definition.source.table} onChange={(e) => update({ source: { kind: "table", table: e.target.value }, dimensions: [], measures: [{ op: "count" }] })}><option value="">Choose a table</option>{tables.map((table) => <option key={table.graphQlName} value={table.graphQlName}>{table.label}</option>)}</select></label>
      <label>Dimension <select aria-label="Chart dimension" value={columns[0] ?? ""} onChange={(e) => update({ dimensions: e.target.value ? [e.target.value, ...columns.slice(1)] : [] })}><option value="">Choose a column</option>{selectedTable?.columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select></label>
      {definition.chartType === "sankey" && <label>Flow to <select aria-label="Sankey target dimension" value={columns[1] ?? ""} onChange={(e) => update({ dimensions: e.target.value ? [columns[0] ?? "", e.target.value] : columns.slice(0, 1) })}><option value="">Choose a column</option>{selectedTable?.columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select></label>}
      <label>Type <select aria-label="Chart type" value={definition.chartType} onChange={(e) => update({ chartType: e.target.value as ChartType })}><option value="bar">Bar</option><option value="line">Line</option><option value="pie">Pie</option><option value="area">Area</option><option value="sankey">Sankey</option></select></label>
      <button type="button" onClick={addMeasure}>Add measure</button>
      <button type="button" aria-label="Refresh chart data" title="Re-run the aggregate over the current data" onClick={() => setReloadToken((token) => token + 1)}>Refresh</button></header>
    <div className="bifrost-chart-save"><label>Chart name <input aria-label="Chart name" value={chartName} onChange={(e) => setChartName(e.target.value)} /></label><button type="button" onClick={() => void save()}>Save chart</button><button type="button" onClick={() => { setDefinition(emptyDefinition("")); setChartName("Untitled chart"); setActiveChart(null); setStatus(null); }}>New chart</button>{activeChart && <button type="button" onClick={() => void remove()}>Delete chart</button>}<label>Open saved chart <select aria-label="Open saved chart" value="" onChange={(e) => load(e.target.value)}><option value="">Open a saved chart</option>{savedCharts.map((chart) => <option key={chart.id} value={chart.id}>{chart.name}</option>)}</select></label></div>
    <div className="bifrost-chart-measures">{definition.measures.map((measure, index) => <MeasureEditor key={index} index={index} measure={measure} columns={selectedTable?.columns ?? []} onChange={(next) => update({ measures: definition.measures.map((m, i) => i === index ? next : m) })} onRemove={definition.measures.length > 1 ? () => update({ measures: definition.measures.filter((_, i) => i !== index) }) : undefined} />)}</div>
    {status && <p role="status">{status}</p>}
    {error && <p role="alert">{error}</p>}
    {!error && problem && <p role="status" className="bifrost-pane-hint">{problem}</p>}
    {!error && !problem && data === null && <p role="status" className="bifrost-pane-hint">Loading the chart…</p>}
    {!error && data && isEmptyChartData(data) && <p role="status">No data matches this chart.</p>}
    {data && !isEmptyChartData(data) && <ChartPreview type={definition.chartType} data={data} measures={definition.measures} dimensions={definition.dimensions}
      onDrill={onDrill && definition.source.table ? (filters) => onDrill(definition.source.table, filters) : undefined} />}
  </section>;
}

function isEmptyChartData(data: ChartData): boolean {
  return data.kind === "sankey" ? data.links.length === 0 : data.points.length === 0;
}

function MeasureEditor({ index, measure, columns, onChange, onRemove }: { index: number; measure: ChartMeasure; columns: PaneColumn[]; onChange: (next: ChartMeasure) => void; onRemove?: () => void }) {
  return <fieldset className="bifrost-field-group"><legend>Measure {index + 1}</legend><select aria-label="Measure operation" value={measure.op} onChange={(e) => onChange({ ...measure, op: e.target.value as ChartMeasure["op"] })}><option value="count">Count</option><option value="sum">Sum</option><option value="avg">Average</option><option value="min">Min</option><option value="max">Max</option></select>{measure.op !== "count" && <select aria-label="Measure column" value={measure.column ?? ""} onChange={(e) => onChange({ ...measure, column: e.target.value })}><option value="">Choose a column</option>{columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select>}{onRemove && <button type="button" aria-label={`Remove measure ${index + 1}`} onClick={onRemove}>Remove</button>}</fieldset>;
}

// Recharts draws sankey node RECTANGLES only; the label is the custom shape's
// job. Labels sit INWARD (source column labels right of its bar, target column
// labels left of its bar) — the conventional sankey look, verified against the
// recorded demo. Column detection: recharts' `payload.sourceLinks` holds the
// links ARRIVING at a node (despite the name), so an empty list marks the
// source column. Exact for the two-column flows this chart type builds.
function SankeyNodeShape(props: {
  x?: number; y?: number; width?: number; height?: number;
  payload?: { name?: string; sourceLinks?: unknown[] };
}) {
  const { x = 0, y = 0, width = 0, height = 0, payload } = props;
  const isSourceColumn = (payload?.sourceLinks?.length ?? 0) === 0;
  return <g>
    <rect x={x} y={y} width={width} height={height} fill={palette[0]} fillOpacity={0.9} />
    <text x={isSourceColumn ? x + width + 6 : x - 6} y={y + height / 2}
      textAnchor={isSourceColumn ? "start" : "end"} dominantBaseline="middle"
      fill="var(--text-secondary)" fontSize={12}>{payload?.name ?? ""}</text>
  </g>;
}

// Recharts computes the ribbon geometry and clones this element with it; the
// shape only draws the default bezier — it exists so a band can take a CLICK
// (the stock link object cannot), which is what makes a sankey navigable:
// clicking a flow drills to the grid filtered to that source/target pair.
function SankeyLinkShape(props: {
  sourceX?: number; targetX?: number; sourceY?: number; targetY?: number;
  sourceControlX?: number; targetControlX?: number; linkWidth?: number;
  payload?: { source?: { name?: string; key?: string }; target?: { name?: string; key?: string } };
  onDrillFlow?: (source: string, target: string) => void;
}) {
  const { sourceX = 0, targetX = 0, sourceY = 0, targetY = 0, sourceControlX = 0, targetControlX = 0, linkWidth = 0, payload, onDrillFlow } = props;
  // A labelled node drills to the value behind it, not to its label.
  const source = payload?.source?.key ?? payload?.source?.name;
  const target = payload?.target?.key ?? payload?.target?.name;
  const drill = onDrillFlow && source !== undefined && target !== undefined
    ? () => onDrillFlow(source, target)
    : undefined;
  return <path
    className="bifrost-sankey-link"
    d={`M${sourceX},${sourceY}C${sourceControlX},${sourceY} ${targetControlX},${targetY} ${targetX},${targetY}`}
    fill="none" stroke="var(--accent-action)" strokeOpacity={0.35} strokeWidth={linkWidth}
    style={drill ? { cursor: "pointer" } : undefined} onClick={drill} />;
}

/**
 * The chart box. In the Charts pane it is 320px tall; with `fill` (a dashboard
 * tile) it takes the box it is given, so a tile narrower than the pane's
 * 18rem minimum no longer clips the chart's right edge and x-axis (R1-11).
 */
function ChartBox({ fill, onWidth, children }: { fill?: boolean; onWidth?: (width: number) => void; children: ReactElement }) {
  const onResize = onWidth ? (width: number) => onWidth(width) : undefined;
  if (!fill) return <div className="bifrost-chart-preview" data-theme-palette="tokens"><ResponsiveContainer width="100%" height={320} onResize={onResize}>{children}</ResponsiveContainer></div>;
  return <div className="bifrost-chart-preview bifrost-chart-preview--fill" data-theme-palette="tokens"><div className="bifrost-chart-preview__frame"><ResponsiveContainer width="100%" height="100%" onResize={onResize}>{children}</ResponsiveContainer></div></div>;
}

/** The plot's margins and value-axis width, the part of the box the category axis does not get. */
const CHART_MARGIN = { top: 8, right: 24, bottom: 0, left: 0 };
const VALUE_AXIS_WIDTH = 60;

/**
 * One category tick (T-05), laid out by `categoryAxisLayout`: shortened when it
 * would not fit, with the full name in a <title>.
 */
export function CategoryTick({ x = 0, y = 0, payload, angle, maxChars }: { x?: number; y?: number; payload?: { value?: unknown }; angle: number; maxChars: number }) {
  const full = String(payload?.value ?? "");
  const shown = shortenLabel(full, maxChars);
  const top = y + 4;
  return <text x={x} y={top} dy={angle ? "0.35em" : "0.71em"} textAnchor={angle ? "end" : "middle"}
    transform={angle ? `rotate(${angle}, ${x}, ${top})` : undefined}
    fill="var(--text-secondary)" fontSize={CATEGORY_TICK_FONT_PX}>{shown}{shown !== full && <title>{full}</title>}</text>;
}

export function ChartPreview({ type, data, measures, dimensions, onDrill, fill }: { type: ChartType; data: ChartData; measures: ChartMeasure[]; dimensions?: string[]; onDrill?: (filters: ChartDrillFilter[]) => void; fill?: boolean }) {
  const [boxWidth, setBoxWidth] = useState(0);
  const [dimension, flowDimension] = dimensions ?? [];
  const drillCategory = onDrill && dimension
    ? (category: unknown, range?: [string, string]) => { if (typeof category === "string") onDrill([drillFilter(dimension, category, range)]); }
    : undefined;
  const drillFlow = onDrill && dimension && flowDimension
    ? (source: string, target: string) => onDrill([drillFilter(dimension, source), drillFilter(flowDimension, target)])
    : undefined;
  if (data.kind === "sankey") {
    // Recharts lays a sankey out itself from nodes+indexed links; no axes apply.
    return <ChartBox fill={fill}>
      <Sankey data={{ nodes: data.nodes, links: data.links }} nodePadding={24}
        node={<SankeyNodeShape />}
        link={<SankeyLinkShape onDrillFlow={drillFlow} />}
        margin={{ top: 16, right: 130, bottom: 16, left: 130 }}>
        <Tooltip formatter={showNumber} />
      </Sankey>
    </ChartBox>;
  }
  const points = data.points.map((point) => ({ category: point.category, key: point.key, range: point.range, ...point.values }));
  const series = measures.map(measureKey);
  const common = measures.map((measure, index) => ({ key: series[index], name: measureLabel(measure), stroke: palette[index % palette.length] }));
  const clickEntry = drillCategory
    ? (entry: { payload?: { category?: unknown; key?: unknown; range?: [string, string] }; category?: unknown; key?: unknown; range?: [string, string] } | undefined) => drillCategory(entry?.payload?.key ?? entry?.key ?? entry?.payload?.category ?? entry?.category, entry?.payload?.range ?? entry?.range)
    : undefined;
  if (type === "pie") return <ChartBox fill={fill}><PieChart><Tooltip formatter={showNumber} /><Legend /><Pie data={points} dataKey={series[0]} nameKey="category" fill={palette[0]} onClick={clickEntry} cursor={clickEntry ? "pointer" : undefined} /></PieChart></ChartBox>;
  const Chart = type === "bar" ? BarChart : type === "line" ? LineChart : AreaChart;
  // Every category keeps a tick (T-05): recharts' default interval culled
  // labels that would overlap, so a narrow tile left bars unnamed.
  const axis = categoryAxisLayout(points.map((point) => String(point.category ?? "")), boxWidth - CHART_MARGIN.left - CHART_MARGIN.right - VALUE_AXIS_WIDTH);
  // The right margin keeps the last x tick's label (centred on the axis end) on the chart.
  return <ChartBox fill={fill} onWidth={setBoxWidth}><Chart data={points} margin={CHART_MARGIN}><CartesianGrid stroke="var(--ui-border)" /><XAxis dataKey="category" stroke="var(--text-secondary)" interval={axis.interval} height={axis.height} tick={<CategoryTick angle={axis.angle} maxChars={axis.maxChars} />} /><YAxis width={VALUE_AXIS_WIDTH} stroke="var(--text-secondary)" tickFormatter={showNumber} /><Tooltip formatter={showNumber} /><Legend />{common.map((s) => type === "bar" ? <Bar key={s.key} dataKey={s.key} name={s.name} fill={s.stroke} onClick={clickEntry} cursor={clickEntry ? "pointer" : undefined} /> : type === "line" ? <Line key={s.key} dataKey={s.key} name={s.name} stroke={s.stroke} /> : <Area key={s.key} dataKey={s.key} name={s.name} stroke={s.stroke} fill={s.stroke} />)}</Chart></ChartBox>;
}
