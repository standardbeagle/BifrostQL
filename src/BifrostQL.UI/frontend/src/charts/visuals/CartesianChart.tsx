import { useState } from "react";
import { Area, AreaChart, Bar, BarChart, CartesianGrid, ComposedChart, Legend, Line, LineChart, Tooltip, XAxis, YAxis } from "recharts";
import { drillFilter, pointKey, type ChartDrillFilter, type ChartMeasure } from "../chart-model";
import type { GroupKey } from "../../lib/group-key";
import { categoryAxisLayout } from "../chart-axis";
import { formatPercent, formatPlotted, plotKey, plotLabel, plotsPercent } from "../derived-measures";
import { seriesColor } from "../palette";
import { CategoryTick, CHART_MARGIN, ChartBox, showNumber, VALUE_AXIS_WIDTH } from "./chart-frame";
import type { ChartVisualProps } from "./types";

type ClickedEntry = { payload?: { category?: unknown; key?: unknown; range?: [string, string] }; category?: unknown; key?: unknown; range?: [string, string] } | undefined;

/** The value a clicked entry stands for (null is SQL NULL): recharts hands back the point as the entry or as its payload. */
function clickedKey(entry: ClickedEntry): GroupKey | undefined {
  const fromPayload = entry?.payload ? pointKey(entry.payload) : undefined;
  return fromPayload !== undefined ? fromPayload : entry ? pointKey(entry) : undefined;
}

/** A category's click as a drill: to its key (not its label), or to a time bucket's range. */
export function categoryClick({ dimensions, onDrill }: Pick<ChartVisualProps, "dimensions" | "onDrill">, extra?: () => ChartDrillFilter[]): ((entry: ClickedEntry) => void) | undefined {
  const dimension = dimensions[0];
  if (!onDrill || !dimension) return undefined;
  return (entry) => {
    const key = clickedKey(entry);
    if (key !== undefined) onDrill([drillFilter(dimension, key, entry?.payload?.range ?? entry?.range), ...(extra?.() ?? [])]);
  };
}

/** The mapped points in recharts' row shape: the category fields beside one value per measure key. */
export function chartRows(points: readonly { category: string; key?: GroupKey; range?: [string, string]; values: Record<string, number | null> }[]) {
  return points.map((point) => ({ category: point.category, key: point.key, range: point.range, ...point.values }));
}

const STACKED = new Set(["bar-stacked", "bar-100", "area-stacked"]);

/** What the chart plots: one series per measure, or per segment of a stacked chart's split column. */
interface PlotSeries { key: string; name: string; color: string; measure: ChartMeasure; as: "bar" | "line" | "area"; axis: "left" | "right"; segment?: GroupKey }

function plotSeries(props: ChartVisualProps): PlotSeries[] {
  const { type, data, measures } = props;
  if (data.kind !== "cartesian") return [];
  const first = measures[0] ?? { op: "count" as const };
  if (STACKED.has(type) && data.series) {
    const as = type === "area-stacked" ? "area" : "bar";
    return data.series.map((segment, index) => ({ key: segment.key, name: segment.label, color: seriesColor(index), measure: first, as, axis: "left", segment: segment.value }));
  }
  const base = type === "line" ? "line" : type === "area" || type === "area-stacked" ? "area" : "bar";
  return measures.map((measure, index) => ({
    key: plotKey(measure), name: plotLabel(measure, measures, data.labels), color: seriesColor(index), measure,
    as: type === "combo" ? measure.as ?? (index === 0 ? "bar" : "line") : base,
    axis: type === "combo" && measure.axis === "right" ? "right" : "left",
  }));
}

/**
 * Bar, line and area charts, their stacked and 100% stacked forms (one
 * segment per value of the Split by column), and the combo chart (each
 * measure as bars or a line, on the left or right axis). A derived measure
 * (percent of total, running total, change) plots under its own key.
 */
export function CartesianChart(props: ChartVisualProps) {
  const { type, data, fill } = props;
  const [boxWidth, setBoxWidth] = useState(0);
  if (data.kind !== "cartesian") return null;
  const points = chartRows(data.points);
  const series = plotSeries(props);
  const seriesColumn = props.dimensions[1];
  const stacked = STACKED.has(type);
  const expand = type === "bar-100";
  const percentLeft = expand || (series.length > 0 && series.filter((s) => s.axis === "left").every((s) => plotsPercent(s.measure)));
  const rightSeries = series.filter((s) => s.axis === "right");
  const percentRight = rightSeries.length > 0 && rightSeries.every((s) => plotsPercent(s.measure));
  const Chart = type === "combo" ? ComposedChart : type === "line" ? LineChart : type === "area" || type === "area-stacked" ? AreaChart : BarChart;
  const axis = categoryAxisLayout(points.map((point) => String(point.category ?? "")), boxWidth - CHART_MARGIN.left - CHART_MARGIN.right - VALUE_AXIS_WIDTH * (rightSeries.length ? 2 : 1));
  const tooltip = (value: unknown, name: unknown) => {
    const s = series.find((item) => item.name === name);
    return s && !stacked ? formatPlotted(s.measure, value) : showNumber(value);
  };
  const drawn = series.map((s) => {
    const click = categoryClick(props, s.segment !== undefined && seriesColumn ? () => [drillFilter(seriesColumn, s.segment as GroupKey)] : undefined);
    const common = { dataKey: s.key, name: s.name, yAxisId: s.axis, isAnimationActive: false };
    if (s.as === "bar") return <Bar key={s.key} {...common} fill={s.color} stackId={stacked ? "stack" : undefined} onClick={click} cursor={click ? "pointer" : undefined} />;
    if (s.as === "area") return <Area key={s.key} {...common} stroke={s.color} fill={s.color} stackId={stacked ? "stack" : undefined} />;
    return <Line key={s.key} {...common} stroke={s.color} strokeWidth={2} dot={false} />;
  });
  // The right margin keeps the last x tick's label (centred on the axis end) on the chart.
  return <ChartBox fill={fill} onWidth={setBoxWidth}><Chart data={points} margin={CHART_MARGIN} stackOffset={expand ? "expand" : undefined}>
    <CartesianGrid stroke="var(--ui-border)" />
    <XAxis dataKey="category" stroke="var(--text-secondary)" interval={axis.interval} height={axis.height} tick={<CategoryTick angle={axis.angle} maxChars={axis.maxChars} />} />
    <YAxis yAxisId="left" width={VALUE_AXIS_WIDTH} stroke="var(--text-secondary)" tickFormatter={percentLeft ? formatPercent : showNumber} />
    {rightSeries.length > 0 && <YAxis yAxisId="right" orientation="right" width={VALUE_AXIS_WIDTH} stroke="var(--text-secondary)" tickFormatter={percentRight ? formatPercent : showNumber} />}
    <Tooltip formatter={tooltip} /><Legend />
    {drawn}
  </Chart></ChartBox>;
}
