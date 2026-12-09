import type { ChartVisualProps } from "./types";
import { VisualPlaceholder } from "./VisualPlaceholder";

/** The treemap visual: a placeholder until it is built, so a definition naming it still opens. */
export function TreemapChart({ fill }: ChartVisualProps) {
  return <VisualPlaceholder type="treemap" fill={fill} />;
}
