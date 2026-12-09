import type { ChartVisualProps } from "./types";
import { VisualPlaceholder } from "./VisualPlaceholder";

/** The KPI card visual: a placeholder until it is built, so a definition naming it still opens. */
export function KpiCard({ fill }: ChartVisualProps) {
  return <VisualPlaceholder type="kpi" fill={fill} />;
}
