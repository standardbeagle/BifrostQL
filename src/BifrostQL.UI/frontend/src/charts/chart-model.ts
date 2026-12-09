import { aggregateLabel } from "../lib/aggregate-label";
import { foreignLabelOf, type ForeignLabelMaps } from "../lib/pane-schema";
export type ChartType = "bar" | "line" | "pie" | "area" | "sankey";
export type MeasureOp = "count" | "sum" | "avg" | "min" | "max";

export interface ChartMeasure { column?: string; op: MeasureOp; }
export interface ChartSource {
  kind: "table" | "saved-query";
  table: string;
  /** Filter is built by edit-db's schema-aware query-builder, never user text. */
  filter?: Record<string, unknown>;
  filterType?: string;
  savedQueryRef?: string;
}
export interface ChartDefinition {
  kind: "bifrost.chart";
  version: 1;
  source: ChartSource;
  dimensions: string[];
  measures: ChartMeasure[];
  chartType: ChartType;
  sort?: "asc" | "desc";
  limit?: number;
}

export interface ChartPoint extends Record<string, unknown> {
  /** What the axis, legend and tooltip show: the value, or a foreign key's linked-row label. */
  category: string;
  /**
   * The value a labelled category stands for (`7` behind "Ada Lovelace"): a
   * click drills to it, never to the label. Absent when the category is the value.
   */
  key?: string;
  values: Record<string, number | null>;
  /**
   * The first and last value a time bucket covers ("Jan 9, 2025" holds
   * 2025-01-09 00:00:00 to 23:59:59.999), in the dimension's own text form;
   * a click drills to that range instead of to the label.
   */
  range?: [string, string];
}

/** Recharts Sankey shape: links index into the node array. */
/** `key` as on ChartPoint: the value behind a labelled node, which a click drills to. */
export interface SankeyNode { name: string; key?: string; }
export interface SankeyLink { source: number; target: number; value: number; }
export type ChartData =
  | { kind: "cartesian"; points: ChartPoint[] }
  | { kind: "sankey"; nodes: SankeyNode[]; links: SankeyLink[] };

export const NULL_CATEGORY_LABEL = "(null)";
export const MAX_CHART_CATEGORIES = 100;

const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
/** The values passed here are schema-derived dropdown selections, never query text. */
function assertGraphQlName(value: unknown, kind: string): asserts value is string {
  if (typeof value !== "string" || !GRAPHQL_NAME.test(value)) throw new Error(`Invalid GraphQL ${kind}.`);
}
const names = (values: string[]) => values.forEach((value) => assertGraphQlName(value, "chart field"));

export function parseChartDefinition(value: unknown): ChartDefinition | null {
  if (!value || typeof value !== "object" || Array.isArray(value)) return null;
  const candidate = value as Partial<ChartDefinition>;
  if (candidate.kind !== "bifrost.chart" || candidate.version !== 1 || !candidate.source ||
    !["table", "saved-query"].includes(candidate.source.kind ?? "") || typeof candidate.source.table !== "string" ||
    !Array.isArray(candidate.dimensions) || !candidate.dimensions.every((v) => typeof v === "string") ||
    !Array.isArray(candidate.measures) || !candidate.measures.every((m) => m && ["count", "sum", "avg", "min", "max"].includes(m.op) && (m.op === "count" || typeof m.column === "string")) ||
    !["bar", "line", "pie", "area", "sankey"].includes(candidate.chartType ?? "")) return null;
  try {
    assertGraphQlName(candidate.source.table, "chart table");
    names(candidate.dimensions);
    candidate.measures.forEach((m) => { if (m.column) assertGraphQlName(m.column, "chart measure"); });
  } catch { return null; }
  return candidate as ChartDefinition;
}

function selectionFor(measure: ChartMeasure): string {
  if (measure.op === "count") return "_count";
  assertGraphQlName(measure.column, "chart measure");
  return `_${measure.op} { ${measure.column} }`;
}

/**
 * Builds only from previously schema-validated references. Filter values travel as variables.
 * With a `grain` (a date dimension the schema reports `supportsDateGrain` for), the server
 * buckets the dimension into periods; the grain is one of a fixed set, never user text.
 */
