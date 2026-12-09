import type { ChartVisualProps } from "./types";
import { VisualPlaceholder } from "./VisualPlaceholder";

/** The scatter (and bubble) visual: a placeholder until it is built, so a definition naming it still opens. */
export function ScatterChart({ fill }: ChartVisualProps) {
  return <VisualPlaceholder type="scatter" fill={fill} />;
}
