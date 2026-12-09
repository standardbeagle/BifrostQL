import type { ChartVisualProps } from "./types";
import { VisualPlaceholder } from "./VisualPlaceholder";

/** The waterfall visual: a placeholder until it is built, so a definition naming it still opens. */
export function WaterfallChart({ fill }: ChartVisualProps) {
  return <VisualPlaceholder type="waterfall" fill={fill} />;
}
