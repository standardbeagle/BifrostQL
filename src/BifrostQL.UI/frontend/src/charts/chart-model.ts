import { columnLabel } from "@bifrostql/react";
import { aggregateLabel } from "../lib/aggregate-label";
import { foreignLabelOf, type ForeignLabelMaps } from "../lib/pane-schema";
import { groupKeyFilter, groupKeyId, groupKeyLabel, groupKeyOf, NULL_GROUP_LABEL, type GroupKey } from "../lib/group-key";
import { cutAtCeiling } from "../lib/row-ceiling";

/**
 * Every chart type a definition can name. The pane draws IMPLEMENTED_CHART_TYPES;
 * the rest are reserved for the visual families still to come and render a
 * placeholder, so a definition saved by a newer build still opens.
 */
export const CHART_TYPES = ["bar", "bar-stacked", "bar-100", "line", "area", "area-stacked", "combo", "pie", "sankey", "treemap", "scatter", "funnel", "waterfall", "kpi", "gauge"] as const;
export type ChartType = typeof CHART_TYPES[number];
/** The types the chart preview draws today, in picker order. */
export const IMPLEMENTED_CHART_TYPES: readonly ChartType[] = ["bar", "bar-stacked", "bar-100", "line", "area", "area-stacked", "combo", "pie", "sankey", "treemap", "scatter", "funnel", "waterfall", "kpi", "gauge"];
/** Types that split each category by a second column (`series`): a sankey's flow target, a stack's segments. */
const SERIES_CHART_TYPES: ReadonlySet<ChartType> = new Set(["sankey", "bar-stacked", "bar-100", "area-stacked"]);
export const chartUsesSeries = (type: ChartType) => SERIES_CHART_TYPES.has(type);

export const MEASURE_OPS = ["count", "sum", "avg", "min", "max", "countDistinct"] as const;
export type MeasureOp = typeof MEASURE_OPS[number];

/**
 * The periods `<table>Aggregate(groupByGrain:)` buckets a date column into
 * (the server's `DateGrain` enum): each group is the period's start, as stored,
 * with ISO weeks starting on Monday.
 */
export const DATE_GRAINS = ["year", "quarter", "month", "week", "day", "hour"] as const;
export type DateGrain = typeof DATE_GRAINS[number];

/** A measure computed only from a complete aggregate result (never a capped one). */
export type DerivedMeasure = { kind: "percent-of-total" } | { kind: "ratio"; denominator: number } | { kind: "running-total" } | { kind: "period-over-period"; offset: 1 };
export interface ChartMeasure {
  /** Required for every op but count. */
  column?: string;
  op: MeasureOp;
  /** In a combo chart, how this measure is drawn. */
  as?: "bar" | "line";
  axis?: "left" | "right";
  derived?: DerivedMeasure;
}
export interface ChartSource {
  kind: "table" | "saved-query";
  table: string;
  /** Filter is built by edit-db's schema-aware query-builder, never user text. */
  filter?: Record<string, unknown>;
  filterType?: string;
  savedQueryRef?: string;
}
/** A column a chart groups by, bucketed by a date grain when it has one. */
export interface ChartField { column: string; grain?: DateGrain }

/** The first chart format: up to two dimension columns, five types. Saved charts may still hold it. */
export interface ChartDefinitionV1 {
  kind: "bifrost.chart";
  version: 1;
  source: ChartSource;
  dimensions: string[];
  measures: ChartMeasure[];
  chartType: ChartType;
  sort?: "asc" | "desc";
  limit?: number;
}
/**
 * The chart format every reader works on. `parseChartDefinition` upgrades a
 * v1 definition to it; a chart is always saved as v2.
 */
export interface ChartDefinitionV2 {
  kind: "bifrost.chart";
  version: 2;
  source: ChartSource;
  /** The category axis. Absent while the chart is being built. */
  dimension?: ChartField;
  /** The second grouping: a sankey's flow target, a stacked chart's segments. */
  series?: ChartField;
  /** Drill-down levels below `dimension`. */
  hierarchy?: ChartField[];
  measures: ChartMeasure[];
  chartType: ChartType;
  /** Order the groups by a measure (an index into `measures`) instead of by their keys. */
  orderBy?: { measure: number; direction: "asc" | "desc" };
  /** Keep only the first N groups of `orderBy`; at most MAX_CHART_CATEGORIES. */
  topN?: number;
  palette?: ChartPaletteKind;
  /** The goal a KPI card or gauge measures its first measure against. */
  target?: number;
}
export type ChartPaletteKind = "categorical" | "sequential" | "diverging";
/** A stored chart in either format. Every function here accepts it and reads it as v2. */
export type ChartDefinition = ChartDefinitionV1 | ChartDefinitionV2;

