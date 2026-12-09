import type { ChartVisualProps } from "./types";
import { VisualPlaceholder } from "./VisualPlaceholder";

/** The gauge visual: a placeholder until it is built, so a definition naming it still opens. */
export function GaugeChart({ fill }: ChartVisualProps) {
  return <VisualPlaceholder type="gauge" fill={fill} />;
}
