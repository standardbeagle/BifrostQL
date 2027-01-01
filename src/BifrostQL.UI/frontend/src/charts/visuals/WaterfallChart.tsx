import { useState } from "react";
import { Bar, BarChart, CartesianGrid, Cell, ReferenceLine, Tooltip, XAxis, YAxis } from "recharts";
import type { ChartData, ChartMeasure } from "../chart-model";
import type { GroupKey } from "../../lib/group-key";
import { categoryAxisLayout } from "../chart-axis";
import { GAIN_COLOR, LOSS_COLOR, OTHER_COLOR } from "../palette";
import { formatPlotted, plotKey, plotLabel } from "../derived-measures";
import { categoryClick } from "./CartesianChart";
import { CategoryTick, CHART_MARGIN, ChartBox, showNumber, VALUE_AXIS_WIDTH } from "./chart-frame";
import type { ChartVisualProps } from "./types";

export interface WaterfallStep {
  category: string; key?: GroupKey; range?: [string, string];
  /** The bar's bottom and top. */
  span: [number, number];
  delta: number;
  /** The running total after this step. */
  end: number;
  kind: "up" | "down" | "total";
}

/**
 * Each group as a step from the running total before it, then a final Total
 * bar. The steps add the groups up, so only a count or a sum over every group
 * may be drawn: a top-N cut or an average is refused with the reason.
 */
export function waterfallSteps(data: ChartData, measure: ChartMeasure): { steps: WaterfallStep[] } | { refused: string } {
  if (data.kind !== "cartesian") return { steps: [] };
  if (data.incomplete) return { refused: "A waterfall adds up every group, and the server did not return them all." };
  if (data.truncated) return { refused: "A waterfall adds up every group, and this chart shows only its top groups. Remove Top N to draw it." };
  if (measure.derived || (measure.op !== "count" && measure.op !== "sum")) return { refused: "A waterfall adds its steps up, so its measure must be a count or a sum." };
  const key = plotKey(measure);
  let total = 0;
  const steps: WaterfallStep[] = data.points.map((point) => {
    const delta = point.values[key] ?? 0;
    const start = total;
    total += delta;
    return { category: point.category, ...(point.key !== undefined ? { key: point.key } : {}), ...(point.range ? { range: point.range } : {}), span: [Math.min(start, total), Math.max(start, total)], delta, end: total, kind: delta < 0 ? "down" : "up" };
  });
  steps.push({ category: "Total", span: [Math.min(0, total), Math.max(0, total)], delta: total, end: total, kind: "total" });
  return { steps };
}

/** A rise is a gain and a fall a loss: the diverging arms the pivot's colour scale gives the same signs. */
export const STEP_COLOR: Record<WaterfallStep["kind"], string> = { up: GAIN_COLOR, down: LOSS_COLOR, total: OTHER_COLOR };

/** A waterfall of the first measure: rises and falls in the drawn order, then the total. */
export function WaterfallChart(props: ChartVisualProps) {
  const { data, measures, fill } = props;
  const [boxWidth, setBoxWidth] = useState(0);
  const measure = measures[0] ?? { op: "count" as const };
  const result = waterfallSteps(data, measure);
  if ("refused" in result) return <p className="bifrost-chart-placeholder" role="status">{result.refused}</p>;
  const click = categoryClick(props);
  const axis = categoryAxisLayout(result.steps.map((step) => step.category), boxWidth - CHART_MARGIN.left - CHART_MARGIN.right - VALUE_AXIS_WIDTH);
  const tooltip = (_: unknown, __: unknown, entry: { payload?: WaterfallStep }) => {
    const step = entry?.payload;
    if (!step) return "";
    return step.kind === "total" ? formatPlotted(measure, step.end) : `${step.delta >= 0 ? "+" : ""}${formatPlotted(measure, step.delta)} (to ${formatPlotted(measure, step.end)})`;
  };
  return <ChartBox fill={fill} onWidth={setBoxWidth}><BarChart data={result.steps} margin={CHART_MARGIN}>
    <CartesianGrid stroke="var(--ui-border)" />
    <XAxis dataKey="category" stroke="var(--text-secondary)" interval={axis.interval} height={axis.height} tick={<CategoryTick angle={axis.angle} maxChars={axis.maxChars} />} />
    <YAxis width={VALUE_AXIS_WIDTH} stroke="var(--text-secondary)" tickFormatter={showNumber} />
    <ReferenceLine y={0} stroke="var(--text-secondary)" />
    <Tooltip formatter={tooltip} />
    <Bar dataKey="span" name={plotLabel(measure, measures, data.labels)} isAnimationActive={false} onClick={(entry: { payload?: WaterfallStep }) => { if (click && entry?.payload?.kind !== "total") click(entry); }} cursor={click ? "pointer" : undefined}>
      {result.steps.map((step, index) => <Cell key={index} fill={STEP_COLOR[step.kind]} />)}
    </Bar>
  </BarChart></ChartBox>;
}