export interface ChartPoint extends Record<string, unknown> {
  /** What the axis, legend and tooltip show: the value, or a foreign key's linked-row label. */
  category: string;
  /**
   * The value a labelled category stands for (`7` behind "Ada Lovelace", ""
   * behind "(empty)", `null`, SQL NULL, behind "(null)"): a click drills to it,
   * never to the label. Absent when the category is the value. Read it through
   * {@link pointKey}, never `key ?? category`, which turns NULL into its label.
   */
  key?: GroupKey;
  values: Record<string, number | null>;
  /**
   * The first and last value a time bucket covers ("Jan 9, 2025" holds
   * 2025-01-09 00:00:00 to 23:59:59.999), in the dimension's own text form;
   * a click drills to that range instead of to the label.
   */
  range?: [string, string];
}

/** One segment of a stacked chart: `key` is the point's value key, `value` the series column's value a click drills to (null for SQL NULL). */
export interface ChartSeries { key: string; label: string; value: GroupKey }

/** Recharts Sankey shape: links index into the node array. */
/** `key` as on ChartPoint: the value behind a labelled node, which a click drills to (null for SQL NULL). */
export interface SankeyNode { name: string; key?: GroupKey; }
export interface SankeyLink { source: number; target: number; value: number; }
/**
 * What a chart draws. `truncated` is true when the groups shown are not all
 * the groups (a top-N cut): a measure derived from the whole set (percent of
 * total, running total) must refuse such a result rather than compute it from
 * the visible part.
 */
export type ChartData =
  | {
    kind: "cartesian"; points: ChartPoint[]; truncated?: boolean; /** Set when the server's row ceiling cut the groups: the sentence that says so. */ incomplete?: string;
    /**
     * A stacked chart's segments, one per value of the series column. Each
     * point holds the first measure per segment under the segment's `key`.
     */
    series?: ChartSeries[];
    /** The whole result's measures (one aggregate with no groupBy), by measureKey: never a sum of the points. */
    totals?: Record<string, number | null>;
    /** Why a derived measure shows no values (a top-N cut, no time order), for the user. */
    derivedNotice?: string;
    /** Column labels by GraphQL name, as the grid heads them: what legends, tables and exports name a column. */
    labels?: ChartColumnLabels;
  }
  | { kind: "sankey"; nodes: SankeyNode[]; links: SankeyLink[]; labels?: ChartColumnLabels; incomplete?: string };

/** A chart's column labels by GraphQL name (`customerId` → "Customer ID"). */
export type ChartColumnLabels = Readonly<Record<string, string>>;

/** A column's label: the schema's, else its humanized name, never the raw GraphQL name. */
export function chartColumnLabel(column: string, labels?: ChartColumnLabels): string {
  return labels?.[column] ?? columnLabel({ dbName: column });
}

/** What a NULL category reads as: lib/group-key's one label. */
export const NULL_CATEGORY_LABEL = NULL_GROUP_LABEL;

/**
 * The value a point or node stands for: its `key` when it has one (null is SQL
 * NULL), else the category text, which is then the value itself.
 */
export function pointKey(point: { key?: unknown; category?: unknown; name?: unknown }): GroupKey | undefined {
  if (point.key === null) return null;
  if (typeof point.key === "string") return point.key;
  const shown = point.category ?? point.name;
  return typeof shown === "string" ? shown : undefined;
}

/** {@link pointKey} of a drawn point or node, which always has its text: never `key ?? category`, which turns NULL into its label. */
export function pointValue(point: { key?: GroupKey; category: string } | { key?: GroupKey; name: string }): GroupKey {
  const key = pointKey(point);
  return key === undefined ? ("category" in point ? point.category : point.name) : key;
}
export const MAX_CHART_CATEGORIES = 100;

/**
 * What this server's `<table>Aggregate` can do beyond `groupBy` and the five
 * measures. An older server has none of it, and the chart editor hides the
 * pickers that need it; the query builder refuses a definition that needs a
 * capability the server lacks instead of sending a query it would reject.
 */
export interface AggregateCapabilities {
  /** The grains `groupByGrain` accepts; empty when the server cannot bucket dates. */
  dateGrains: readonly DateGrain[];
  /** `orderBy: [{ measure, column, direction }]`, and with it top-N. */
  orderBy: boolean;
  /** The `_countDistinct { column }` measure. */
  countDistinct: boolean;
}
export const NO_AGGREGATE_CAPABILITIES: AggregateCapabilities = Object.freeze({ dateGrains: Object.freeze([]) as readonly DateGrain[], orderBy: false, countDistinct: false });
/** Every capability: for checking a definition's own shape, apart from any server. */
export const ALL_AGGREGATE_CAPABILITIES: AggregateCapabilities = Object.freeze({ dateGrains: DATE_GRAINS, orderBy: true, countDistinct: true });

/**
 * The probe for AggregateCapabilities. Date grains, measure ordering and
 * distinct counts shipped together, with the schema-wide `DateGrain` enum, so
 * that enum's presence is the server's answer for all three; its values are
 * the grains it accepts. Whether one COLUMN can be bucketed is `_dbSchema`'s
 * per-column answer, not this one.
 */
export const AGGREGATE_CAPABILITIES_QUERY = 'query ChartServerFeatures { dateGrain: __type(name: "DateGrain") { enumValues { name } } }';

