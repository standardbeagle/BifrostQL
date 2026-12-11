import { formatPercent, formatPlotted, plotKey, plotLabel } from "../derived-measures";
import { seriesColor } from "../palette";
import { shortenLabel } from "../chart-axis";
import { categoryClick } from "./CartesianChart";
import type { ChartVisualProps } from "./types";

/** A funnel's stages: the server's order when the chart sorts by a measure, else largest first. */
export function funnelStages(props: Pick<ChartVisualProps, "data" | "measures" | "definition">) {
  const { data, measures, definition } = props;
  if (data.kind !== "cartesian") return [];
  const measure = measures[0] ?? { op: "count" as const };
  const key = plotKey(measure);
  const stages = data.points.map((point) => ({ point, value: point.values[key] ?? null }));
  if (!definition?.orderBy) stages.sort((a, b) => (b.value ?? -Infinity) - (a.value ?? -Infinity));
  const first = stages[0]?.value ?? null;
  return stages.map((stage) => ({ ...stage, ofFirst: first && stage.value != null ? stage.value / first : null }));
}

/**
 * A funnel: one centred bar per stage, as wide as its share of the widest,
 * each labelled with its value and its share of the first stage. Plain SVG,
 * so every label is real text.
 */
export function FunnelChart(props: ChartVisualProps) {
  const { data, measures, fill } = props;
  const measure = measures[0] ?? { op: "count" as const };
  const stages = funnelStages(props);
  const max = Math.max(0, ...stages.map((stage) => stage.value ?? 0));
  const click = categoryClick(props);
  const row = 40;
  const height = Math.max(1, stages.length) * row;
  return <div className={`bifrost-chart-svg${fill ? " bifrost-chart-svg--fill" : ""}`} data-theme-palette="tokens">
    <svg viewBox={`0 0 520 ${height}`} preserveAspectRatio="xMidYMid meet" role="img" aria-label={`Funnel of ${plotLabel(measure, measures, data.labels)}: ${stages.map((stage) => `${stage.point.category} ${formatPlotted(measure, stage.value)}`).join(", ")}`}>
      {stages.map((stage, index) => {
        const width = max > 0 && stage.value != null && stage.value > 0 ? Math.max(2, (stage.value / max) * 240) : 2;
        const y = index * row;
        return <g key={`${stage.point.key ?? stage.point.category}-${index}`} onClick={click ? () => click(stage.point) : undefined} cursor={click ? "pointer" : undefined}>
          <title>{`${stage.point.category}: ${formatPlotted(measure, stage.value)}`}</title>
          <rect x={150 + (240 - width) / 2} y={y + 4} width={width} height={row - 8} rx={3} fill={seriesColor(index)} />
          <text x={140} y={y + row / 2} dy="0.35em" textAnchor="end" fontSize={12} fill="var(--text-primary)">{shortenLabel(stage.point.category, 22)}</text>
          <text x={400} y={y + row / 2} dy="0.35em" textAnchor="start" fontSize={11} fill="var(--text-secondary)">{formatPlotted(measure, stage.value)}{index > 0 && stage.ofFirst != null ? ` · ${formatPercent(stage.ofFirst)}` : ""}</text>
        </g>;
      })}
    </svg>
  </div>;
}
