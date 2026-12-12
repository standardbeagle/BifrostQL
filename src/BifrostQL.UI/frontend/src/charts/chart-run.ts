import { foreignLabelOf, type ForeignLabelMaps } from "../lib/pane-schema";
import {
  chartDefinitionProblem, chartUsesSeries, mapAggregateRows, mapChartData, MAX_CHART_CATEGORIES, measureKey, pointKey, toChartDefinitionV2,
  type AggregateCapabilities, type ChartData, type ChartDefinition, type ChartDefinitionV2, type ChartMeasure, type ChartPoint, type ChartSeries, type DateGrain,
} from "./chart-model";
import { applyDerivedMeasures } from "./derived-measures";
import { groupKeyId, groupKeyLabel, groupKeyOf } from "../lib/group-key";

/**
 * The parts of running a chart that the visual families add on top of the
 * aggregate query: a stacked chart's series, the grand totals a KPI card, a
 * gauge or a percent of total reads, and the derived measures. Everything here
 * reads aggregate results; nothing sums page rows.
 */

const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
function assertName(value: unknown, kind: string): asserts value is string {
  if (typeof value !== "string" || !GRAPHQL_NAME.test(value)) throw new Error(`Invalid GraphQL ${kind}.`);
}

/** Types that draw one value for the whole result and need no category axis. */
const SINGLE_VALUE_TYPES = new Set(["kpi", "gauge"]);
/** A KPI card or gauge with no dimension: one aggregate with no groupBy. */
export function chartIsTotalOnly(definition: ChartDefinition): boolean {
  return SINGLE_VALUE_TYPES.has(definition.chartType) && !toChartDefinitionV2(definition).dimension?.column;
}

/**
 * What the chart still needs before it can draw, as one sentence, or null:
 * chartDefinitionProblem plus what each visual family needs (a scatter's two
 * measures, a stack's series column). A KPI card or gauge needs no dimension:
 * without one it shows the total.
 */
export function chartProblem(definition: ChartDefinition): string | null {
  const v2 = toChartDefinitionV2(definition);
  const base = chartIsTotalOnly(v2) ? chartDefinitionProblem({ ...v2, dimension: { column: "_" } }) : chartDefinitionProblem(v2);
  if (base) return base;
  if (v2.chartType === "scatter" && v2.measures.length < 2) return "Add a second measure: a scatter plots one measure across and one up (a third sizes the bubbles).";
  if (chartUsesSeries(v2.chartType) && v2.chartType !== "sankey") {
    if (!v2.series?.column) return "Choose a Split by column: a stacked chart splits each bar by its values.";
    if (v2.series.column === v2.dimension?.column) return "Choose a Split by column other than the dimension.";
  }
  const missing = v2.measures.find((measure) => measure.derived?.kind === "ratio" && !v2.measures[measure.derived.denominator]);
  if (missing) return "Choose the measure the ratio divides by.";
  return null;
}

/** Whether the chart reads the grand totals (an aggregate with no groupBy over the same filter). */
export function chartNeedsTotals(definition: ChartDefinition): boolean {
  const v2 = toChartDefinitionV2(definition);
  return SINGLE_VALUE_TYPES.has(v2.chartType) || v2.measures.some((measure) => measure.derived?.kind === "percent-of-total");
}

const SELECTION: Record<ChartMeasure["op"], string> = { count: "_count", sum: "_sum", avg: "_avg", min: "_min", max: "_max", countDistinct: "_countDistinct" };
function selectionOf(measure: ChartMeasure): string {
  if (measure.op === "count") return "_count";
  assertName(measure.column, "chart measure");
  return `${SELECTION[measure.op]} { ${measure.column} }`;
}

/** The alias the totals aggregate takes in the chart's document. */
export const TOTALS_ALIAS = "_chartTotals";

/** The grand-totals field: the chart's measures over the chart's filter, with no groupBy. */
export function totalsField(definition: ChartDefinition): string {
  const v2 = toChartDefinitionV2(definition);
  assertName(v2.source.table, "chart table");
  return `${TOTALS_ALIAS}: ${v2.source.table}Aggregate${v2.source.filter ? "(filter: $filter)" : ""} { ${v2.measures.map(selectionOf).join(" ")} }`;
}

/**
 * The chart's aggregate document with the grand totals asked for in the same
 * document, so both read one state of the data. `query` is the text
 * buildChartAggregateQuery built; the totals field goes before its last brace.
 */
export function withTotals(query: string, definition: ChartDefinition): string {
  const end = query.lastIndexOf("}");
  if (end < 0) throw new Error("Invalid chart query.");
  return `${query.slice(0, end)}${totalsField(definition)} }`;
}

