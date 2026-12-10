import { tableFilterTypeName } from "../../lib/visual-filter";
import type { PaneColumn } from "../../lib/pane-schema";
import { andFilters } from "../../charts/drill-model";
import type { ActiveFilter, FilterValue } from "../filter-context";
import { assertDashboardName, type DashboardTile, type SlicerTileConfig } from "../dashboard-model";

/** A dropdown lists at most this many values; past it, the user searches. */
export const MAX_SLICER_VALUES = 100;

/**
 * The values a dropdown slicer offers: the column's distinct values, from
 * the server (`<table>Aggregate(groupBy:)`), the most frequent first when the
 * server can order by a measure, under the rest of the dashboard's filters.
 * Asks for one past the cap (cap+1 sentinel) so the slicer knows to switch to
 * searching instead of silently dropping values.
 */
export function buildSlicerValuesQuery(config: Pick<SlicerTileConfig, "target">, options: { filter?: Record<string, unknown>; search?: string; orderByCount?: boolean }): { query: string; variables: Record<string, unknown> } {
  const { table, column } = config.target;
  assertDashboardName(table, "table");
  assertDashboardName(column, "column");
  const filter = andFilters(options.filter, options.search ? { [column]: { _contains: options.search } } : undefined);
  const args = [`limit: ${MAX_SLICER_VALUES + 1}`, filter ? "filter: $filter" : "", `groupBy: [${column}]`, options.orderByCount ? "orderBy: [{ measure: count, direction: desc }]" : ""].filter(Boolean).join(", ");
  return {
    query: `query SlicerValues${filter ? `($filter: ${tableFilterTypeName(table)})` : ""} { ${table}Aggregate(${args}) { ${column} _count } }`,
    variables: filter ? { filter } : {},
  };
}

export type DatePreset = "last-30-days" | "quarter-to-date" | "year-to-date" | "last-year";
export const DATE_PRESETS: ReadonlyArray<{ value: DatePreset; label: string }> = [
  { value: "last-30-days", label: "Last 30 days" },
  { value: "quarter-to-date", label: "Quarter to date" },
  { value: "year-to-date", label: "Year to date" },
  { value: "last-year", label: "Last year" },
];

const pad = (value: number) => String(value).padStart(2, "0");
const isoDate = (date: Date) => `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;

/** A preset's first and last day, inclusive, around the local calendar day `today`. */
export function datePresetRange(preset: DatePreset, today: Date): [string, string] {
  const y = today.getFullYear();
  const m = today.getMonth();
  if (preset === "last-30-days") return [isoDate(new Date(y, m, today.getDate() - 29)), isoDate(today)];
  if (preset === "quarter-to-date") return [isoDate(new Date(y, Math.floor(m / 3) * 3, 1)), isoDate(today)];
  if (preset === "year-to-date") return [`${y}-01-01`, isoDate(today)];
  return [`${y - 1}-01-01`, `${y - 1}-12-31`];
}

const DAY = /^\d{4}-\d{2}-\d{2}$/;

/**
 * A from/to day pair as the column's `_between` takes it: days for a date
 * column, else the first and last instant of those days as stored (no time
 * zone shift, as the chart's periods). Either end may be open: an empty end
 * reaches back to year 1 or on to year 9999.
 */
export function dateRangeValues(column: Pick<PaneColumn, "dbType"> | undefined, from: string, to: string): [string, string] {
  const start = DAY.test(from) ? from : "0001-01-01";
  const end = DAY.test(to) ? to : "9999-12-31";
  if ((column?.dbType ?? "").toLowerCase() === "date") return [start, end];
  return [`${start}T00:00:00`, `${end}T23:59:59.999`];
}

/** The day part of a `_between` bound, for the date inputs. */
export const dayOf = (value: unknown) => typeof value === "string" && /^\d{4}-\d{2}-\d{2}/.test(value) && !value.startsWith("0001-") && !value.startsWith("9999-") ? value.slice(0, 10) : "";

/** The filter a slicer tile holds, or null when it is cleared. */
export function slicerFilter(tile: DashboardTile): ActiveFilter | null {
  if (tile.kind !== "slicer") return null;
  const config = tile.config as SlicerTileConfig | undefined;
  const value = config?.default;
  if (!config || !value || value.values.length === 0) return null;
  return { target: config.target, op: value.op, values: value.values, labels: value.labels ?? value.values.map(String), origin: tile.id };
}

/** A slicer's config holding `value` (null clears it). */
export function withSlicerValue(config: SlicerTileConfig, value: (FilterValue & { labels?: string[] }) | null): SlicerTileConfig {
  const next: SlicerTileConfig = { target: config.target, control: config.control };
  return value ? { ...next, default: value } : next;
}
