import { formatNumberForDisplay } from "@bifrostql/react";
import { measureKey, measureLabel, type ChartColumnLabels, type ChartData, type ChartMeasure, type ChartPoint, type DerivedMeasure } from "./chart-model";

/**
 * Measures computed from a chart's aggregate result: percent of total, a ratio
 * of two measures, a running total and the change from the previous period.
 *
 * They are computed only from aggregate groups the server returned, never from
 * page rows, and a measure that depends on the whole set of groups (a running
 * total, a change from the previous period) is refused when the result is
 * truncated: a top-N cut leaves groups out, so the sum would be wrong. Percent
 * of total divides by the server's own grand total (an aggregate with no
 * groupBy), never by the sum of the groups shown, so it stays right under a
 * top-N cut.
 */

/** The key a measure's plotted values sit under: its own key, or the derived value's. */
export function plotKey(measure: ChartMeasure): string {
  const derived = measure.derived;
  if (!derived) return measureKey(measure);
  return `${measureKey(measure)}|${derived.kind}${derived.kind === "ratio" ? `:${derived.denominator}` : ""}`;
}

const DERIVED_NAME: Record<DerivedMeasure["kind"], string> = {
  "percent-of-total": "% of total",
  ratio: "Ratio",
  "running-total": "Running total",
  "period-over-period": "Change vs previous period",
};

/** The legend and table name of what a measure plots ("Running total of Sum of Total"), its column named by `labels`. */
export function plotLabel(measure: ChartMeasure, measures: readonly ChartMeasure[] = [], labels?: ChartColumnLabels): string {
  const base = measureLabel(measure, labels);
  const derived = measure.derived;
  if (!derived) return base;
  if (derived.kind === "ratio") {
    const denominator = measures[derived.denominator];
    return denominator ? `${base} per ${measureLabel(denominator, labels)}` : `Ratio of ${base}`;
  }
  if (derived.kind === "running-total") return `Running total of ${base}`;
  return `${DERIVED_NAME[derived.kind]}: ${base}`;
}

/** Whether a measure plots a share or a change, shown as a percentage. */
export function plotsPercent(measure: ChartMeasure): boolean {
  return measure.derived?.kind === "percent-of-total" || measure.derived?.kind === "period-over-period";
}

/** A fraction as a percentage ("12.5%"), or "" for no value. */
export function formatPercent(value: unknown): string {
  if (typeof value !== "number" || !Number.isFinite(value)) return "";
  const percent = value * 100;
  const digits = Math.abs(percent) >= 10 ? 0 : 1;
  return `${percent.toFixed(digits)}%`;
}

/** How a measure's plotted value reads: a percentage for shares and changes, else the shared number format. */
export function formatPlotted(measure: ChartMeasure, value: unknown): string {
  if (value == null) return "";
  if (plotsPercent(measure)) return formatPercent(value);
  return formatNumberForDisplay(value) ?? String(value);
}

/** A derived series, or why it cannot be shown. */
export type DerivedResult = { values: Array<number | null> } | { refused: string };

const ADDITIVE = new Set(["count", "sum"]);

/**
 * Each group's share of the server's grand total. `grandTotal` must come from
 * an aggregate with no groupBy over the same filter; the groups shown are never
 * summed in its place.
 */
export function percentOfTotal(values: ReadonlyArray<number | null>, grandTotal: number | null | undefined, op: ChartMeasure["op"]): DerivedResult {
  if (op !== "count" && op !== "sum" && op !== "countDistinct") return { refused: "% of total needs a count, sum or distinct count." };
  if (grandTotal == null) return { refused: "% of total needs the grand total, which the server did not return." };
  if (grandTotal === 0) return { values: values.map(() => null) };
  return { values: values.map((value) => value == null ? null : value / grandTotal) };
}

/** Each group's measure divided by another measure of the same group. */
export function ratio(numerators: ReadonlyArray<number | null>, denominators: ReadonlyArray<number | null>): DerivedResult {
  return { values: numerators.map((value, index) => { const by = denominators[index]; return value == null || by == null || by === 0 ? null : value / by; }) };
}

