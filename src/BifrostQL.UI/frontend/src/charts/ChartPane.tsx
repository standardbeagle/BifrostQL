import { useEffect, useMemo, useRef, useState } from "react";
import { DecimalInput, IntegerInput } from "../lib/IntegerInput";
import { mimeFor } from "@standardbeagle/edit-db";
import { chartCsv } from "./chart-export";
import { renderElementPng } from "./export-image";
import { exportFileBase, saveBlobFile, saveTextFile } from "../lib/save-file";
import type { GraphQLFetcher } from "@standardbeagle/edit-db";
import { aggregateCapabilitiesFor, ALL_AGGREGATE_CAPABILITIES, buildChartAggregateQuery, chartGroupFields, chartUsesSeries, MAX_CHART_CATEGORIES, NO_AGGREGATE_CAPABILITIES, runAtTimeGrain, toChartDefinitionV2, IMPLEMENTED_CHART_TYPES, type AggregateCapabilities, type ChartData, type ChartDefinition, type ChartDefinitionV2, type ChartDrillFilter, type ChartMeasure, type ChartField, type ChartPoint, type ChartType, type DateGrain, type TimeGrain } from "./chart-model";
import { chartStore, CHART_SAVED_OBJECT_TYPE, openChart, saveChart } from "./chart-store";
import type { SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { ChartPreview } from "./ChartPreview";
import { buildChartTotalsQuery, chartIsTotalOnly, chartNeedsTotals, chartProblem, finishChartData, mapChartRows, readTotals, withTotals } from "./chart-run";
import { ChartDataTable, type ChartRowAction } from "./ChartDataTable";
import { DrillBreadcrumb } from "./DrillBreadcrumb";
import { canDrillDown, currentLevel, dateLevelsBelow, drilledDefinition, drillLevels, drillThroughFilters, pointFilter, pointForDrill } from "./drill-model";
import { useDrillPath } from "./use-drill-path";
import { usePaneReturn } from "../PaneDeck";
import { useDialogs } from "../lib/dialogs";
import { useDraftGuard } from "../lib/draft-guard";
import { useDesignStatus } from "../lib/design-status";
import { ceilingNote, cutAtCeiling } from "../lib/row-ceiling";
import { DefinitionFilters } from "../dashboards/DefinitionFilters";
import { chooseSaveSlot } from "../lib/saved-names";
import { columnLabelsOf, isNumericColumn, PANE_SCHEMA_QUERY, paneColumnLabel, resolveForeignLabels, toPaneTables, type PaneColumn, type PaneTable } from "../lib/pane-schema";

type ChartTable = Pick<PaneTable, "foreignLabels"> & Partial<Pick<PaneTable, "columns" | "maxQueryRows">>;

/**
 * Run a chart's aggregate and map it, with its foreign-key dimensions named by
 * their linked rows' labels (a bar per customer reads "Ada Lovelace", not
 * `7`), as the grid names them. One runner for the Charts pane and a
 * dashboard's chart tile. It asks the server what its aggregates support
 * (once per fetcher) and refuses a chart that needs more.
 */
export async function runChart(fetcher: GraphQLFetcher, definition: ChartDefinition, table: ChartTable | undefined): Promise<ChartData> {
  const refused = nonNumericMeasureProblem(definition, table?.columns);
  if (refused) throw new Error(refused);
  let data: ChartData;
  try { data = await runChartAggregate(fetcher, definition, table); }
  catch (reason) { throw new Error(readableChartError(reason, table?.columns)); }
  // Legends, the data table and the CSV name each column as the grid heads it.
  return table?.columns ? { ...data, labels: columnLabelsOf({ columns: table.columns }) } : data;
}

/** The measures the server sums, averages or takes the extremes of: numeric columns only (AggregateSurface.NumericColumns). */
const NUMERIC_OPS: ReadonlySet<ChartMeasure["op"]> = new Set(["sum", "avg", "min", "max"]);

/**
 * Whether `op` can measure `column`: every op on a number, count and distinct
 * count on anything else. A column whose type the schema did not say is
 * offered, and the server decides.
 */
export function measureOpAllowed(op: ChartMeasure["op"], column: Pick<PaneColumn, "paramType"> | undefined): boolean {
  return !NUMERIC_OPS.has(op) || !column?.paramType || isNumericColumn(column);
}

/**
 * Why a chart cannot run because a measure sums, averages or takes the min or
 * max of a column that is not a number, or null. A saved chart or an
 * Assistant spec can still name one; the server then answered with
 * "Cannot query field 'status' on type 'salesOrder_aggregateFields'" (H-43).
 */
export function nonNumericMeasureProblem(definition: ChartDefinition, columns: readonly PaneColumn[] | undefined): string | null {
  if (!columns) return null;
  for (const measure of toChartDefinitionV2(definition).measures) {
    if (!measure.column || !NUMERIC_OPS.has(measure.op)) continue;
    const column = columns.find((item) => item.graphQlName === measure.column);
    if (column && !measureOpAllowed(measure.op, column)) return notANumber(column.label, measure.op);
  }
  return null;
}

const OP_VERB: Record<string, string> = { sum: "summed", avg: "averaged", min: "given a minimum", max: "given a maximum" };
const notANumber = (label: string, op?: string) => `${label} is not a number, so it can't be ${op ? OP_VERB[op] ?? "aggregated" : "summed or averaged"}. Choose a numeric column, or count it instead.`;
const NOT_AGGREGATABLE = /Cannot query field '([_A-Za-z][_0-9A-Za-z]*)' on type '[_A-Za-z][_0-9A-Za-z]*_aggregateFields'/;

/** A failed chart's message for a reader: the server's refusal of a non-numeric measure, said in the column's own name. */
export function readableChartError(reason: unknown, columns: readonly PaneColumn[] | undefined): string {
  const message = reason instanceof Error ? reason.message : String(reason);
  const match = NOT_AGGREGATABLE.exec(message);
  if (!match) return message;
  return notANumber(paneColumnLabel(columns ? { columns: [...columns] } : undefined, match[1]));
}

async function runChartAggregate(fetcher: GraphQLFetcher, definition: ChartDefinition, table: ChartTable | undefined): Promise<ChartData> {
  const capabilities = await aggregateCapabilitiesFor(fetcher);
  // A KPI card or gauge with no dimension is one aggregate with no groupBy.
  if (chartIsTotalOnly(definition)) {
    const { query, variables } = buildChartTotalsQuery(definition, capabilities);
    const totals = readTotals(await fetcher.query<Record<string, unknown>>(query, variables), definition);
    return finishChartData({ kind: "cartesian", points: [] }, definition, totals);
  }
  // The grand totals (a KPI card, a gauge, a percent of total) come in the same document.
  const needsTotals = chartNeedsTotals(definition);
  let totals: Record<string, number | null> | undefined;
  const ceiling = table?.maxQueryRows;
  const asked = (toChartDefinitionV2(definition).topN ?? MAX_CHART_CATEGORIES) + 1;
  // Groups cut at the server's ceiling: keep one fewer than it, which is known to leave some out, and say so.
  const finish = (rows: Record<string, unknown>[], map: (rows: Record<string, unknown>[]) => ChartData): ChartData => {
    if (!cutAtCeiling(rows.length, asked, ceiling)) return finishChartData(map(rows), definition, totals);
    const data = map(rows.slice(0, ceiling! - 1));
    const incomplete = `Not complete: ${ceilingNote(ceiling!)}, so this chart leaves groups out.`;
    return finishChartData(data.kind === "cartesian" ? { ...data, truncated: true, incomplete } : { ...data, incomplete }, definition, totals);
  };
  const aggregate = async (grain?: TimeGrain) => {
    const { query, variables } = buildChartAggregateQuery(definition, { capabilities, grain });
    const result = await fetcher.query<Record<string, unknown>>(needsTotals ? withTotals(query, definition) : query, variables);
    if (needsTotals) totals = readTotals(result, definition);
    return (result[`${definition.source.table}Aggregate`] as Record<string, unknown>[] | undefined) ?? [];
  };
  // A date dimension saved without a grain ("Automatic") is bucketed by the
  // server, at the grain its data spans.
  const dimension = toChartDefinitionV2(definition).dimension;
  if (dimension && !dimension.grain && definition.chartType !== "sankey" && table?.columns?.some((column) => column.graphQlName === dimension.column && column.supportsDateGrain)) {
    const { grain, rows } = await runAtTimeGrain(dimension.column, aggregate, ceiling);
    const seriesColumns = chartGroupFields(definition).slice(1).filter((field) => !field.grain).map((field) => field.column);
    const labels = seriesColumns.length ? await resolveForeignLabels(fetcher, table, seriesColumns, (column) => rows.map((row) => row[column])) : undefined;
    return finish(rows, (kept) => mapChartRows(kept, definition, labels, grain));
  }
  const rows = await aggregate();
  const labels = await resolveForeignLabels(fetcher, table, chartGroupFields(definition).filter((field) => !field.grain).map((field) => field.column), (column) => rows.map((row) => row[column]));
  return finish(rows, (kept) => mapChartRows(kept, definition, labels));
}

const emptyDefinition = (table: string): ChartDefinitionV2 => ({ kind: "bifrost.chart", version: 2, source: { kind: "table", table }, measures: [{ op: "count" }], chartType: "bar" });

const CHART_TYPE_LABEL: Record<ChartType, string> = {
  bar: "Bar", "bar-stacked": "Stacked bar", "bar-100": "100% stacked bar", line: "Line", area: "Area", "area-stacked": "Stacked area", combo: "Combo (bar and line)",
  pie: "Pie", sankey: "Sankey", treemap: "Treemap", scatter: "Scatter / bubble", funnel: "Funnel", waterfall: "Waterfall", kpi: "KPI card", gauge: "Gauge",
};
const GRAIN_LABEL: Record<DateGrain, string> = { year: "Year", quarter: "Quarter", month: "Month", week: "Week (Monday)", day: "Day", hour: "Hour" };

export function ChartPane({ fetcher, initialDefinition, initialName, onInitialDefinitionConsumed, onDrill, store = chartStore }: { fetcher: GraphQLFetcher; initialDefinition?: ChartDefinition | null; /** The name an opened definition comes with (an Assistant card's title); "Untitled chart" without one. */ initialName?: string | null; onInitialDefinitionConsumed?: () => void; onDrill?: (table: string, filters: ChartDrillFilter[]) => void; store?: SavedObjectsClient }) {
  const [definition, setDefinition] = useState<ChartDefinitionV2>(() => initialDefinition ? toChartDefinitionV2(initialDefinition) : emptyDefinition(""));
  const [tables, setTables] = useState<PaneTable[]>([]);
  const [savedCharts, setSavedCharts] = useState<SavedObject[]>([]);
  const [chartName, setChartName] = useState(() => initialDefinition && initialName ? initialName : "Untitled chart");
  // The saved chart being edited: re-saving updates it (same id + version)
  // instead of minting a duplicate. Null for a chart not saved yet.
  const [activeChart, setActiveChart] = useState<SavedObject | null>(null);
  const [data, setData] = useState<ChartData | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Bumped by Refresh: the chart re-runs its aggregate over data changed elsewhere.
  const [reloadToken, setReloadToken] = useState(0);
  const [status, setStatus] = useDesignStatus<string>({ definition, chartName });
  const [showTable, setShowTable] = useState(false);
  // What this server's aggregates support beyond groupBy; pickers that need more stay hidden.
  const [capabilities, setCapabilities] = useState<AggregateCapabilities>(NO_AGGREGATE_CAPABILITIES);
  const { confirm, dialogs } = useDialogs();
  // New chart, Open saved chart and a chart handed in by another pane replace the one being built: they ask first when it is unsaved (A-20's sibling).
  const [initialDesign] = useState(() => ({ definition, chartName }));
  const draft = useDraftGuard({ definition, chartName }, initialDesign, "chart design", confirm, "The chart");
  const [drillPath, setDrillPath] = useDrillPath(definition);
  // The chart as it runs at the current drill level.
  const shown = useMemo(() => drilledDefinition(definition, drillPath), [definition, drillPath]);
  // What the chart still needs; while it needs anything there is no preview.
  const problem = chartProblem(definition);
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
  useEffect(() => { void fetcher.query<{ _maxQueryRows?: number; _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY).then((value) => setTables(toPaneTables(value._dbSchema ?? [], value._maxQueryRows))).catch(fail).finally(() => setSchemaAnswered(true)); }, [fetcher]);
  useEffect(() => { let live = true; void aggregateCapabilitiesFor(fetcher).then((value) => { if (live) setCapabilities(value); }); return () => { live = false; }; }, [fetcher]);
  const listCharts = () => { void store.list(CHART_SAVED_OBJECT_TYPE).then((objects) => setSavedCharts(objects.filter((object) => openChart(object) !== null))).catch(fail); };
  useEffect(listCharts, [store]);
  // The pane stays mounted across switches; a chart saved from a dashboard or
  // another window shows up when the user comes back.
  usePaneReturn(listCharts);
  // Consuming the seed lets the shell clear it (mirrors the query builder's
  // onOpenHandled) — otherwise a later visit to the Charts pane re-seeds the
  // stale definition from the last Visualize.
  useEffect(() => {
    if (!initialDefinition) return;
    const next = { definition: toChartDefinitionV2(initialDefinition), chartName: initialName || "Untitled chart" };
    onInitialDefinitionConsumed?.();
    void draft.replaceDraft(() => { setDefinition(next.definition); setChartName(next.chartName); setActiveChart(null); draft.settle(next); }, { action: `open "${next.chartName}"`, confirmLabel: "Discard and open" });
  }, [initialDefinition]);
  useEffect(() => {
    // An incomplete chart clears the preview. Returning early with the old data
    // left the previous chart on screen under the new settings: a sankey with
    // no Flow to column drew the last area chart, and a Sum with no column drew
    // a "sum:undefined" series.
    if (chartProblem(definition)) { setData(null); setError(null); return; }
    if (!schemaAnswered) return;
    // The definition's own shape is checked here; what the server supports, by the runner.
    try { if (!chartIsTotalOnly(definition)) buildChartAggregateQuery(definition, { capabilities: ALL_AGGREGATE_CAPABILITIES }); }
    catch (reason) { setData(null); setError(reason instanceof Error ? reason.message : String(reason)); return; }
    let live = true;
    setData(null); setError(null);
    void runChart(fetcher, shown, selectedTable).then((value) => {
      if (live) setData(value);
    }).catch((reason) => live && setError(reason instanceof Error ? reason.message : String(reason)));
    return () => { live = false; };
  }, [fetcher, definition, shown, reloadToken, selectedTable, schemaAnswered]);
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
      draft.settle({ definition, chartName: name });
      setChartName(name);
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
    if (chart && parsed) void draft.replaceDraft(() => { setDefinition(parsed); setChartName(chart.name); setActiveChart(chart); setStatus(null); draft.settle({ definition: parsed, chartName: chart.name }); }, { action: `open "${chart.name}"`, confirmLabel: "Discard and open" });
  };
  // A type this build can't draw (saved by a newer one) stays selectable as itself.
  const typeChoices = IMPLEMENTED_CHART_TYPES.includes(definition.chartType) ? IMPLEMENTED_CHART_TYPES : [...IMPLEMENTED_CHART_TYPES, definition.chartType];
  const visual = useRef<HTMLDivElement>(null);
  const fileBase = exportFileBase(chartName, "chart");
  const exportPng = async () => {
    const element = visual.current;
    if (!element) return;
    try { const path = await saveBlobFile(`${fileBase}.png`, await renderElementPng(element)); setStatus(path ? `Saved ${path}` : null); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const exportCsv = async () => {
    if (!data) return;
    try {
      const csv = chartCsv(data, definition.measures, shown.dimension ? paneColumnLabel(selectedTable, shown.dimension.column) : "Category", definition.series ? paneColumnLabel(selectedTable, definition.series.column) : "To");
      const path = await saveTextFile(`${fileBase}.csv`, csv, mimeFor("csv"));
      setStatus(path ? `Saved ${path}` : null);
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  // "Show rows": the rows behind a mark, under every drill step above it.
  const showRows = onDrill && definition.source.table ? (filters: ChartDrillFilter[]) => onDrill(definition.source.table, drillThroughFilters(drillPath, filters)) : undefined;
  const levels = drillLevels(definition);
  const level = currentLevel(definition, drillPath);
  const drillable = !!level && canDrillDown(definition, drillPath);
  const columnOf = (name: string | undefined) => selectedTable?.columns.find((column) => column.graphQlName === name);
  const drillInto = (point: ChartPoint) => level && setDrillPath([...drillPath, { label: point.category, filter: pointFilter(level, point, columnOf(level.column)) }]);
  // A click on a mark drills down while there is a level below; at the bottom it shows the rows.
  const markClick = drillable && data
    ? (filters: ChartDrillFilter[]) => { const point = filters[0] && pointForDrill(data, filters[0]); if (point) drillInto(point); }
    : showRows;
  const tableActions: ChartRowAction[] = drillable ? [{ name: "Drill down", describe: (point) => `Drill down into ${point.category}`, run: (point) => drillInto(point) }] : [];
  const shownColumns = chartGroupFields(shown).map((field) => field.column);
  return <section className="bifrost-chart-pane bifrost-controls" aria-label="Chart panel">
    {dialogs}
    <header><h2>Chart</h2><label>Table <select aria-label="Chart table" value={definition.source.table} onChange={(e) => update({ source: { kind: "table", table: e.target.value }, dimension: undefined, series: undefined, hierarchy: undefined, orderBy: undefined, topN: undefined, measures: [{ op: "count" }] })}><option value="">Choose a table</option>{tables.map((table) => <option key={table.graphQlName} value={table.graphQlName}>{table.label}</option>)}</select></label>
      <label>Dimension <select aria-label="Chart dimension" value={columns[0] ?? ""} onChange={(e) => update(e.target.value ? { dimension: { column: e.target.value } } : { dimension: undefined, series: undefined })}><option value="">Choose a column</option>{selectedTable?.columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select></label>
      {grains.length > 0 && definition.chartType !== "sankey" && <label>Group dates by <select aria-label="Date grain" value={definition.dimension?.grain ?? ""} onChange={(e) => definition.dimension && update({ dimension: { column: definition.dimension.column, ...(e.target.value ? { grain: e.target.value as DateGrain } : {}) } })}><option value="">Automatic</option>{grains.map((grain) => <option key={grain} value={grain}>{GRAIN_LABEL[grain]}</option>)}</select></label>}
      {definition.chartType === "sankey" && <label>Flow to <select aria-label="Sankey target dimension" value={definition.series?.column ?? ""} onChange={(e) => update({ series: e.target.value ? { column: e.target.value } : undefined })}><option value="">Choose a column</option>{selectedTable?.columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select></label>}
      {chartUsesSeries(definition.chartType) && definition.chartType !== "sankey" && <label>Split by <select aria-label="Chart series" value={definition.series?.column ?? ""} onChange={(e) => update({ series: e.target.value ? { column: e.target.value } : undefined })}><option value="">Choose a column</option>{selectedTable?.columns.filter((column) => column.graphQlName !== definition.dimension?.column).map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select></label>}
      <label>Type <select aria-label="Chart type" value={definition.chartType} onChange={(e) => update({ chartType: e.target.value as ChartType })}>{typeChoices.map((type) => <option key={type} value={type}>{CHART_TYPE_LABEL[type] ?? type}</option>)}</select></label>
      {(definition.chartType === "kpi" || definition.chartType === "gauge") && <label>Target <DecimalInput aria-label="Chart target" fieldName="Target" allowBlank value={definition.target ?? null} onValueChange={(value) => update({ target: value ?? undefined })} /></label>}
      {capabilities.orderBy && definition.chartType !== "sankey" && <SortControls definition={definition} onChange={update} />}
      <button type="button" onClick={addMeasure}>Add measure</button>
      <button type="button" aria-label="Refresh chart data" title="Re-run the aggregate over the current data" onClick={() => setReloadToken((token) => token + 1)}>Refresh</button>
      <button type="button" aria-pressed={showTable} onClick={() => setShowTable((value) => !value)}>Data table</button>
      <button type="button" disabled={!data || isEmptyChartData(data)} onClick={() => void exportPng()}>Export PNG</button>
      <button type="button" disabled={!data || isEmptyChartData(data)} onClick={() => void exportCsv()}>Export CSV</button></header>
    <div className="bifrost-chart-save"><label>Chart name <input aria-label="Chart name" value={chartName} onChange={(e) => setChartName(e.target.value)} /></label><button type="button" onClick={() => void save()}>Save chart</button><button type="button" onClick={() => void draft.replaceDraft(() => { const blank = { definition: emptyDefinition(""), chartName: "Untitled chart" }; setDefinition(blank.definition); setChartName(blank.chartName); setActiveChart(null); setStatus(null); draft.settle(blank); }, { action: "start a new chart", confirmLabel: "Discard and start new" })}>New chart</button>{activeChart && <button type="button" onClick={() => void remove()}>Delete chart</button>}<label>Open saved chart <select aria-label="Open saved chart" value="" onChange={(e) => load(e.target.value)}><option value="">Open a saved chart</option>{savedCharts.map((chart) => <option key={chart.id} value={chart.id}>{chart.name}</option>)}</select></label></div>
    <div className="bifrost-chart-measures">{definition.measures.map((measure, index) => <MeasureEditor key={index} index={index} measure={measure} measures={definition.measures} chartType={definition.chartType} columns={selectedTable?.columns ?? []} countDistinct={capabilities.countDistinct} onChange={(next) => update({ measures: definition.measures.map((m, i) => i === index ? next : m) })} onRemove={definition.measures.length > 1 ? () => update({ measures: definition.measures.filter((_, i) => i !== index) }) : undefined} />)}</div>
    <DefinitionFilters label="Chart filters" filter={definition.source.filter} table={selectedTable} onChange={(filter) => update({ source: { kind: "table", table: definition.source.table, ...(filter ? { filter, filterType: definition.source.filterType } : {}) } })} />
    {status && <p role="status">{status}</p>}
    {error && <p role="alert">{error}</p>}
    {!error && problem && <p role="status" className="bifrost-pane-hint">{problem}</p>}
    {!error && !problem && data === null && <p role="status" className="bifrost-pane-hint">Loading the chart…</p>}
    {!error && data && isEmptyChartData(data) && <p role="status">No data matches this chart.</p>}
    {definition.source.table && definition.chartType !== "sankey" && <ChartShapeEditor definition={definition} table={selectedTable} grains={capabilities.dateGrains} onChange={update} />}
    {levels.length > 1 && <DrillBreadcrumb levels={levels} path={drillPath} table={selectedTable} onPath={setDrillPath} />}
    {data?.kind === "cartesian" && data.truncated && !data.incomplete && <p role="status" className="bifrost-pane-hint">Showing the top {data.points.length} groups; more groups exist.</p>}
    {data?.kind === "cartesian" && data.derivedNotice && <p role="status" className="bifrost-pane-hint">{data.derivedNotice}</p>}
    {data && !isEmptyChartData(data) && <div ref={visual} className="bifrost-chart-visual"><ChartPreview type={definition.chartType} data={data} measures={definition.measures} dimensions={shownColumns} definition={shown} onDrill={markClick} /></div>}
    {showTable && data && !isEmptyChartData(data) && <ChartDataTable data={data} measures={definition.measures} dimensions={shownColumns} caption={chartName || "Chart data"} onDrill={showRows} actions={tableActions} />}
  </section>;
}

function isEmptyChartData(data: ChartData): boolean {
  return data.kind === "sankey" ? data.links.length === 0 : data.points.length === 0 && !data.totals;
}

const DERIVED_CHOICES: Array<{ value: string; label: string }> = [
  { value: "", label: "Value" }, { value: "percent-of-total", label: "% of total" }, { value: "running-total", label: "Running total" },
  { value: "period-over-period", label: "Change vs previous period" }, { value: "ratio", label: "Ratio to another measure" },
];

function derivedFrom(value: string, index: number): ChartMeasure["derived"] {
  if (value === "percent-of-total" || value === "running-total") return { kind: value };
  if (value === "period-over-period") return { kind: value, offset: 1 };
  if (value === "ratio") return { kind: "ratio", denominator: index === 0 ? 1 : 0 };
  return undefined;
}

function MeasureEditor({ index, measure, measures, chartType, columns, countDistinct, onChange, onRemove }: { index: number; measure: ChartMeasure; measures: ChartMeasure[]; chartType: ChartType; columns: PaneColumn[]; countDistinct: boolean; onChange: (next: ChartMeasure) => void; onRemove?: () => void }) {
  const set = (patch: Partial<ChartMeasure>) => { const next: ChartMeasure = { ...measure, ...patch }; for (const key of Object.keys(patch) as Array<keyof ChartMeasure>) if (patch[key] === undefined) delete next[key]; onChange(next); };
  return <fieldset className="bifrost-field-group"><legend>Measure {index + 1}</legend><select aria-label="Measure operation" value={measure.op} onChange={(e) => {
    const op = e.target.value as ChartMeasure["op"];
    // A text column chosen for a count is no column for a sum: clear it rather than send it.
    const keep = measure.column !== undefined && measureOpAllowed(op, columns.find((column) => column.graphQlName === measure.column));
    const next: ChartMeasure = { ...measure, op };
    if (!keep) delete next.column;
    onChange(next);
  }}><option value="count">Count</option><option value="sum">Sum</option><option value="avg">Average</option><option value="min">Min</option><option value="max">Max</option>{(countDistinct || measure.op === "countDistinct") && <option value="countDistinct">Distinct count</option>}</select>{measure.op !== "count" && <select aria-label="Measure column" value={measure.column ?? ""} onChange={(e) => onChange({ ...measure, column: e.target.value })}><option value="">{columns.some((column) => measureOpAllowed(measure.op, column)) ? "Choose a column" : "No numeric column"}</option>{columns.filter((column) => measureOpAllowed(measure.op, column)).map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select>}
    <label>Show as <select aria-label={`Show measure ${index + 1} as`} value={measure.derived?.kind ?? ""} onChange={(e) => set({ derived: derivedFrom(e.target.value, index) })}>{DERIVED_CHOICES.filter((choice) => choice.value !== "ratio" || measures.length > 1).map((choice) => <option key={choice.value} value={choice.value}>{choice.label}</option>)}</select></label>
    {measure.derived?.kind === "ratio" && <label>Divided by <select aria-label={`Measure ${index + 1} divided by`} value={measure.derived.denominator} onChange={(e) => set({ derived: { kind: "ratio", denominator: Number(e.target.value) } })}>{measures.map((_other, i) => i === index ? null : <option key={i} value={i}>Measure {i + 1}</option>)}</select></label>}
    {chartType === "combo" && <><label>Draw as <select aria-label={`Draw measure ${index + 1} as`} value={measure.as ?? (index === 0 ? "bar" : "line")} onChange={(e) => set({ as: e.target.value as "bar" | "line" })}><option value="bar">Bars</option><option value="line">Line</option></select></label>
      <label>Axis <select aria-label={`Axis for measure ${index + 1}`} value={measure.axis ?? "left"} onChange={(e) => set({ axis: e.target.value === "right" ? "right" : undefined })}><option value="left">Left</option><option value="right">Right</option></select></label></>}
    {onRemove && <button type="button" aria-label={`Remove measure ${index + 1}`} onClick={onRemove}>Remove</button>}</fieldset>;
}

/** Sort the groups by a measure, and keep only the top N: the server orders and cuts, the chart only draws. */
function SortControls({ definition, onChange }: { definition: ChartDefinitionV2; onChange: (patch: Partial<ChartDefinitionV2>) => void }) {
  const order = definition.orderBy;
  const value = order ? `${order.measure}:${order.direction}` : "";
  const choose = (choice: string) => {
    if (!choice) { onChange({ orderBy: undefined, topN: undefined }); return; }
    const [measure, direction] = choice.split(":");
    onChange({ orderBy: { measure: Number(measure), direction: direction === "asc" ? "asc" : "desc" } });
  };
  return <>
    <label>Sort by <select aria-label="Sort groups by" value={value} onChange={(e) => choose(e.target.value)}><option value="">The dimension</option>{definition.measures.flatMap((_measure, index) => [
      <option key={`${index}:desc`} value={`${index}:desc`}>Measure {index + 1}, largest first</option>,
      <option key={`${index}:asc`} value={`${index}:asc`}>Measure {index + 1}, smallest first</option>,
    ])}</select></label>
    {order && <label>Top <IntegerInput aria-label="Top N groups" fieldName="Top" min={1} max={MAX_CHART_CATEGORIES} allowBlank placeholder="All" value={definition.topN ?? null} onValueChange={(n) => onChange({ topN: n ?? undefined })} /></label>}
  </>;
}

/**
 * The levels a click drills down through: any columns, or the calendar
 * below a grained date dimension (Year › Quarter › Month › Day).
 */
function ChartShapeEditor({ definition, table, grains, onChange }: { definition: ChartDefinitionV2; table?: PaneTable; grains: readonly DateGrain[]; onChange: (patch: Partial<ChartDefinitionV2>) => void }) {
  const hierarchy = definition.hierarchy ?? [];
  const dimension = definition.dimension;
  const columnOf = (name: string) => table?.columns.find((column) => column.graphQlName === name);
  const calendar = dimension?.grain ? dateLevelsBelow(dimension) : [];
  const setLevel = (index: number, field: ChartField | null) => {
    const next = field ? hierarchy.map((level, i) => i === index ? field : level) : hierarchy.filter((_, i) => i !== index);
    onChange({ hierarchy: next.length ? next : undefined });
  };
  return <div className="bifrost-chart-shape">
    {dimension && !chartUsesSeries(definition.chartType) && <div className="bifrost-drill-levels" role="group" aria-label="Drill levels">
      {hierarchy.map((level, index) => <fieldset key={index} className="bifrost-field-group"><legend>Drill level {index + 2}</legend>
        <select aria-label={`Drill level ${index + 2} column`} value={level.column} onChange={(e) => setLevel(index, { column: e.target.value })}>{table?.columns.map((column) => <option key={column.graphQlName} value={column.graphQlName}>{column.label}</option>)}</select>
        {columnOf(level.column)?.supportsDateGrain && grains.length > 0 && <select aria-label={`Drill level ${index + 2} date grain`} value={level.grain ?? ""} onChange={(e) => setLevel(index, { column: level.column, ...(e.target.value ? { grain: e.target.value as DateGrain } : {}) })}><option value="">Automatic</option>{grains.map((grain) => <option key={grain} value={grain}>{GRAIN_LABEL[grain]}</option>)}</select>}
        <button type="button" aria-label={`Remove drill level ${index + 2}`} onClick={() => setLevel(index, null)}>Remove</button>
      </fieldset>)}
      <button type="button" onClick={() => onChange({ hierarchy: [...hierarchy, { column: table?.columns.find((column) => column.graphQlName !== dimension.column && !hierarchy.some((level) => level.column === column.graphQlName))?.graphQlName ?? dimension.column }] })}>Add drill level</button>
      {calendar.length > 0 && <button type="button" title={`Drill ${[dimension, ...calendar].map((level) => level.grain).join(" → ")}`} onClick={() => onChange({ hierarchy: calendar })}>Drill by calendar</button>}
    </div>}
  </div>;
}