export function buildChartAggregateQuery(definition: ChartDefinition, grain?: TimeGrain): { query: string; variables: Record<string, unknown> } {
  if (grain !== undefined && !TIME_GRAINS.includes(grain)) throw new Error("Invalid chart time grain.");
  const parsed = parseChartDefinition(definition);
  if (!parsed) throw new Error("Invalid chart definition.");
  // A sankey is a FLOW between two categorical dimensions; every other type
  // charts one. Extra stored dimensions are ignored rather than smuggled into
  // groupBy, so switching a saved sankey to a bar chart degrades cleanly.
  const dimensions = parsed.chartType === "sankey" ? parsed.dimensions.slice(0, 2) : parsed.dimensions.slice(0, 1);
  if (parsed.chartType === "sankey") {
    if (dimensions.length !== 2) throw new Error("A sankey chart needs a source and a target dimension.");
    if (dimensions[0] === dimensions[1]) throw new Error("Choose two different sankey dimensions.");
  }
  const dimension = dimensions[0];
  if (!dimension) throw new Error("Choose a chart dimension.");
  const filter = parsed.source.filter;
  const filterType = parsed.source.filterType;
  if (filter && !filterType) throw new Error("Chart filter is missing its schema-derived type.");
  if (filterType) assertGraphQlName(filterType, "chart filter type");
  const vars = filter ? "$filter: " + filterType : "";
  // `<table>Aggregate` is row-windowed like a table field: with no `limit` the
  // server returns at most 100 groups, silently. Ask for one group past the
  // category cap so the guard at the result boundary below sees the overflow
  // (cap+1 sentinel) instead of a truncated chart.
  // A time grain groups by the period start the server computes, not by each
  // instant: past 100 distinct timestamps the instants never fit the cap.
  const grouping = grain && parsed.chartType !== "sankey"
    ? `groupByGrain: [{ column: ${dimension}, grain: ${grain} }]`
    : `groupBy: [${dimensions.join(", ")}]`;
  const args = [`limit: ${MAX_CHART_CATEGORIES + 1}`, filter ? "filter: $filter" : "", grouping].filter(Boolean).join(", ");
  return {
    query: `query ChartAggregate${vars ? `(${vars})` : ""} { ${parsed.source.table}Aggregate(${args}) { ${dimensions.join(" ")} ${parsed.measures.map(selectionFor).join(" ")} } }`,
    variables: filter ? { filter } : {},
  };
}

const MEASURE_LABEL: Record<MeasureOp, string> = { count: "Count", sum: "Sum", avg: "Average", min: "Min", max: "Max" };

/**
 * What the chart still needs before it can be drawn or saved, as one sentence
 * for the user, or null when it is complete. The pane used to skip the preview
 * silently on an incomplete chart (leaving the previous chart on screen) and
 * Save said only "Invalid chart definition." (UI-035).
 */
export function chartDefinitionProblem(definition: ChartDefinition): string | null {
  if (!definition.source.table) return "Choose a table.";
  if (!definition.dimensions[0]) return "Choose a dimension.";
  if (definition.chartType === "sankey") {
    if (!definition.dimensions[1]) return "Choose a Flow to column: a sankey draws flows from one column to another.";
    if (definition.dimensions[0] === definition.dimensions[1]) return "Choose two different columns for a sankey.";
  }
  const incomplete = definition.measures.find((measure) => measure.op !== "count" && !measure.column);
  if (incomplete) return `Choose a column for the ${MEASURE_LABEL[incomplete.op]} measure.`;
  if (definition.measures.length === 0) return "Add a measure.";
  return null;
}

export function measureKey(measure: ChartMeasure): string { return measure.op === "count" ? "count" : `${measure.op}:${measure.column}`; }
/** The legend/tooltip name of a measure ("Sum of total"), never its data key ("sum:total"). */
export function measureLabel(measure: ChartMeasure): string { return aggregateLabel(measure.op, measure.column); }

function measureValue(row: Record<string, unknown>, measure: ChartMeasure): number | null {
  const value = measure.op === "count" ? row._count : (row[`_${measure.op}`] as Record<string, unknown> | undefined)?.[measure.column!];
  return value == null ? null : Number(value);
}

const categoryLabel = (value: unknown) => value === null || value === undefined ? NULL_CATEGORY_LABEL : String(value);

