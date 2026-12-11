import { CartesianGrid, Scatter, ScatterChart as RechartsScatterChart, Tooltip, XAxis, YAxis, ZAxis } from "recharts";
import { formatPlotted, plotKey, plotLabel } from "../derived-measures";
import { seriesColor } from "../palette";
import { categoryClick } from "./CartesianChart";
import { CHART_MARGIN, ChartBox, showNumber, VALUE_AXIS_WIDTH } from "./chart-frame";
import type { ChartVisualProps } from "./types";

/** One dot per group: measure 1 across, measure 2 up, measure 3 (when there is one) its size. */
export function scatterPoints(props: Pick<ChartVisualProps, "data" | "measures">) {
  const { data, measures } = props;
  if (data.kind !== "cartesian" || measures.length < 2) return [];
  const [x, y, z] = measures.map(plotKey);
  return data.points
    .map((point) => ({ category: point.category, key: point.key, range: point.range, x: point.values[x] ?? null, y: point.values[y] ?? null, z: z ? point.values[z] ?? null : 1 }))
    .filter((point) => point.x != null && point.y != null);
}

/**
 * A scatter (or, with a third measure, a bubble chart): each group is one dot,
 * placed by its first two measures. A group missing either value has no place
 * and is not drawn; the data table still lists it.
 */
export function ScatterChart(props: ChartVisualProps) {
  const { data, measures, fill } = props;
  const points = scatterPoints(props);
  const [mx, my, mz] = measures;
  if (!mx || !my) return null;
  const click = categoryClick(props);
  const tooltip = ({ active, payload }: { active?: boolean; payload?: ReadonlyArray<{ payload?: { category?: string; x?: number; y?: number; z?: number } }> }) => {
    const point = active ? payload?.[0]?.payload : undefined;
    if (!point) return null;
    return <div className="bifrost-chart-tooltip"><strong>{point.category}</strong><br />{plotLabel(mx, measures, data.labels)}: {formatPlotted(mx, point.x)}<br />{plotLabel(my, measures, data.labels)}: {formatPlotted(my, point.y)}{mz && <><br />{plotLabel(mz, measures, data.labels)}: {formatPlotted(mz, point.z)}</>}</div>;
  };
  return <ChartBox fill={fill}><RechartsScatterChart margin={{ ...CHART_MARGIN, bottom: 16 }}>
    <CartesianGrid stroke="var(--ui-border)" />
    <XAxis type="number" dataKey="x" name={plotLabel(mx, measures, data.labels)} stroke="var(--text-secondary)" tickFormatter={showNumber} label={{ value: plotLabel(mx, measures, data.labels), position: "insideBottom", offset: -8, fill: "var(--text-secondary)", fontSize: 12 }} />
    <YAxis type="number" dataKey="y" name={plotLabel(my, measures, data.labels)} width={VALUE_AXIS_WIDTH} stroke="var(--text-secondary)" tickFormatter={showNumber} />
    <ZAxis type="number" dataKey="z" range={mz ? [40, 900] : [80, 80]} />
    <Tooltip content={tooltip} />
    <Scatter data={points} name={plotLabel(my, measures, data.labels)} fill={seriesColor(0)} fillOpacity={0.75} onClick={click} cursor={click ? "pointer" : undefined} isAnimationActive={false} />
  </RechartsScatterChart></ChartBox>;
}
