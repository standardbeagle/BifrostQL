import { formatPercent, formatPlotted, plotLabel } from "../derived-measures";
import { kpiSummary } from "./KpiCard";
import type { ChartVisualProps } from "./types";

/** A round number at or above `value`: 1, 1.5, 2, 2.5 or 5 times a power of ten. */
export function niceCeiling(value: number): number {
  if (!(value > 0)) return 1;
  const power = 10 ** Math.floor(Math.log10(value));
  return ([1, 1.5, 2, 2.5, 5, 10].find((step) => step * power >= value) ?? 10) * power;
}

/** The gauge's scale: from 0 to a round number past the value and the target. */
export function gaugeScale(value: number | null, target: number | undefined): { min: number; max: number } {
  const reach = Math.max(value ?? 0, target ?? 0);
  return { min: 0, max: niceCeiling(target !== undefined ? reach * 1.1 : reach * 1.25) };
}

/** A point on the gauge's half circle, `t` from 0 (left end) to 1 (right end). */
function arcPoint(t: number, radius: number): [number, number] {
  const angle = Math.PI * (1 - t);
  return [100 + radius * Math.cos(angle), 100 - radius * Math.sin(angle)];
}
function arc(from: number, to: number, radius: number): string {
  const [x1, y1] = arcPoint(from, radius);
  const [x2, y2] = arcPoint(to, radius);
  return `M${x1.toFixed(2)},${y1.toFixed(2)} A${radius},${radius} 0 0 1 ${x2.toFixed(2)},${y2.toFixed(2)}`;
}

/**
 * A gauge: the first measure's total on a half circle from 0, with a mark at
 * the target. Drawn as plain SVG with the numbers written out, so the value
 * never rests on the arc's length alone.
 */
export function GaugeChart({ data, measures, definition, fill }: ChartVisualProps) {
  const measure = measures[0] ?? { op: "count" as const };
  const value = kpiSummary(data, measure, new Date()).value;
  const target = definition?.target;
  const { min, max } = gaugeScale(value, target);
  const t = (v: number) => Math.min(1, Math.max(0, (v - min) / (max - min)));
  const name = plotLabel(measure, measures, data.labels);
  const shown = value == null ? "—" : formatPlotted(measure, value);
  const targetText = target !== undefined ? ` of target ${formatPlotted(measure, target)}${value != null && target !== 0 ? ` (${formatPercent(value / target)})` : ""}` : "";
  const [tx1, ty1] = target !== undefined ? arcPoint(t(target), 62) : [0, 0];
  const [tx2, ty2] = target !== undefined ? arcPoint(t(target), 94) : [0, 0];
  return <div className={`bifrost-gauge${fill ? " bifrost-gauge--fill" : ""}`} data-theme-palette="tokens">
    <svg viewBox="0 0 200 122" role="img" aria-label={`${name}: ${shown}${targetText}, on a scale from ${formatPlotted(measure, min)} to ${formatPlotted(measure, max)}`}>
      <path d={arc(0, 1, 78)} fill="none" stroke="var(--ui-border)" strokeWidth={22} />
      {value != null && t(value) > 0 && <path d={arc(0, t(value), 78)} fill="none" stroke="var(--chart-cat-1)" strokeWidth={22} />}
      {target !== undefined && <line x1={tx1} y1={ty1} x2={tx2} y2={ty2} stroke="var(--text-bright)" strokeWidth={3}><title>Target {formatPlotted(measure, target)}</title></line>}
      <text x={100} y={92} textAnchor="middle" fontSize={24} fontWeight={700} fill="var(--text-bright)">{shown}</text>
      <text x={22} y={116} textAnchor="middle" fontSize={10} fill="var(--text-secondary)">{formatPlotted(measure, min)}</text>
      <text x={178} y={116} textAnchor="middle" fontSize={10} fill="var(--text-secondary)">{formatPlotted(measure, max)}</text>
    </svg>
    <p className="bifrost-gauge__caption">{name}{targetText}</p>
  </div>;
}
