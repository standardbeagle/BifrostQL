/**
 * The sankey node and link shapes the Charts pane draws, shared with the
 * Performance pane's flow diagrams (dba/viz). Moved here from ChartPane.tsx
 * unchanged.
 */
import { pointKey } from "./chart-model";
import type { GroupKey } from "../lib/group-key";

/** A node bar's colour: the Charts pane palette's first entry. */
export const SANKEY_NODE_FILL = "var(--accent-action)";

/**
 * The space around a sankey. The labels sit inside the outer bars, so the sides
 * need no room for them. Margins wider than the box leave Recharts a negative
 * width, and it then draws the flow from right to left.
 */
export const SANKEY_MARGIN = { top: 16, right: 8, bottom: 16, left: 8 };

// Recharts draws sankey node RECTANGLES only; the label is the custom shape's
// job. Labels sit INWARD (source column labels right of its bar, target column
// labels left of its bar) — the conventional sankey look, verified against the
// recorded demo. Column detection: recharts' `payload.sourceLinks` holds the
// links ARRIVING at a node (despite the name), so an empty list marks the
// source column. Exact for the two-column flows this chart type builds.
export function SankeyNodeShape(props: {
  x?: number; y?: number; width?: number; height?: number;
  payload?: { name?: string; sourceLinks?: unknown[] };
  /** The bar colour; the Charts pane's first series colour by default. */
  fill?: string;
}) {
  const { x = 0, y = 0, width = 0, height = 0, payload, fill = SANKEY_NODE_FILL } = props;
  const isSourceColumn = (payload?.sourceLinks?.length ?? 0) === 0;
  return <g>
    <rect x={x} y={y} width={width} height={height} fill={fill} fillOpacity={0.9} />
    <text x={isSourceColumn ? x + width + 6 : x - 6} y={y + height / 2}
      textAnchor={isSourceColumn ? "start" : "end"} dominantBaseline="middle"
      fill="var(--text-secondary)" fontSize={12}>{payload?.name ?? ""}</text>
  </g>;
}

// Recharts computes the ribbon geometry and clones this element with it; the
// shape only draws the default bezier — it exists so a band can take a CLICK
// (the stock link object cannot), which is what makes a sankey navigable:
// clicking a flow drills to the grid filtered to that source/target pair.
export function SankeyLinkShape(props: {
  sourceX?: number; targetX?: number; sourceY?: number; targetY?: number;
  sourceControlX?: number; targetControlX?: number; linkWidth?: number;
  payload?: { source?: { name?: string; key?: string | null }; target?: { name?: string; key?: string | null } };
  onDrillFlow?: (source: GroupKey, target: GroupKey) => void;
}) {
  const { sourceX = 0, targetX = 0, sourceY = 0, targetY = 0, sourceControlX = 0, targetControlX = 0, linkWidth = 0, payload, onDrillFlow } = props;
  // A labelled node drills to the value behind it, not to its label.
  // A NULL node's key is null: it drills to `_null`, never to its "(null)" label.
  const source = payload?.source ? pointKey(payload.source) : undefined;
  const target = payload?.target ? pointKey(payload.target) : undefined;
  const drill = onDrillFlow && source !== undefined && target !== undefined
    ? () => onDrillFlow(source, target)
    : undefined;
  return <path
    className="bifrost-sankey-link"
    d={`M${sourceX},${sourceY}C${sourceControlX},${sourceY} ${targetControlX},${targetY} ${targetX},${targetY}`}
    fill="none" stroke="var(--accent-action)" strokeOpacity={0.35} strokeWidth={linkWidth}
    style={drill ? { cursor: "pointer" } : undefined} onClick={drill} />;
}