/** A KPI card's or gauge's whole query when it has no dimension. */
export function buildChartTotalsQuery(definition: ChartDefinition, capabilities: AggregateCapabilities): { query: string; variables: Record<string, unknown> } {
  const v2 = toChartDefinitionV2(definition);
  if (v2.measures.some((measure) => measure.op === "countDistinct") && !capabilities.countDistinct) throw new Error("This server can't count distinct values.");
  const { filter, filterType } = v2.source;
  if (filter && !filterType) throw new Error("Chart filter is missing its schema-derived type.");
  if (filterType) assertName(filterType, "chart filter type");
  return { query: `query ChartTotals${filter ? `($filter: ${filterType})` : ""} { ${totalsField(v2)} }`, variables: filter ? { filter } : {} };
}

/** The totals row, by measureKey. */
export function readTotals(result: Record<string, unknown>, definition: ChartDefinition): Record<string, number | null> {
  const row = (result[TOTALS_ALIAS] as Record<string, unknown>[] | undefined)?.[0] ?? {};
  const totals: Record<string, number | null> = {};
  for (const measure of toChartDefinitionV2(definition).measures) {
    const raw = measure.op === "count" ? row._count : (row[SELECTION[measure.op]] as Record<string, unknown> | undefined)?.[measure.column!];
    totals[measureKey(measure)] = raw == null ? null : Number(raw);
  }
  return totals;
}

/**
 * A stacked chart's rows (one per category × series value) as one point per
 * category holding the first measure per series value. The series are named
 * by their linked row's label when the column is a labelled foreign key.
 */
export function mapSeriesRows(rows: readonly Record<string, unknown>[], definition: ChartDefinitionV2, labels?: ForeignLabelMaps, autoGrain?: DateGrain): ChartData {
  const seriesColumn = definition.series?.column;
  if (!seriesColumn || !definition.dimension) return { kind: "cartesian", points: [] };
  if (rows.length > MAX_CHART_CATEGORIES) throw new Error(`Too many groups: a stacked chart draws at most ${MAX_CHART_CATEGORIES} category and series pairs. Refine the chart filter.`);
  // Mapped in row order (an order keeps mapAggregateRows from re-sorting), so each point lines up with its row.
  const perRow = mapAggregateRows(rows, { ...definition, orderBy: definition.orderBy ?? { measure: 0, direction: "asc" } }, labels, autoGrain);
  const measure = definition.measures[0] ?? { op: "count" as const };
  const series: ChartSeries[] = [];
  const seriesIndex = new Map<string, ChartSeries>();
  const points: ChartPoint[] = [];
  const pointIndex = new Map<string, ChartPoint>();
  perRow.forEach((mapped, index) => {
    const raw = rows[index][seriesColumn];
    // Segments and points are told apart by lib/group-key's id: NULL, "" and the text "(null)" are three.
    const value = groupKeyOf(raw);
    let segment = seriesIndex.get(groupKeyId(raw));
    if (!segment) {
      segment = { key: `s${series.length}`, label: foreignLabelOf(labels, seriesColumn, raw) ?? groupKeyLabel(value), value };
      series.push(segment); seriesIndex.set(groupKeyId(raw), segment);
    }
    const id = mapped.range ? `r${mapped.range[0]}` : groupKeyId(pointKey(mapped));
    let point = pointIndex.get(id);
    if (!point) {
      point = { category: mapped.category, ...(mapped.key !== undefined ? { key: mapped.key } : {}), ...(mapped.range ? { range: mapped.range } : {}), values: {} };
      points.push(point); pointIndex.set(id, point);
    }
    point.values[segment.key] = mapped.values[measureKey(measure)] ?? null;
  });
  // Periods in time order unless the server ordered by a measure.
  if (!definition.orderBy && points.some((point) => point.range)) points.sort((a, b) => (a.range?.[0] ?? "￿").localeCompare(b.range?.[0] ?? "￿"));
  return { kind: "cartesian", points, series };
}

/** Aggregate rows as chart data: a stacked chart by series, every other type through mapChartData. */
export function mapChartRows(rows: readonly Record<string, unknown>[], definition: ChartDefinition, labels?: ForeignLabelMaps, autoGrain?: DateGrain): ChartData {
  const v2 = toChartDefinitionV2(definition);
  if (v2.chartType !== "sankey" && chartUsesSeries(v2.chartType) && v2.series) {
    if (v2.topN === undefined) return mapSeriesRows(rows, v2, labels, autoGrain);
    const data = mapSeriesRows(rows.slice(0, v2.topN), v2, labels, autoGrain);
    return data.kind === "cartesian" ? { ...data, truncated: rows.length > v2.topN } : data;
  }
  return mapChartData(rows, definition, labels, autoGrain);
}

/** The data with its grand totals attached and every derived measure computed. */
export function finishChartData(data: ChartData, definition: ChartDefinition, totals?: Record<string, number | null>): ChartData {
  if (data.kind !== "cartesian") return data;
  const v2 = toChartDefinitionV2(definition);
  const withTotalsData = totals ? { ...data, totals } : data;
  return applyDerivedMeasures(withTotalsData, v2.measures, v2.orderBy !== undefined);
}
