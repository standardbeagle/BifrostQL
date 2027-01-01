import type { ComponentType } from "react";
import type { ChartData, ChartDefinitionV2, ChartDrillFilter, ChartMeasure, ChartType } from "./chart-model";
import { CartesianChart } from "./visuals/CartesianChart";
import { FunnelChart } from "./visuals/FunnelChart";
import { GaugeChart } from "./visuals/GaugeChart";
import { KpiCard } from "./visuals/KpiCard";
import { PieChartVisual } from "./visuals/PieChart";
import { SankeyChart } from "./visuals/SankeyChart";
import { ScatterChart } from "./visuals/ScatterChart";
import { TreemapChart } from "./visuals/TreemapChart";
import type { ChartVisualProps } from "./visuals/types";
import { VisualPlaceholder } from "./visuals/VisualPlaceholder";
import { WaterfallChart } from "./visuals/WaterfallChart";
import "./visuals/visuals.css";

const Pending = ({ type, fill }: ChartVisualProps) => <VisualPlaceholder type={type} fill={fill} />;

/**
 * The visual that draws each chart type. One entry per type, so adding a
 * visual family is one file and one line here.
 */
export const CHART_VISUALS: Record<ChartType, ComponentType<ChartVisualProps>> = {
  bar: CartesianChart, line: CartesianChart, area: CartesianChart,
  "bar-stacked": CartesianChart, "bar-100": CartesianChart, "area-stacked": CartesianChart, combo: CartesianChart,
  pie: PieChartVisual, sankey: SankeyChart,
  treemap: TreemapChart, scatter: ScatterChart, funnel: FunnelChart, waterfall: WaterfallChart, kpi: KpiCard, gauge: GaugeChart,
};

/** One chart, drawn by its type's visual: the Charts pane's preview and a dashboard tile's body. */
export function ChartPreview({ type, data, measures, dimensions, definition, onDrill, fill }: { type: ChartType; data: ChartData; measures: ChartMeasure[]; dimensions?: string[]; definition?: ChartDefinitionV2; onDrill?: (filters: ChartDrillFilter[]) => void; fill?: boolean }) {
  const Visual = CHART_VISUALS[type] ?? Pending;
  const visual = <Visual type={type} data={data} measures={measures} dimensions={dimensions ?? []} definition={definition} onDrill={onDrill} fill={fill} />;
  // Said here, so the pane, a dashboard tile and an Assistant card all say it.
  return data.incomplete ? <><p role="status" className="bifrost-pane-hint">{data.incomplete}</p>{visual}</> : visual;
}
