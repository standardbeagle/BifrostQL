import { measureKey, type ChartData, type ChartMeasure } from "../chart-model";
import { formatPercent, formatPlotted, plotKey, plotLabel } from "../derived-measures";
import type { ChartVisualProps } from "./types";

/** What a KPI card says, worked out from the aggregate result alone. */
export interface KpiSummary {
  /** The headline number: the last complete period's value, or the total when there is no time axis. */
  value: number | null;
  /** The period the headline covers ("Q2 2025"), when there is a time axis. */
  period?: string;
  /** The period before it, and the change from it as a fraction (0.12 = up 12%). */
  previous?: { period: string; value: number | null; change: number | null };
  /** The current period so far, when the last period has not ended yet by the client's clock. */
  toDate?: { period: string; value: number | null };
  /** The values the sparkline draws, oldest first. */
  trend: Array<number | null>;
}

const pad = (value: number) => String(value).padStart(2, "0");
/** The client's clock as the stored-text form of a date-time, with no time zone shift ("times as stored"). */
export function clockText(now: Date): string {
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}T${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}`;
}
const asText = (value: string) => value.replace(" ", "T");

const DAY = /^(\d{4})-(\d{2})-(\d{2})/;
function dayAfter(text: string): string | null {
  const match = DAY.exec(text);
  return match ? new Date(Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]) + 1)).toISOString().slice(0, 10) : null;
}

/**
 * The KPI card's numbers. Over a time axis the headline is the last COMPLETE
 * period (one whose end is before `now`), compared with the period just
 * before it; a period still running is shown apart as "to date", never
 * compared with a whole period. With no time axis the headline is the
 * server's grand total.
 */
export function kpiSummary(data: ChartData, measure: ChartMeasure, now: Date): KpiSummary {
  if (data.kind !== "cartesian") return { value: null, trend: [] };
  const key = plotKey(measure);
  const timed = data.points.filter((point) => point.range);
  if (timed.length === 0) {
    const total = measure.derived ? null : data.totals?.[measureKey(measure)];
    const single = data.points.length === 1 ? data.points[0].values[key] ?? null : null;
    return { value: total ?? single, trend: data.points.map((point) => point.values[key] ?? null) };
  }
  const nowText = clockText(now);
  const trend = timed.map((point) => point.values[key] ?? null);
  const last = timed[timed.length - 1];
  // A DATE column's range is date text: its end counts up to the clock's same length, the whole last day.
  const end = asText(last.range![1]);
  const running = end >= nowText.slice(0, end.length) && asText(last.range![0]) <= nowText;
  const complete = running ? timed.slice(0, -1) : timed;
  const toDate = running ? { period: last.category, value: last.values[key] ?? null } : undefined;
  const head = complete[complete.length - 1];
  if (!head) return { value: null, trend, ...(toDate ? { toDate } : {}) };
  const before = complete[complete.length - 2];
  const value = head.values[key] ?? null;
  let previous: KpiSummary["previous"];
  if (before) {
    // Only the period right before counts; a gap means that period had no rows.
    const adjacent = dayAfter(before.range![1]) === head.range![0].slice(0, 10);
    const prior = adjacent ? before.values[key] ?? null : null;
    previous = { period: adjacent ? before.category : "the previous period", value: prior, change: value != null && prior != null && prior !== 0 ? (value - prior) / Math.abs(prior) : null };
  }
  return { value, period: head.category, ...(previous ? { previous } : {}), ...(toDate ? { toDate } : {}), trend };
}

/** A small trend line, drawn as plain SVG so it scales with the card and exports with it. */
export function Sparkline({ values, label }: { values: Array<number | null>; label: string }) {
  const present = values.filter((value): value is number => value != null);
  if (present.length < 2) return null;
  const min = Math.min(...present);
  const max = Math.max(...present);
  const span = max - min || 1;
  const step = 100 / (values.length - 1);
  const d = values.map((value, index) => value == null ? null : `${(index * step).toFixed(2)},${(28 - ((value - min) / span) * 26).toFixed(2)}`)
    .reduce<string[]>((parts, point, index, all) => { if (point) parts.push(`${index === 0 || !all[index - 1] ? "M" : "L"}${point}`); return parts; }, []).join(" ");
  return <svg className="bifrost-kpi__spark" viewBox="0 0 100 30" preserveAspectRatio="none" role="img" aria-label={label}>
    <path d={d} fill="none" stroke="var(--chart-cat-1)" strokeWidth={2} vectorEffect="non-scaling-stroke" />
  </svg>;
}

/** "▲ 12% vs Q1 2025", the arrow coloured, the words carrying the meaning. */
function Change({ change, period }: { change: number | null; period: string }) {
  if (change == null) return <p className="bifrost-kpi__change">No change to show vs {period}</p>;
  const direction = change > 0 ? "up" : change < 0 ? "down" : "flat";
  const arrow = direction === "up" ? "▲" : direction === "down" ? "▼" : "▶";
  const words = direction === "flat" ? `No change vs ${period}` : `${direction === "up" ? "Up" : "Down"} ${formatPercent(Math.abs(change))} vs ${period}`;
  return <p className={`bifrost-kpi__change bifrost-kpi__change--${direction}`}><span className="bifrost-kpi__arrow" aria-hidden="true">{arrow}</span> {words}</p>;
}

/**
 * A KPI card: the first measure as one number, its change from the previous
 * period, a sparkline of its trend and, with a target, how far it has come.
 * Every figure is read from the aggregate result; the card is one labelled
 * group, so a screen reader reads the same sentence the card shows.
 */
export function KpiCard({ data, measures, definition, fill }: ChartVisualProps) {
  const measure = measures[0] ?? { op: "count" as const };
  const summary = kpiSummary(data, measure, new Date());
  const name = plotLabel(measure, measures, data.labels);
  const shown = summary.value == null ? "—" : formatPlotted(measure, summary.value);
  const target = definition?.target;
  return <div className={`bifrost-kpi${fill ? " bifrost-kpi--fill" : ""}`} role="group" aria-label={`${name}: ${shown}${summary.period ? ` in ${summary.period}` : ""}`} data-theme-palette="tokens">
    <p className="bifrost-kpi__name">{name}{summary.period && <span className="bifrost-kpi__period"> · {summary.period}</span>}</p>
    <p className="bifrost-kpi__value">{shown}</p>
    {summary.previous && <Change change={summary.previous.change} period={summary.previous.period} />}
    {target !== undefined && <p className="bifrost-kpi__target">Target {formatPlotted(measure, target)}{summary.value != null && target !== 0 ? ` · ${formatPercent(summary.value / target)} of target` : ""}</p>}
    {summary.toDate && <p className="bifrost-kpi__to-date">{summary.toDate.period} to date: {summary.toDate.value == null ? "—" : formatPlotted(measure, summary.toDate.value)}</p>}
    <Sparkline values={summary.trend} label={`Trend of ${name}, ${summary.trend.length} periods`} />
  </div>;
}