export function parseAggregateCapabilities(result: unknown): AggregateCapabilities {
  const values = (result as { dateGrain?: { enumValues?: Array<{ name?: unknown }> | null } | null } | null)?.dateGrain?.enumValues;
  if (!Array.isArray(values)) return NO_AGGREGATE_CAPABILITIES;
  const offered = new Set(values.map((value) => value?.name));
  return { dateGrains: DATE_GRAINS.filter((grain) => offered.has(grain)), orderBy: true, countDistinct: true };
}

type CapabilityFetcher = { query: <T>(query: string, variables?: Record<string, unknown>) => Promise<T> };
const capabilityAnswers = new WeakMap<object, Promise<AggregateCapabilities>>();
/**
 * What this fetcher's server can aggregate, asked once per fetcher (a new
 * connection is a new fetcher). A failed probe answers the v1 feature set and
 * is not remembered, so the next chart asks again.
 */
export function aggregateCapabilitiesFor(fetcher: CapabilityFetcher): Promise<AggregateCapabilities> {
  const known = capabilityAnswers.get(fetcher);
  if (known) return known;
  const answer = fetcher.query<unknown>(AGGREGATE_CAPABILITIES_QUERY).then(parseAggregateCapabilities, () => {
    capabilityAnswers.delete(fetcher);
    return NO_AGGREGATE_CAPABILITIES;
  });
  capabilityAnswers.set(fetcher, answer);
  return answer;
}

const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
/** The values passed here are schema-derived dropdown selections, never query text. */
function assertGraphQlName(value: unknown, kind: string): asserts value is string {
  if (typeof value !== "string" || !GRAPHQL_NAME.test(value)) throw new Error(`Invalid GraphQL ${kind}.`);
}
const isName = (value: unknown): value is string => typeof value === "string" && GRAPHQL_NAME.test(value);
const isObject = (value: unknown): value is Record<string, unknown> => !!value && typeof value === "object" && !Array.isArray(value);
const includes = <T extends string>(list: readonly T[], value: unknown): value is T => list.includes(value as T);

function validMeasure(value: unknown): value is ChartMeasure {
  if (!isObject(value) || !includes(MEASURE_OPS, value.op)) return false;
  if (value.op === "count" ? value.column !== undefined && !isName(value.column) : !isName(value.column)) return false;
  if (value.as !== undefined && value.as !== "bar" && value.as !== "line") return false;
  if (value.axis !== undefined && value.axis !== "left" && value.axis !== "right") return false;
  if (value.derived !== undefined) {
    const derived = value.derived as Record<string, unknown>;
    if (!isObject(derived) || !["percent-of-total", "ratio", "running-total", "period-over-period"].includes(derived.kind as string)) return false;
    if (derived.kind === "ratio" && !Number.isInteger(derived.denominator)) return false;
    if (derived.kind === "period-over-period" && derived.offset !== 1) return false;
  }
  return true;
}
const validField = (value: unknown): value is ChartField =>
  isObject(value) && isName(value.column) && (value.grain === undefined || includes(DATE_GRAINS, value.grain));

function validSource(value: unknown): value is ChartSource {
  if (!isObject(value) || (value.kind !== "table" && value.kind !== "saved-query") || typeof value.table !== "string") return false;
  return isName(value.table);
}

/** A v1 definition in the v2 shape: the first dimension is the category axis, the second the series. */
function upgradeV1(v1: ChartDefinitionV1): ChartDefinitionV2 {
  // `sort`, `limit` and unknown fields ride along, so a save writes them back;
  // the limit a save writes on its own is not one the chart asked for.
  const { dimensions, limit, ...rest } = v1;
  const [dimension, series] = dimensions;
  return {
    ...rest, version: 2,
    ...(limit === undefined || limit === MAX_CHART_CATEGORIES ? {} : { limit }),
    ...(dimension ? { dimension: { column: dimension } } : {}),
    ...(series ? { series: { column: series } } : {}),
  } as ChartDefinitionV2;
}

/**
 * A stored chart (v1 or v2) as a v2 definition, or null when it is not a
 * chart or names anything that is not a GraphQL name. Saved v1 charts keep
 * working: they are read as v2 and saved back as v2.
 */
export function parseChartDefinition(value: unknown): ChartDefinitionV2 | null {
  if (!isObject(value) || value.kind !== "bifrost.chart" || !validSource(value.source) || !includes(CHART_TYPES, value.chartType)) return null;
  if (!Array.isArray(value.measures) || !value.measures.every(validMeasure)) return null;
  if (value.version === 1) {
    if (!includes(["bar", "line", "pie", "area", "sankey"] as const, value.chartType)) return null;
    if (!Array.isArray(value.dimensions) || !value.dimensions.every(isName)) return null;
    if (value.measures.some((measure) => (measure as ChartMeasure).op === "countDistinct")) return null;
    return upgradeV1(value as unknown as ChartDefinitionV1);
  }
  if (value.version !== 2) return null;
  if (value.dimension !== undefined && !validField(value.dimension)) return null;
  if (value.series !== undefined && !validField(value.series)) return null;
  if (value.hierarchy !== undefined && !(Array.isArray(value.hierarchy) && value.hierarchy.every(validField))) return null;
  if (value.orderBy !== undefined) {
    const order = value.orderBy as Record<string, unknown>;
    if (!isObject(order) || !Number.isInteger(order.measure) || (order.measure as number) < 0 || (order.measure as number) >= value.measures.length || (order.direction !== "asc" && order.direction !== "desc")) return null;
  }
  if (value.topN !== undefined && !(Number.isInteger(value.topN) && (value.topN as number) >= 1 && (value.topN as number) <= MAX_CHART_CATEGORIES)) return null;
  if (value.palette !== undefined && !includes(["categorical", "sequential", "diverging"] as const, value.palette)) return null;
  if (value.target !== undefined && !(typeof value.target === "number" && Number.isFinite(value.target))) return null;
  return value as unknown as ChartDefinitionV2;
}

