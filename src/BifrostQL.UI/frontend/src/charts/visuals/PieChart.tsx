import { Cell, Legend, Pie, PieChart as RechartsPieChart, Tooltip } from "recharts";
import { measureKey } from "../chart-model";
import { seriesColor } from "../palette";
import { categoryClick, chartRows } from "./CartesianChart";
import { ChartBox, showNumber } from "./chart-frame";
import type { ChartVisualProps } from "./types";

/**
 * A pie of the first measure, one slice per category. Each slice takes the
 * next categorical colour so the legend tells slices apart; past the eighth
 * they share the "other" colour, and the legend and tooltip still name them.
 */
export function PieChartVisual(props: ChartVisualProps) {
  const { data, measures, fill } = props;
  if (data.kind !== "cartesian") return null;
  const points = chartRows(data.points);
  const clickEntry = categoryClick(props);
  return <ChartBox fill={fill}><RechartsPieChart><Tooltip formatter={showNumber} /><Legend /><Pie data={points} dataKey={measureKey(measures[0] ?? { op: "count" })} nameKey="category" onClick={clickEntry} cursor={clickEntry ? "pointer" : undefined}>{points.map((point, index) => <Cell key={`${point.key ?? point.category}-${index}`} fill={seriesColor(index)} />)}</Pie></RechartsPieChart></ChartBox>;
}
