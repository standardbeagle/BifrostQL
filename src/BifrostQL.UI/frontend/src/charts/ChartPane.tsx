import { useEffect, useState } from "react";
import type { GraphQLFetcher } from "@standardbeagle/edit-db";
import { aggregateCapabilitiesFor, ALL_AGGREGATE_CAPABILITIES, buildChartAggregateQuery, chartDefinitionProblem, chartGroupFields, mapChartData, NO_AGGREGATE_CAPABILITIES, runAtTimeGrain, toChartDefinitionV2, IMPLEMENTED_CHART_TYPES, type AggregateCapabilities, type ChartData, type ChartDefinition, type ChartDefinitionV2, type ChartDrillFilter, type ChartMeasure, type ChartType, type DateGrain, type TimeGrain } from "./chart-model";
import { chartStore, CHART_SAVED_OBJECT_TYPE, openChart, saveChart } from "./chart-store";
import type { SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { ChartPreview } from "./ChartPreview";
import { ChartDataTable } from "./ChartDataTable";
import { usePaneReturn } from "../PaneDeck";
import { useDialogs } from "../lib/dialogs";
import { chooseSaveSlot } from "../lib/saved-names";
import { PANE_SCHEMA_QUERY, resolveForeignLabels, toPaneTables, type PaneColumn, type PaneTable } from "../lib/pane-schema";

/**
 * Run a chart's aggregate and map it, with its foreign-key dimensions named by
 * their linked rows' labels (a bar per customer reads "Ada Lovelace", not
 * `7`), as the grid names them. One runner for the Charts pane and a
 * dashboard's chart tile. It asks the server what its aggregates support
 * (once per fetcher) and refuses a chart that needs more.
 */
export async function runChart(fetcher: GraphQLFetcher, definition: ChartDefinition, table: Pick<PaneTable, "foreignLabels"> & Partial<Pick<PaneTable, "columns">> | undefined): Promise<ChartData> {
  const capabilities = await aggregateCapabilitiesFor(fetcher);
  const aggregate = async (grain?: TimeGrain) => {
    const { query, variables } = buildChartAggregateQuery(definition, { capabilities, grain });
    const result = await fetcher.query<Record<string, Record<string, unknown>[]>>(query, variables);
    return result[`${definition.source.table}Aggregate`] ?? [];
  };
  // A date dimension saved without a grain ("Automatic") is bucketed by the
  // server, at the grain its data spans.
  const dimension = toChartDefinitionV2(definition).dimension;
  if (dimension && !dimension.grain && definition.chartType !== "sankey" && table?.columns?.some((column) => column.graphQlName === dimension.column && column.supportsDateGrain)) {
    const { grain, rows } = await runAtTimeGrain(dimension.column, aggregate);
    return mapChartData(rows, definition, undefined, grain);
  }
  const rows = await aggregate();
  const labels = await resolveForeignLabels(fetcher, table, chartGroupFields(definition).filter((field) => !field.grain).map((field) => field.column), (column) => rows.map((row) => row[column]));
  return mapChartData(rows, definition, labels);
}

const emptyDefinition = (table: string): ChartDefinitionV2 => ({ kind: "bifrost.chart", version: 2, source: { kind: "table", table }, measures: [{ op: "count" }], chartType: "bar" });

const CHART_TYPE_LABEL: Partial<Record<ChartType, string>> = { bar: "Bar", line: "Line", pie: "Pie", area: "Area", sankey: "Sankey" };
const GRAIN_LABEL: Record<DateGrain, string> = { year: "Year", quarter: "Quarter", month: "Month", week: "Week (Monday)", day: "Day", hour: "Hour" };

export function ChartPane({ fetcher, initialDefinition, onInitialDefinitionConsumed, onDrill, store = chartStore }: { fetcher: GraphQLFetcher; initialDefinition?: ChartDefinition | null; onInitialDefinitionConsumed?: () => void; onDrill?: (table: string, filters: ChartDrillFilter[]) => void; store?: SavedObjectsClient }) {
  const [definition, setDefinition] = useState<ChartDefinitionV2>(() => initialDefinition ? toChartDefinitionV2(initialDefinition) : emptyDefinition(""));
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
  const [showTable, setShowTable] = useState(false);
  // What this server's aggregates support beyond groupBy; pickers that need more stay hidden.
  const [capabilities, setCapabilities] = useState<AggregateCapabilities>(NO_AGGREGATE_CAPABILITIES);
  const { confirm, dialogs } = useDialogs();
  // What the chart still needs; while it needs anything there is no preview.
  const problem = chartDefinitionProblem(definition);
  const columns = chartGroupFields(definition).map((field) => field.column);
  const selectedTable = tables.find((table) => table.graphQlName === definition.source.table);
  const dimensionColumn = selectedTable?.columns.find((column) => column.graphQlName === definition.dimension?.column);
  // The server reports, per column, whether `groupByGrain` can bucket it.
  const grains = dimensionColumn?.supportsDateGrain ? capabilities.dateGrains : [];
  // Pickers show column labels (R2-12's sibling: they listed raw GraphQL names);
  // the chart definition keeps the GraphQL names.
  const fail = (reason: unknown) => setError(reason instanceof Error ? reason.message : String(reason));
  // The chart runs once the schema has answered: its foreign-key labels come
  // from it, and running before would send every aggregate twice.
  const [schemaAnswered, setSchemaAnswered] = useState(false);
  useEffect(() => { void fetcher.query<{ _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY).then((value) => setTables(toPaneTables(value._dbSchema ?? []))).catch(fail).finally(() => setSchemaAnswered(true)); }, [fetcher]);
  useEffect(() => { let live = true; void aggregateCapabilitiesFor(fetcher).then((value) => { if (live) setCapabilities(value); }); return () => { live = false; }; }, [fetcher]);
  const listCharts = () => { void store.list(CHART_SAVED_OBJECT_TYPE).then((objects) => setSavedCharts(objects.filter((object) => openChart(object) !== null))).catch(fail); };
  useEffect(listCharts, [store]);
  // The pane stays mounted across switches; a chart saved from a dashboard or
  // another window shows up when the user comes back.
  usePaneReturn(listCharts);
  // Consuming the seed lets the shell clear it (mirrors the query builder's
  // onOpenHandled) — otherwise a later visit to the Charts pane re-seeds the
  // stale definition from the last Visualize.
  useEffect(() => { if (initialDefinition) { setDefinition(toChartDefinitionV2(initialDefinition)); setActiveChart(null); onInitialDefinitionConsumed?.(); } }, [initialDefinition]);
  useEffect(() => {
    // An incomplete chart clears the preview. Returning early with the old data
    // left the previous chart on screen under the new settings: a sankey with
    // no Flow to column drew the last area chart, and a Sum with no column drew
    // a "sum:undefined" series.
    if (chartDefinitionProblem(definition)) { setData(null); setError(null); return; }
    if (!schemaAnswered) return;
    // The definition's own shape is checked here; what the server supports, by the runner.
    try { buildChartAggregateQuery(definition, { capabilities: ALL_AGGREGATE_CAPABILITIES }); }
    catch (reason) { setData(null); setError(reason instanceof Error ? reason.message : String(reason)); return; }
    let live = true;
    setData(null); setError(null);
    void runChart(fetcher, definition, selectedTable).then((value) => {
      if (live) setData(value);
    }).catch((reason) => live && setError(reason instanceof Error ? reason.message : String(reason)));
    return () => { live = false; };
  }, [fetcher, definition, reloadToken, selectedTable, schemaAnswered]);
  const update = (patch: Partial<ChartDefinitionV2>) => setDefinition((value) => ({ ...value, ...patch }));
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
  // A type this build can't draw (saved by a newer one) stays selectable as itself.
  const typeChoices = IMPLEMENTED_CHART_TYPES.includes(definition.chartType) ? IMPLEMENTED_CHART_TYPES : [...IMPLEMENTED_CHART_TYPES, definition.chartType];
  const drill = onDrill && definition.source.table ? (filters: ChartDrillFilter[]) => onDrill(definition.source.table, filters) : undefined;
  return <section className="bifrost-chart-pane bifrost-controls" aria-label="Chart panel">
    {dialogs}
    <header><h2>Chart</h2><label>Table <select aria-label="Chart table" value={definition.source.table} onChange={(e) => update({ source: { kind: "table", table: e.target.value }, dimension: undefined, series: undefined, hierarchy: undefined, orderBy: undefined, topN: undefined, measures: [{ op: "count" }] })}><option value="">Choose a table</option>{tables.map((table) => <option key={table.graphQlName} value={table.graphQlName}>{table.label}</option>)}</select></label>
      <label>Dimension <select aria-label="Chart dimension" value={columns[0] ?? ""} onChange={(e) => update(e.target.value ? { dimension: { column: e.target.value } } : { dimension: undefined, series: undefined })}><option value="">Choose a column</option>{selectedTable?.columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select></label>
      {grains.length > 0 && definition.chartType !== "sankey" && <label>Group dates by <select aria-label="Date grain" value={definition.dimension?.grain ?? ""} onChange={(e) => definition.dimension && update({ dimension: { column: definition.dimension.column, ...(e.target.value ? { grain: e.target.value as DateGrain } : {}) } })}><option value="">Automatic</option>{grains.map((grain) => <option key={grain} value={grain}>{GRAIN_LABEL[grain]}</option>)}</select></label>}
      {definition.chartType === "sankey" && <label>Flow to <select aria-label="Sankey target dimension" value={definition.series?.column ?? ""} onChange={(e) => update({ series: e.target.value ? { column: e.target.value } : undefined })}><option value="">Choose a column</option>{selectedTable?.columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select></label>}
      <label>Type <select aria-label="Chart type" value={definition.chartType} onChange={(e) => update({ chartType: e.target.value as ChartType })}>{typeChoices.map((type) => <option key={type} value={type}>{CHART_TYPE_LABEL[type] ?? type}</option>)}</select></label>
      <button type="button" onClick={addMeasure}>Add measure</button>
      <button type="button" aria-label="Refresh chart data" title="Re-run the aggregate over the current data" onClick={() => setReloadToken((token) => token + 1)}>Refresh</button>
      <button type="button" aria-pressed={showTable} onClick={() => setShowTable((value) => !value)}>Data table</button></header>
    <div className="bifrost-chart-save"><label>Chart name <input aria-label="Chart name" value={chartName} onChange={(e) => setChartName(e.target.value)} /></label><button type="button" onClick={() => void save()}>Save chart</button><button type="button" onClick={() => { setDefinition(emptyDefinition("")); setChartName("Untitled chart"); setActiveChart(null); setStatus(null); }}>New chart</button>{activeChart && <button type="button" onClick={() => void remove()}>Delete chart</button>}<label>Open saved chart <select aria-label="Open saved chart" value="" onChange={(e) => load(e.target.value)}><option value="">Open a saved chart</option>{savedCharts.map((chart) => <option key={chart.id} value={chart.id}>{chart.name}</option>)}</select></label></div>
    <div className="bifrost-chart-measures">{definition.measures.map((measure, index) => <MeasureEditor key={index} index={index} measure={measure} columns={selectedTable?.columns ?? []} countDistinct={capabilities.countDistinct} onChange={(next) => update({ measures: definition.measures.map((m, i) => i === index ? next : m) })} onRemove={definition.measures.length > 1 ? () => update({ measures: definition.measures.filter((_, i) => i !== index) }) : undefined} />)}</div>
    {status && <p role="status">{status}</p>}
    {error && <p role="alert">{error}</p>}
    {!error && problem && <p role="status" className="bifrost-pane-hint">{problem}</p>}
    {!error && !problem && data === null && <p role="status" className="bifrost-pane-hint">Loading the chart…</p>}
    {!error && data && isEmptyChartData(data) && <p role="status">No data matches this chart.</p>}
    {data && !isEmptyChartData(data) && <ChartPreview type={definition.chartType} data={data} measures={definition.measures} dimensions={columns} definition={definition} onDrill={drill} />}
    {showTable && data && !isEmptyChartData(data) && <ChartDataTable data={data} measures={definition.measures} dimensions={columns} caption={chartName || "Chart data"} onDrill={drill} />}
  </section>;
}

function isEmptyChartData(data: ChartData): boolean {
  return data.kind === "sankey" ? data.links.length === 0 : data.points.length === 0;
}

function MeasureEditor({ index, measure, columns, countDistinct, onChange, onRemove }: { index: number; measure: ChartMeasure; columns: PaneColumn[]; countDistinct: boolean; onChange: (next: ChartMeasure) => void; onRemove?: () => void }) {
  return <fieldset className="bifrost-field-group"><legend>Measure {index + 1}</legend><select aria-label="Measure operation" value={measure.op} onChange={(e) => onChange({ ...measure, op: e.target.value as ChartMeasure["op"] })}><option value="count">Count</option><option value="sum">Sum</option><option value="avg">Average</option><option value="min">Min</option><option value="max">Max</option>{(countDistinct || measure.op === "countDistinct") && <option value="countDistinct">Distinct count</option>}</select>{measure.op !== "count" && <select aria-label="Measure column" value={measure.column ?? ""} onChange={(e) => onChange({ ...measure, column: e.target.value })}><option value="">Choose a column</option>{columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select>}{onRemove && <button type="button" aria-label={`Remove measure ${index + 1}`} onClick={onRemove}>Remove</button>}</fieldset>;
}