/** The total so far, in the order the groups are drawn. Refused when `missing` says why groups are. */
export function runningTotal(values: ReadonlyArray<number | null>, missing: string | undefined, op: ChartMeasure["op"]): DerivedResult {
  if (missing) return { refused: `A running total needs every group, and ${missing}.` };
  if (!ADDITIVE.has(op)) return { refused: "A running total adds a count or a sum; an average, min, max or distinct count cannot be added up." };
  let sum = 0;
  return { values: values.map((value) => { sum += value ?? 0; return sum; }) };
}

const DAY = /^(\d{4})-(\d{2})-(\d{2})/;
/** The day after a date-or-datetime text, as YYYY-MM-DD; null when it is not one. */
function nextDay(text: string): string | null {
  const match = DAY.exec(text);
  if (!match) return null;
  const next = new Date(Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]) + 1));
  return next.toISOString().slice(0, 10);
}

/**
 * The change from the previous period, as a fraction (0.1 = up 10%). The
 * points must be time periods in time order, every one present (refused when
 * `missing` says why some are not). A period whose previous period has no group (no rows,
 * so nothing to compare with) or a zero gets no value.
 */
export function periodOverPeriod(points: readonly Pick<ChartPoint, "range">[], values: ReadonlyArray<number | null>, missing: string | undefined, ordered: boolean): DerivedResult {
  if (missing) return { refused: `A change from the previous period needs every period, and ${missing}.` };
  if (ordered) return { refused: "A change from the previous period needs the periods in time order: remove the sort by measure." };
  if (points.length > 0 && points.every((point) => !point.range)) return { refused: "A change from the previous period needs a date dimension grouped by period." };
  return {
    values: points.map((point, index) => {
      const previous = points[index - 1];
      const before = values[index - 1];
      const value = values[index];
      if (!point.range || !previous?.range || value == null || before == null || before === 0) return null;
      // The previous point is the previous period only when it ends the day before this one starts.
      if (nextDay(previous.range[1]) !== point.range[0].slice(0, 10)) return null;
      return (value - before) / Math.abs(before);
    }),
  };
}

/**
 * The chart data with every derived measure's values added under its
 * plotKey. A refused measure gets no values and a notice says why. Measures
 * without `derived` are untouched.
 */
export function applyDerivedMeasures(data: ChartData, measures: readonly ChartMeasure[], ordered: boolean): ChartData {
  if (data.kind !== "cartesian" || !measures.some((measure) => measure.derived)) return data;
  // The row limit's cut is marked truncated too, and has no Top N to name.
  const missing = data.incomplete ? "the server did not return them all"
    : data.truncated ? "this chart shows only its top groups" : undefined;
  const notices: string[] = [];
  const columns = new Map<string, Array<number | null>>();
  const valuesOf = (measure: ChartMeasure) => data.points.map((point) => point.values[measureKey(measure)] ?? null);
  for (const measure of measures) {
    const derived = measure.derived;
    if (!derived) continue;
    const values = valuesOf(measure);
    const result: DerivedResult =
      derived.kind === "percent-of-total" ? percentOfTotal(values, data.totals?.[measureKey(measure)], measure.op)
        : derived.kind === "ratio" ? (measures[derived.denominator] ? ratio(values, valuesOf(measures[derived.denominator])) : { refused: "The ratio's other measure no longer exists." })
          : derived.kind === "running-total" ? runningTotal(values, missing, measure.op)
            : periodOverPeriod(data.points, values, missing, ordered);
    if ("refused" in result) { notices.push(result.refused); columns.set(plotKey(measure), data.points.map(() => null)); }
    else columns.set(plotKey(measure), result.values);
  }
  const points = data.points.map((point, index) => {
    const values = { ...point.values };
    for (const [key, column] of columns) values[key] = column[index];
    return { ...point, values };
  });
  const derivedNotice = [...new Set(notices)].join(" ") || undefined;
  return { ...data, points, ...(derivedNotice ? { derivedNotice } : {}) };
}
