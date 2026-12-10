import { useEffect, useMemo, useRef, useState, type CSSProperties } from 'react';
import { Background, Controls, Handle, Position, ReactFlow, type NodeProps } from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import { useResolvedTheme } from '../../hooks/useTheme';
import type { DbaPlan } from '../types';
import { formatPct, formatRows, initialViewport, layoutPlan, objectLabel, planGraph, rowsOut, type PlanFlowEdge, type PlanFlowNode } from './plan-model';
import { WarningIcon } from '../../lib/icons';

export interface PlanGraphProps {
  plan: DbaPlan;
  selectedId: string | null;
  onSelect: (id: string) => void;
}

/** A cost share as a background tint: hotter operators read hotter, from tokens only. */
export function heatStyle(pct: number | null): CSSProperties {
  if (pct === null || pct <= 0) return {};
  const share = Math.round(Math.min(100, pct) * 0.6);
  return { background: `color-mix(in srgb, var(--status-danger-surface) ${share}%, var(--ui-card))` };
}

function PlanOpNode({ data, selected }: NodeProps<PlanFlowNode>) {
  const { node, costPct, misestimate } = data;
  const object = objectLabel(node);
  const rows = rowsOut(node);
  const select = (data as { onSelect?: (id: string) => void }).onSelect;
  // Named by its own text, not an aria-label (WCAG 2.5.3: the name contains what is shown): one
  // screen-reader sentence that holds every visible piece, the visible pieces hidden from the tree.
  const description = [
    node.operator,
    object ? `on ${object}` : null,
    costPct !== null ? `${formatPct(costPct)} of the cost` : null,
    rows !== null ? formatRows(rows) : null,
    misestimate ? 'row estimate off by more than 10 times' : null,
    node.warnings.length > 0 ? `${node.warnings.length} warning${node.warnings.length > 1 ? 's' : ''}` : null,
  ].filter(Boolean).join(', ');
  return (
    <div
      className="dba-plan-node"
      data-selected={selected ? 'true' : undefined}
      data-misestimate={misestimate ? 'true' : undefined}
      data-plan-node={node.id}
      style={heatStyle(costPct)}
    >
      <Handle type="target" position={Position.Left} isConnectable={false} />
      <button type="button" className="dba-plan-node__button" aria-pressed={selected} onClick={() => select?.(node.id)}>
        <span className="bifrost-sr-only">{description}</span>
        <span className="dba-plan-node__op" aria-hidden="true">
          {node.warnings.length > 0 && <WarningIcon className="dba-plan-node__warn" size={12} />}
          {node.operator}
        </span>
        {object && <span className="dba-plan-node__object" aria-hidden="true">{object}</span>}
        <span className="dba-plan-node__meta" aria-hidden="true">
          {costPct !== null && <span className="dba-plan-node__cost">{formatPct(costPct)}</span>}
          {rows !== null && <span>{formatRows(rows)}</span>}
        </span>
      </button>
      <Handle type="source" position={Position.Right} isConnectable={false} />
    </div>
  );
}

const nodeTypes = { planOp: PlanOpNode };

/**
 * The plan as a graph (spec 2c): the statement at the left, data sources at the right, each
 * operator a focusable button naming its operator, object, cost share and rows; edges as wide
 * as log(rows); a misestimate over 10x outlined; warnings marked. Tab walks the operators in
 * plan order; Enter or a click selects one for the side panel.
 */
export function PlanGraph({ plan, selectedId, onSelect }: PlanGraphProps) {
  const theme = useResolvedTheme();
  const graph = useMemo(() => planGraph(plan), [plan]);
  const [laidOut, setLaidOut] = useState<{ nodes: PlanFlowNode[]; edges: PlanFlowEdge[] } | null>(null);
  const box = useRef<HTMLDivElement>(null);

  useEffect(() => {
    let live = true;
    setLaidOut(null);
    void layoutPlan(graph).then((g) => { if (live) setLaidOut(g); });
    return () => { live = false; };
  }, [graph]);

  const nodes = useMemo(
    () => (laidOut?.nodes ?? graph.nodes).map((n) => ({
      ...n,
      selected: n.id === selectedId,
      data: { ...n.data, onSelect },
      selectable: false,
      draggable: false,
      focusable: false,
    })),
    [laidOut, graph, selectedId, onSelect],
  );

  // Placed once the layout is in and the box has a size; the ReactFlow is keyed on it, so this is
  // where it opens, and the user's pan and zoom are theirs after that.
  const viewport = useMemo(() => {
    const rect = laidOut ? box.current?.getBoundingClientRect() : undefined;
    return rect && laidOut ? initialViewport(laidOut.nodes, rect.width, rect.height) : undefined;
  }, [laidOut]);

  return (
    <div ref={box} className="dba-plan-graph" data-laid-out={laidOut ? 'true' : 'false'}>
      <ReactFlow
        key={laidOut ? 'laid-out' : 'pending'}
        nodes={nodes}
        edges={laidOut?.edges ?? graph.edges}
        nodeTypes={nodeTypes}
        forceColorMode={theme}
        nodesConnectable={false}
        edgesFocusable={false}
        fitView={!viewport}
        defaultViewport={viewport}
        minZoom={0.1}
      >
        <Controls showInteractive={false} />
        <Background />
      </ReactFlow>
    </div>
  );
}