/**
 * The definition as it is saved: the v1 shape while the chart uses nothing
 * v1 lacks, so a build that reads only v1 still opens it; otherwise v2.
 */
export function storedChartDefinition(definition: ChartDefinition): ChartDefinition {
  const v2 = asV2(definition);
  const v1Type = (["bar", "line", "pie", "area", "sankey"] as const).includes(v2.chartType as "bar");
  const v1Fields = [v2.dimension, v2.series].every((field) => !field || field.grain === undefined);
  const v1Measures = v2.measures.every((measure) => measure.op !== "countDistinct" && measure.as === undefined && measure.axis === undefined && measure.derived === undefined);
  const v2Only = v2.hierarchy !== undefined || v2.orderBy !== undefined || v2.topN !== undefined || v2.palette !== undefined || v2.target !== undefined;
  if (!v1Type || !v1Fields || !v1Measures || v2Only) return v2;
  const dimensions = v2.dimension ? [v2.dimension.column, ...(v2.series ? [v2.series.column] : [])] : [];
  const { dimension: _dimension, series: _series, ...rest } = v2 as ChartDefinitionV2 & { limit?: number };
  return { ...rest, version: 1, dimensions, limit: rest.limit ?? MAX_CHART_CATEGORIES };
}

/** The definition as v2, for readers that already hold a parsed (or freshly built) one. */
function asV2(definition: ChartDefinition): ChartDefinitionV2 {
  return definition.version === 1 ? upgradeV1(definition) : definition;
}
/** A chart definition in the format every reader works on (v1 upgraded), without validating it. */
export const toChartDefinitionV2 = asV2;

/** The columns a chart groups by, in order: the category axis, then the series when the type uses one. */
export function chartGroupFields(definition: ChartDefinition): ChartField[] {
  const v2 = asV2(definition);
  const fields = v2.dimension ? [v2.dimension] : [];
  if (v2.series && chartUsesSeries(v2.chartType)) fields.push(v2.series);
  return fields;
}

const MEASURE_SELECTION: Record<MeasureOp, string> = { count: "_count", sum: "_sum", avg: "_avg", min: "_min", max: "_max", countDistinct: "_countDistinct" };
function selectionFor(measure: ChartMeasure): string {
  if (measure.op === "count") return "_count";
  assertGraphQlName(measure.column, "chart measure");
  return `${MEASURE_SELECTION[measure.op]} { ${measure.column} }`;
}

const GRAIN_NAME: Record<DateGrain, string> = { year: "year", quarter: "quarter", month: "month", week: "week", day: "day", hour: "hour" };

/**
 * Why the server cannot run this chart (it needs a capability the server
 * lacks), as one sentence, or null.
 */
export function chartCapabilityProblem(definition: ChartDefinition, capabilities: AggregateCapabilities): string | null {
  const v2 = asV2(definition);
  const grain = chartGroupFields(v2).find((field) => field.grain && !capabilities.dateGrains.includes(field.grain))?.grain;
  if (grain) return `This server can't group dates by ${grain}.`;
  if ((v2.orderBy || v2.topN !== undefined) && !capabilities.orderBy) return "This server can't order groups by a measure.";
  if (v2.measures.some((measure) => measure.op === "countDistinct") && !capabilities.countDistinct) return "This server can't count distinct values.";
  return null;
}

export interface ChartQueryOptions {
  /** What the server supports; a definition needing more is refused. Defaults to none (a v1 server). */
  capabilities?: AggregateCapabilities;
  /**
   * The grain the runner chose for a date dimension saved without one
   * ("Automatic"; see runAtTimeGrain). An explicit `dimension.grain` wins.
   */
  grain?: DateGrain;
}

/**
 * Builds only from previously schema-validated references. Filter values
 * travel as variables; grains, measures and directions are fixed enum sets.
 */
