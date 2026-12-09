import { Legend, Pie, PieChart as RechartsPieChart, Tooltip } from "recharts";
import { measureKey } from "../chart-model";
import { seriesColor } from "../palette";
import { categoryClick, chartRows } from "./CartesianChart";
import { ChartBox, showNumber } from "./chart-frame";
import type { ChartVisualProps } from "./types";

/** A pie of the first measure, one slice per category. */
export function PieChartVisual(props: ChartVisualProps) {
  const { data, measures, fill } = props;
  if (data.kind !== "cartesian") return null;
  const points = chartRows(data.points);
  const clickEntry = categoryClick(props);
  return <ChartBox fill={fill}><RechartsPieChart><Tooltip formatter={showNumber} /><Legend /><Pie data={points} dataKey={measureKey(measures[0] ?? { op: "count" })} nameKey="category" fill={seriesColor(0)} onClick={clickEntry} cursor={clickEntry ? "pointer" : undefined} /></RechartsPieChart></ChartBox>;
}
