import type { ChartVisualProps } from "./types";
import { VisualPlaceholder } from "./VisualPlaceholder";

/** The funnel visual: a placeholder until it is built, so a definition naming it still opens. */
export function FunnelChart({ fill }: ChartVisualProps) {
  return <VisualPlaceholder type="funnel" fill={fill} />;
}
