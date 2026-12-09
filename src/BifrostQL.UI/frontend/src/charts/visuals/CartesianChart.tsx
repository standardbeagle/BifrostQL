import { useState } from "react";
import { Area, AreaChart, Bar, BarChart, CartesianGrid, Legend, Line, LineChart, Tooltip, XAxis, YAxis } from "recharts";
import { drillFilter, measureKey, measureLabel } from "../chart-model";
import { categoryAxisLayout } from "../chart-axis";
import { seriesColor } from "../palette";
import { CategoryTick, CHART_MARGIN, ChartBox, showNumber, VALUE_AXIS_WIDTH } from "./chart-frame";
import type { ChartVisualProps } from "./types";

type ClickedEntry = { payload?: { category?: unknown; key?: unknown; range?: [string, string] }; category?: unknown; key?: unknown; range?: [string, string] } | undefined;

/** A category's click as a drill: to its key (not its label), or to a time bucket's range. */
export function categoryClick({ dimensions, onDrill }: Pick<ChartVisualProps, "dimensions" | "onDrill">): ((entry: ClickedEntry) => void) | undefined {
  const dimension = dimensions[0];
  if (!onDrill || !dimension) return undefined;
  return (entry) => {
    const category = entry?.payload?.key ?? entry?.key ?? entry?.payload?.category ?? entry?.category;
    if (typeof category === "string") onDrill([drillFilter(dimension, category, entry?.payload?.range ?? entry?.range)]);
  };
}

/** The mapped points in recharts' row shape: the category fields beside one value per measure key. */
export function chartRows(points: readonly { category: string; key?: string; range?: [string, string]; values: Record<string, number | null> }[]) {
  return points.map((point) => ({ category: point.category, key: point.key, range: point.range, ...point.values }));
}

/** Bar, line and area: one series per measure over the category axis. */
export function CartesianChart(props: ChartVisualProps) {
  const { type, data, measures, fill } = props;
  const [boxWidth, setBoxWidth] = useState(0);
  if (data.kind !== "cartesian") return null;
  const points = chartRows(data.points);
  const series = measures.map((measure, index) => ({ key: measureKey(measure), name: measureLabel(measure), color: seriesColor(index) }));
  const clickEntry = categoryClick(props);
  const Chart = type === "bar" ? BarChart : type === "line" ? LineChart : AreaChart;
  // Every category keeps a tick (T-05): recharts' default interval culled
  // labels that would overlap, so a narrow tile left bars unnamed.
  const axis = categoryAxisLayout(points.map((point) => String(point.category ?? "")), boxWidth - CHART_MARGIN.left - CHART_MARGIN.right - VALUE_AXIS_WIDTH);
  // The right margin keeps the last x tick's label (centred on the axis end) on the chart.
  return <ChartBox fill={fill} onWidth={setBoxWidth}><Chart data={points} margin={CHART_MARGIN}><CartesianGrid stroke="var(--ui-border)" /><XAxis dataKey="category" stroke="var(--text-secondary)" interval={axis.interval} height={axis.height} tick={<CategoryTick angle={axis.angle} maxChars={axis.maxChars} />} /><YAxis width={VALUE_AXIS_WIDTH} stroke="var(--text-secondary)" tickFormatter={showNumber} /><Tooltip formatter={showNumber} /><Legend />{series.map((s) => type === "bar" ? <Bar key={s.key} dataKey={s.key} name={s.name} fill={s.color} onClick={clickEntry} cursor={clickEntry ? "pointer" : undefined} /> : type === "line" ? <Line key={s.key} dataKey={s.key} name={s.name} stroke={s.color} /> : <Area key={s.key} dataKey={s.key} name={s.name} stroke={s.color} fill={s.color} />)}</Chart></ChartBox>;
}