export function buildChartAggregateQuery(definition: ChartDefinition, options: ChartQueryOptions = {}): { query: string; variables: Record<string, unknown> } {
  const parsed = parseChartDefinition(definition);
  if (!parsed) throw new Error("Invalid chart definition.");
  assertGraphQlName(parsed.source.table, "chart table");
  // A sankey is a FLOW between two categorical dimensions; every other type
  // charts one (plus a series for a stacked type). A stored series is ignored
  // by a type that draws none rather than smuggled into groupBy, so switching
  // a saved sankey to a bar chart degrades cleanly.
  if (options.grain !== undefined && !DATE_GRAINS.includes(options.grain)) throw new Error("Invalid chart time grain.");
  // An automatic grain applies to a date dimension saved without one, never to a sankey.
  const fields = chartGroupFields(parsed).map((field, index) =>
    index === 0 && options.grain && !field.grain && parsed.chartType !== "sankey" ? { ...field, grain: options.grain } : field);
  if (parsed.chartType === "sankey") {
    if (fields.length !== 2) throw new Error("A sankey chart needs a source and a target dimension.");
    if (fields[0].column === fields[1].column) throw new Error("Choose two different sankey dimensions.");
  }
  if (!fields[0]) throw new Error("Choose a chart dimension.");
  const capabilityProblem = chartCapabilityProblem(parsed, options.capabilities ?? NO_AGGREGATE_CAPABILITIES);
  if (capabilityProblem) throw new Error(capabilityProblem);
  if (parsed.topN !== undefined && !parsed.orderBy) throw new Error("Top N needs an order: choose the measure to rank by.");
  const filter = parsed.source.filter;
  const filterType = parsed.source.filterType;
  if (filter && !filterType) throw new Error("Chart filter is missing its schema-derived type.");
  if (filterType) assertGraphQlName(filterType, "chart filter type");
  const vars = filter ? "$filter: " + filterType : "";
  // `<table>Aggregate` is row-windowed like a table field: with no `limit` the
  // server returns at most 100 groups, silently. Ask for one group past the
  // category cap (or past the top N) so the guard at the result boundary sees
  // the overflow (cap+1 sentinel) instead of a truncated chart.
  const limit = (parsed.topN ?? MAX_CHART_CATEGORIES) + 1;
  const plain = fields.filter((field) => !field.grain).map((field) => field.column);
  const grained = fields.filter((field) => field.grain);
  const order = parsed.orderBy ? parsed.measures[parsed.orderBy.measure] : undefined;
  const args = [
    `limit: ${limit}`,
    filter ? "filter: $filter" : "",
    plain.length ? `groupBy: [${plain.join(", ")}]` : "",
    // A grain groups by the period start the server computes, not by each instant.
    grained.length ? `groupByGrain: [${grained.map((field) => `{ column: ${field.column}, grain: ${GRAIN_NAME[field.grain!]} }`).join(", ")}]` : "",
    order ? `orderBy: [{ measure: ${order.op}${order.column && order.op !== "count" ? `, column: ${order.column}` : ""}, direction: ${parsed.orderBy!.direction === "desc" ? "desc" : "asc"} }]` : "",
  ].filter(Boolean).join(", ");
  const columns = fields.map((field) => field.column);
  return {
    query: `query ChartAggregate${vars ? `(${vars})` : ""} { ${parsed.source.table}Aggregate(${args}) { ${columns.join(" ")} ${parsed.measures.map(selectionFor).join(" ")} } }`,
    variables: filter ? { filter } : {},
  };
}

const MEASURE_LABEL: Record<MeasureOp, string> = { count: "Count", sum: "Sum", avg: "Average", min: "Min", max: "Max", countDistinct: "Distinct count" };

/**
 * What the chart still needs before it can be drawn or saved, as one sentence
 * for the user, or null when it is complete. The pane used to skip the preview
 * silently on an incomplete chart (leaving the previous chart on screen) and
 * Save said only "Invalid chart definition." (UI-035).
 */
export function chartDefinitionProblem(definition: ChartDefinition): string | null {
  const v2 = asV2(definition);
  if (!v2.source.table) return "Choose a table.";
  if (!v2.dimension?.column) return "Choose a dimension.";
  if (v2.chartType === "sankey") {
    if (!v2.series?.column) return "Choose a Flow to column: a sankey draws flows from one column to another.";
    if (v2.dimension.column === v2.series.column) return "Choose two different columns for a sankey.";
  }
  const incomplete = v2.measures.find((measure) => measure.op !== "count" && !measure.column);
  if (incomplete) return `Choose a column for the ${MEASURE_LABEL[incomplete.op]} measure.`;
  if (v2.measures.length === 0) return "Add a measure.";
  if (v2.topN !== undefined && !v2.orderBy) return "Choose the measure to rank the top groups by.";
  return null;
}

export function measureKey(measure: ChartMeasure): string { return measure.op === "count" ? "count" : `${measure.op}:${measure.column}`; }
/** The legend/tooltip name of a measure ("Sum of Total"), never its data key ("sum:total") or the column's raw name. */
export function measureLabel(measure: ChartMeasure, labels?: ChartColumnLabels): string { return aggregateLabel(measure.op, measure.column, (column) => chartColumnLabel(column, labels)); }

function measureValue(row: Record<string, unknown>, measure: ChartMeasure): number | null {
  const value = measure.op === "count" ? row._count : (row[MEASURE_SELECTION[measure.op]] as Record<string, unknown> | undefined)?.[measure.column!];
  return value == null ? null : Number(value);
}