/** Maps aggregate rows only; it deliberately has no page-row input or summation. */
export function mapAggregateRows(rows: readonly Record<string, unknown>[], definition: ChartDefinition, labels?: ForeignLabelMaps, grain?: TimeGrain): ChartPoint[] {
  const dimension = definition.dimensions[0];
  if (!dimension) return [];
  if (rows.length > MAX_CHART_CATEGORIES) throw new Error(`Too many categories (maximum ${MAX_CHART_CATEGORIES}). Refine the chart filter.`);
  const points = rows.map((row) => {
    const values: Record<string, number | null> = {};
    for (const measure of definition.measures) values[measureKey(measure)] = measureValue(row, measure);
    const label = foreignLabelOf(labels, dimension, row[dimension]);
    return label === undefined ? { category: categoryLabel(row[dimension]), values } : { category: label, key: categoryLabel(row[dimension]), values };
  });
  if (grain) {
    // The server already bucketed each group to its period start: label it and
    // drill to the period it covers. Nothing is merged here.
    const timed = points.map((point, index): ChartPoint => {
      const parts = timeParts(rows[index][dimension]);
      if (!parts) return point;
      const bucket = bucketOf(parts, grain);
      return { ...point, category: bucket.label, range: bucket.range };
    });
    return [...timed.filter((point) => point.range).sort((a, b) => a.range![0].localeCompare(b.range![0])), ...timed.filter((point) => !point.range)];
  }
  // A text column holding dates still buckets here, within the category cap.
  return bucketTimePoints(rows.map((row) => row[dimension]), points, definition.measures) ?? points;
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
export async function runAtTimeGrain(dimension: string, run: (grain: TimeGrain) => Promise<Record<string, unknown>[]>): Promise<{ grain: TimeGrain; rows: Record<string, unknown>[] }> {
  const present = (rows: Record<string, unknown>[]) => rows.map((row) => timeParts(row[dimension])).filter((item): item is TimeParts => item !== null);
  const span = (parts: TimeParts[]) => parts.length === 0 ? 0 : Math.max(...parts.map(dayNumber)) - Math.min(...parts.map(dayNumber));
  const years = await run("year");
  const yearParts = present(years);
  if (years.length > MAX_CHART_CATEGORIES || yearParts.length === 0 || span(yearParts) > 3 * 366) return { grain: "year", rows: years };
  const months = await run("month");
  // Month starts understate the span by under a month: past three years of
  // month starts the data spans more, and past 62 days of them it still does.
  if (months.length > MAX_CHART_CATEGORIES || span(present(months)) > 3 * 366) return { grain: "year", rows: years };
  if (span(present(months)) > 62) return { grain: "month", rows: months };
  const days = await run("day");
  const dayParts = present(days);
  if (days.length > MAX_CHART_CATEGORIES || chooseTimeGrain(dayParts) === "month") return { grain: "month", rows: months };
  if (span(dayParts) < 1 && dayParts.some((parts) => parts.hasTime)) {
    const hours = await run("hour");
    if (hours.length <= MAX_CHART_CATEGORIES) return { grain: "hour", rows: hours };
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
const TIME_GRAINS: readonly TimeGrain[] = ["hour", "day", "month", "year"];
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

function bucketOf(parts: TimeParts, grain: TimeGrain): { key: string; label: string; range: [string, string] } {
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
  const [sourceDim, targetDim] = definition.dimensions;
  if (!sourceDim || !targetDim) return { nodes: [], links: [] };
  if (rows.length > MAX_CHART_CATEGORIES) throw new Error(`Too many flows (maximum ${MAX_CHART_CATEGORIES}). Refine the chart filter.`);
  const measure = definition.measures[0] ?? { op: "count" as const };
  const nodes: SankeyNode[] = [];
  const sourceIndex = new Map<string, number>();
  const targetIndex = new Map<string, number>();
  // Nodes are told apart by value, and named by label when the value is a labelled foreign key.
  const nodeFor = (index: Map<string, number>, dimension: string, value: unknown) => {
    const key = categoryLabel(value);
    let i = index.get(key);
    if (i === undefined) {
      const label = foreignLabelOf(labels, dimension, value);
      i = nodes.length; nodes.push(label === undefined ? { name: key } : { name: label, key }); index.set(key, i);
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
export function mapChartData(rows: readonly Record<string, unknown>[], definition: ChartDefinition, labels?: ForeignLabelMaps, grain?: TimeGrain): ChartData {
  return definition.chartType === "sankey"
    ? { kind: "sankey", ...mapSankeyData(rows, definition, labels) }
    : { kind: "cartesian", points: mapAggregateRows(rows, definition, labels, grain) };
}

/** One clicked chart element, expressed as a grid column filter. */
export interface ChartDrillFilter { column: string; operator: string; value: unknown; }

/**
 * The filter a clicked category means on the GRID: an ordinary equality, except
 * the explicit null node — "(null)" is a LABEL, not a value, so it drills to
 * the grid's `_null` operator rather than matching rows whose text is the label.
 */
export function drillFilter(column: string, category: string, range?: [string, string]): ChartDrillFilter {
  // A time bucket drills to the period it covers, not to its label.
  if (range) return { column, operator: "_between", value: [...range] };
  return category === NULL_CATEGORY_LABEL
    ? { column, operator: "_null", value: true }
    : { column, operator: "_eq", value: category };
}
