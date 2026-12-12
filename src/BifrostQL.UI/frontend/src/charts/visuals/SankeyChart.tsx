import { Sankey, Tooltip } from "recharts";
import { drillFilter } from "../chart-model";
import type { GroupKey } from "../../lib/group-key";
import { SankeyLinkShape, SankeyNodeShape } from "../sankey-shapes";
import { ChartBox, showNumber } from "./chart-frame";
import type { ChartVisualProps } from "./types";

/** A flow from the category column to the series column; a band drills to both ends. */
export function SankeyChart({ data, dimensions, onDrill, fill }: ChartVisualProps) {
  if (data.kind !== "sankey") return null;
  const [dimension, flowDimension] = dimensions;
  const drillFlow = onDrill && dimension && flowDimension
    ? (source: GroupKey, target: GroupKey) => onDrill([drillFilter(dimension, source), drillFilter(flowDimension, target)])
    : undefined;
  // Recharts lays a sankey out itself from nodes+indexed links; no axes apply.
  return <ChartBox fill={fill}>
    <Sankey data={{ nodes: data.nodes, links: data.links }} nodePadding={24}
      node={<SankeyNodeShape />}
      link={<SankeyLinkShape onDrillFlow={drillFlow} />}
      margin={{ top: 16, right: 130, bottom: 16, left: 130 }}>
      <Tooltip formatter={showNumber} />
    </Sankey>
  </ChartBox>;
}