/**
 * A group value as a category: shown through lib/group-key's label (NULL
 * "(null)", "" "(empty)", a marker-like text quoted), with the value itself as
 * `key` whenever the label is not that value, so a click drills to the value.
 */
function categoryOf(value: unknown): { category: string; key?: GroupKey } {
  const key = groupKeyOf(value);
  const category = groupKeyLabel(key);
  return category === key ? { category } : { category, key };
}

/** Maps aggregate rows only; it deliberately has no page-row input or summation. */
export function mapAggregateRows(rows: readonly Record<string, unknown>[], definition: ChartDefinition, labels?: ForeignLabelMaps, autoGrain?: DateGrain): ChartPoint[] {
  const v2 = asV2(definition);
  const dimension = v2.dimension?.column;
  if (!dimension) return [];
  if (rows.length > MAX_CHART_CATEGORIES) throw new Error(`Too many categories (maximum ${MAX_CHART_CATEGORIES}). Refine the chart filter.`);
  const points = rows.map((row) => {
    const values: Record<string, number | null> = {};
    for (const measure of v2.measures) values[measureKey(measure)] = measureValue(row, measure);
    const label = foreignLabelOf(labels, dimension, row[dimension]);
    return label === undefined ? { ...categoryOf(row[dimension]), values } : { category: label, key: groupKeyOf(row[dimension]), values };
  });
  // The dimension's own grain, or the one the runner chose for it.
  const grain = v2.dimension?.grain ?? autoGrain;
  if (grain) {
    // The server bucketed each group to its period's start: name the period
    // and drill to all of it. Nothing is merged here.
    const timed = points.map((point, index): ChartPoint => {
      const parts = timeParts(rows[index][dimension]);
      if (!parts) return point;
      const bucket = bucketOf(parts, grain);
      return { ...point, category: bucket.label, range: bucket.range };
    });
    if (v2.orderBy) return timed;
    return [...timed.filter((point) => point.range).sort((a, b) => a.range![0].localeCompare(b.range![0])), ...timed.filter((point) => !point.range)];
  }
  // Groups the server ordered by a measure keep that order.
  if (v2.orderBy) return points;
  // A text column holding dates still buckets here, within the category cap.
  return bucketTimePoints(rows.map((row) => row[dimension]), points, v2.measures) ?? points;
}

/**
 * Runs a time chart at the grain chooseTimeGrain would pick for its data
 * (hours within one day, days within two months, months within three years,
 * else years), asking the server for each coarser grain first: a year query
 * is a handful of groups whatever the table holds, so the chart never sees one
 * group per instant. Two or three queries per render; `run` executes one
 * grain's aggregate and returns its rows. A grain past the category cap stops
 * the descent at the grain above it.
 */
export async function runAtTimeGrain(dimension: string, run: (grain: TimeGrain) => Promise<Record<string, unknown>[]>, ceiling?: number): Promise<{ grain: TimeGrain; rows: Record<string, unknown>[] }> {
  const present = (rows: Record<string, unknown>[]) => rows.map((row) => timeParts(row[dimension])).filter((item): item is TimeParts => item !== null);
  const span = (parts: TimeParts[]) => parts.length === 0 ? 0 : Math.max(...parts.map(dayNumber)) - Math.min(...parts.map(dayNumber));
  // More groups than a chart draws, or than one request returns, is too fine a grain.
  const tooMany = (rows: unknown[]) => rows.length > MAX_CHART_CATEGORIES || cutAtCeiling(rows.length, MAX_CHART_CATEGORIES + 1, ceiling);
  const years = await run("year");
  const yearParts = present(years);
  if (tooMany(years) || yearParts.length === 0 || span(yearParts) > 3 * 366) return { grain: "year", rows: years };
  const months = await run("month");
  // Month starts understate the span by under a month: past three years of
  // month starts the data spans more, and past 62 days of them it still does.
  if (tooMany(months) || span(present(months)) > 3 * 366) return { grain: "year", rows: years };
  if (span(present(months)) > 62) return { grain: "month", rows: months };
  const days = await run("day");
  const dayParts = present(days);
  if (tooMany(days) || chooseTimeGrain(dayParts) === "month") return { grain: "month", rows: months };
  if (span(dayParts) < 1 && dayParts.some((parts) => parts.hasTime)) {
    const hours = await run("hour");
    if (!tooMany(hours)) return { grain: "hour", rows: hours };
  }
  return { grain: "day", rows: days };
}

/**
 * A date or date-time value as the server writes it ("2025-01-09",
 * "2025-01-09T11:00:00", "2025-01-09 11:00:00.123"), split into its parts.
 * The parts are read as written, never shifted through a time zone.
 */
