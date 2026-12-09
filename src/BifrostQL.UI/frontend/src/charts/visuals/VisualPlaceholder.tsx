import type { ChartType } from "../chart-model";

const NAMES: Partial<Record<ChartType, string>> = {
  "bar-stacked": "stacked bar", "bar-100": "100% stacked bar", "area-stacked": "stacked area", combo: "combo",
  treemap: "treemap", scatter: "scatter", funnel: "funnel", waterfall: "waterfall", kpi: "KPI card", gauge: "gauge",
};

/**
 * What a chart type this build cannot draw yet shows: a definition saved by a
 * newer build still opens, says what it is, and can be switched to a type
 * that draws.
 */
export function VisualPlaceholder({ type, fill }: { type: ChartType; fill?: boolean }) {
  return <p className={`bifrost-chart-placeholder${fill ? " bifrost-chart-placeholder--fill" : ""}`} role="status">
    This version can't draw a {NAMES[type] ?? type} chart yet. Choose another chart type.
  </p>;
}