interface TimeParts { year: number; month: number; day: number; hour: number; separator: string; hasTime: boolean }
const TIME_VALUE = /^(\d{4})-(\d{2})-(\d{2})(?:([T ])(\d{2}):(\d{2})(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$/;
function timeParts(value: unknown): TimeParts | null {
  if (typeof value !== "string") return null;
  const match = TIME_VALUE.exec(value);
  if (!match) return null;
  return { year: Number(match[1]), month: Number(match[2]), day: Number(match[3]), hour: Number(match[5] ?? 0), separator: match[4] ?? "T", hasTime: match[4] !== undefined };
}

export type TimeGrain = "hour" | "day" | "month" | "year";
const pad = (value: number) => String(value).padStart(2, "0");
const dayNumber = (parts: TimeParts) => Date.UTC(parts.year, parts.month - 1, parts.day) / 86_400_000;

/** The coarsest grain that still shows the spread: hours within one day, days within two months, months within three years. */
export function chooseTimeGrain(values: readonly TimeParts[]): TimeGrain {
  const days = values.map(dayNumber);
  const span = Math.max(...days) - Math.min(...days);
  if (span < 1 && values.some((parts) => parts.hasTime)) return "hour";
  if (span <= 62) return "day";
  if (span <= 3 * 366) return "month";
  return "year";
}

function bucketOf(parts: TimeParts, grain: DateGrain): { key: string; label: string; range: [string, string] } {
  const { year, month, day, hour, separator, hasTime } = parts;
  const date = (y: number, m: number, d: number) => `${y}-${pad(m)}-${pad(d)}`;
  const at = (d: string, time: string, end: boolean) => hasTime ? `${d}${separator}${time}${end ? ".999" : ""}` : d;
  const utc = new Date(Date.UTC(year, month - 1, day, hour));
  const format = (options: Intl.DateTimeFormatOptions) => new Intl.DateTimeFormat(undefined, { ...options, timeZone: "UTC" }).format(utc);
  if (grain === "hour") {
    const d = date(year, month, day);
    return { key: `${d}T${pad(hour)}`, label: format({ month: "short", day: "numeric", hour: "numeric" }), range: [at(d, `${pad(hour)}:00:00`, false), at(d, `${pad(hour)}:59:59`, true)] };
  }
  if (grain === "day") {
    const d = date(year, month, day);
    return { key: d, label: format({ dateStyle: "medium" }), range: [at(d, "00:00:00", false), at(d, "23:59:59", true)] };
  }
  if (grain === "week") {
    // ISO weeks start on Monday: the week holding this day, Monday to Sunday.
    const monday = new Date(Date.UTC(year, month - 1, day - ((utc.getUTCDay() + 6) % 7)));
    const sunday = new Date(monday.getTime() + 6 * 86_400_000);
    const iso = (d: Date) => date(d.getUTCFullYear(), d.getUTCMonth() + 1, d.getUTCDate());
    const label = `Week of ${new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeZone: "UTC" }).format(monday)}`;
    return { key: `W${iso(monday)}`, label, range: [at(iso(monday), "00:00:00", false), at(iso(sunday), "23:59:59", true)] };
  }
  if (grain === "quarter") {
    const first = Math.floor((month - 1) / 3) * 3 + 1;
    const last = new Date(Date.UTC(year, first + 2, 0)).getUTCDate();
    return { key: `${year}-Q${(first + 2) / 3}`, label: `Q${(first + 2) / 3} ${year}`, range: [at(date(year, first, 1), "00:00:00", false), at(date(year, first + 2, last), "23:59:59", true)] };
  }
  if (grain === "month") {
    const last = new Date(Date.UTC(year, month, 0)).getUTCDate();
    return { key: `${year}-${pad(month)}`, label: format({ month: "short", year: "numeric" }), range: [at(date(year, month, 1), "00:00:00", false), at(date(year, month, last), "23:59:59", true)] };
  }
  return { key: String(year), label: String(year), range: [at(date(year, 1, 1), "00:00:00", false), at(date(year, 12, 31), "23:59:59", true)] };
}

/**
 * Time dimensions chart by period, not by instant (R2-13). Grouped on a
 * timestamp, the server returns one group per distinct instant: a tile drew
 * one height-1 bar per audit entry under a single raw label
 * "2025-01-09T11:00:00". When every non-null category is a date or date-time,
 * the groups are merged into hour, day, month or year buckets with readable
 * labels. Count and sum add, min and max keep their extreme; an average
 * cannot be merged from averages, so a chart with one keeps a point per value
 * and only reads its labels as dates. Null stays its own "(null)" point.
 * Returns null when the dimension is not a time.
 */
export function bucketTimePoints(categories: readonly unknown[], points: readonly ChartPoint[], measures: readonly ChartMeasure[]): ChartPoint[] | null {
  const parts = categories.map((value) => value === null || value === undefined ? null : timeParts(value));
  const present = parts.filter((item): item is TimeParts => item !== null);
  if (present.length === 0 || categories.some((value, index) => value !== null && value !== undefined && parts[index] === null)) return null;
  const mergeable = measures.every((measure) => measure.op !== "avg");
  const grain = chooseTimeGrain(present);
  const buckets = new Map<string, ChartPoint>();
  const out: ChartPoint[] = [];
  points.forEach((point, index) => {
    const item = parts[index];
    if (!item) { out.push(point); return; }
    const bucket = bucketOf(item, grain);
    if (!mergeable) {
      // One point per instant, labelled as a date (and time), drilling to itself.
      const value = categories[index] as string;
      const instant = new Date(Date.UTC(item.year, item.month - 1, item.day, item.hour, Number(value.slice(14, 16)) || 0));
      const label = new Intl.DateTimeFormat(undefined, item.hasTime ? { dateStyle: "medium", timeStyle: "short", timeZone: "UTC" } : { dateStyle: "medium", timeZone: "UTC" }).format(instant);
      out.push({ ...point, category: label, range: [value, value] });
      return;
    }
    const existing = buckets.get(bucket.key);
    if (!existing) {
      const created: ChartPoint = { category: bucket.label, values: { ...point.values }, range: bucket.range };
      buckets.set(bucket.key, created);
      out.push(created);
      return;
    }
    for (const measure of measures) {
      const key = measureKey(measure);
      const a = existing.values[key];
      const b = point.values[key];
      existing.values[key] = a == null ? b : b == null ? a
        : measure.op === "min" ? Math.min(a, b) : measure.op === "max" ? Math.max(a, b) : a + b;
    }
  });
  // Periods in time order (the server orders groups by its own rules), null last.
  const timed = out.filter((point) => point.range).sort((a, b) => a.range![0].localeCompare(b.range![0]));
  return [...timed, ...out.filter((point) => !point.range)];
}

/**
 * Maps two-dimension aggregate rows into the recharts Sankey shape. The source
 * and target sides get SEPARATE nodes even when a category name appears on
 * both (searching Electronics and buying Electronics are two different nodes —
 * collapsing them would draw a cycle, which a sankey cannot lay out). Links
 * take the FIRST measure; a null or non-positive value is dropped rather than
 * rendered, since a zero-width band is invisible and a negative one is
 * meaningless flow.
 */
export function mapSankeyData(rows: readonly Record<string, unknown>[], definition: ChartDefinition, labels?: ForeignLabelMaps): { nodes: SankeyNode[]; links: SankeyLink[] } {
  const v2 = asV2(definition);
  const sourceDim = v2.dimension?.column;
  const targetDim = v2.series?.column;
  if (!sourceDim || !targetDim) return { nodes: [], links: [] };
  if (rows.length > MAX_CHART_CATEGORIES) throw new Error(`Too many flows (maximum ${MAX_CHART_CATEGORIES}). Refine the chart filter.`);
  const measure = v2.measures[0] ?? { op: "count" as const };
  const nodes: SankeyNode[] = [];
  // Keyed by lib/group-key's id, so a NULL node and a node for the text "(null)" stay two.
  const sourceIndex = new Map<string, number>();
  const targetIndex = new Map<string, number>();
  // Nodes are told apart by value, and named by label when the value is a labelled foreign key.
  const nodeFor = (index: Map<string, number>, dimension: string, value: unknown) => {
    const id = groupKeyId(value);
    let i = index.get(id);
    if (i === undefined) {
      const label = foreignLabelOf(labels, dimension, value);
      const shown = categoryOf(value);
      i = nodes.length; nodes.push(label === undefined ? { name: shown.category, ...("key" in shown ? { key: shown.key } : {}) } : { name: label, key: groupKeyOf(value) }); index.set(id, i);
    }
    return i;
  };
  const links: SankeyLink[] = [];
  for (const row of rows) {
    const value = measureValue(row, measure);
    if (value == null || value <= 0) continue;
    links.push({
      source: nodeFor(sourceIndex, sourceDim, row[sourceDim]),
      target: nodeFor(targetIndex, targetDim, row[targetDim]),
      value,
    });
  }
  return { nodes, links };
}

/** One entry point per chart render: the type decides the mapped shape. */
export function mapChartData(rows: readonly Record<string, unknown>[], definition: ChartDefinition, labels?: ForeignLabelMaps, autoGrain?: DateGrain): ChartData {
  if (definition.chartType === "sankey") return { kind: "sankey", ...mapSankeyData(rows, definition, labels) };
  // A top-N query asks for N+1 groups: the extra one only says there were more.
  const topN = asV2(definition).topN;
  if (topN !== undefined) return { kind: "cartesian", points: mapAggregateRows(rows.slice(0, topN), definition, labels, autoGrain), truncated: rows.length > topN };
  return { kind: "cartesian", points: mapAggregateRows(rows, definition, labels, autoGrain) };
}

/** One clicked chart element, expressed as a grid column filter. */
export interface ChartDrillFilter { column: string; operator: string; value: unknown; }

/**
 * The filter a clicked category means on the GRID: equality with the value it
 * stands for ({@link pointKey}), the empty string included, except SQL NULL
 * (`null`), which drills to the grid's `_null` operator. The "(null)" label is
 * never a value: a text "(null)" drills to rows holding that text.
 */
export function drillFilter(column: string, value: GroupKey, range?: [string, string]): ChartDrillFilter {
  // A time bucket drills to the period it covers, not to its label.
  if (range) return { column, operator: "_between", value: [...range] };
  return groupKeyFilter(column, value);
}
