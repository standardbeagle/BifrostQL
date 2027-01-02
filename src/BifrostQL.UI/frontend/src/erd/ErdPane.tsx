import { useEffect, useMemo, useState } from 'react';
import { BaseEdge, EdgeLabelRenderer, Handle, Position, ReactFlow, Background, Controls, MiniMap, getBezierPath, useNodesInitialized, useReactFlow, type EdgeProps, type NodeProps } from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import type { GraphQLFetcher } from '@standardbeagle/edit-db';
import { tableLabels, tableTitle } from '@bifrostql/react';
import type { ErdSchemaTable, ErdTable as Table } from './types';
import { useResolvedTheme } from '../hooks/useTheme';
import type { ResolvedTheme } from '../lib/theme';
import { saveBlobFile } from '../lib/save-file';
import { IntegerInput } from '../lib/IntegerInput';
import { edgeLabelWidth, layoutErd, mapSchemaToErd, neighborhood, schemaName, type ErdEdge, type ErdGraph } from './model';

export const GET_ERD_SCHEMA = `query ErdSchema { _dbSchema { schema dbName graphQlName labelColumn primaryKeys isEditable metadata { key value } columns { dbName graphQlName paramType dbType isPrimaryKey isIdentity isNullable isReadOnly metadata { key value } } multiJoins { name fieldName sourceColumnNames destinationTable destinationColumnNames relationshipKind isPolymorphic polymorphicTypeColumn polymorphicTypeValue } singleJoins { name fieldName sourceColumnNames destinationTable destinationColumnNames relationshipKind isPolymorphic polymorphicTypeColumn polymorphicTypeValue } manyToManyJoins { name targetTable junctionTable junctionTargetField sourceColumnNames junctionSourceColumnNames junctionTargetColumnNames targetColumnNames hasPayload } } }`;

/**
 * Matches edit-db's schema normalization before graph mapping consumes it. A
 * table is labelled by react's one table-list rule (`tableLabels`), so
 * `dbo.Customer` and `sales.Customer` read "Customer (dbo)" and
 * "Customer (sales)" on their boxes and in the Table select, not two
 * identical "Customer" entries.
 */
export function normalizeErdSchema(tables: ErdSchemaTable[]): Table[] {
  const labels = tableLabels(tables.map((table) => ({ name: table.dbName, schema: table.schema, title: tableTitle(table) })));
  return tables.map((table, index) => ({
    ...table,
    name: table.graphQlName,
    label: labels[index],
    columns: table.columns.map((column) => ({ ...column, name: column.graphQlName })),
  }));
}

// "PK —" read as a key column named "—". A table with no key (a view, or a
// heap table) says so, and that its rows cannot be edited.
const keyText = (table: Table) => (table.primaryKeys.length ? `PK ${table.primaryKeys.join(', ')}` : 'No primary key (read-only)');

function TableNode({ data }: NodeProps) {
  const { table, onOpenTable } = data as unknown as { table: Table; onOpenTable: (name: string) => void };
  const [expanded, setExpanded] = useState(false);
  // React Flow derives every edge's endpoints from the node's handles. Without
  // them no relationship line can attach, so the diagram degrades silently to a
  // set of unconnected boxes. The ELK layout runs left-to-right, so the parent
  // side is the left handle and the child side the right one.
  return <div className="erd-table-node"><Handle type="target" position={Position.Left} isConnectable={false} /><Handle type="source" position={Position.Right} isConnectable={false} /><button type="button" className="erd-table-node__open" onClick={() => onOpenTable(table.name)} title={`Open ${table.name} in editor`}><strong>{table.label || table.name}</strong><span className="erd-pk">{keyText(table)}</span></button><button type="button" className="erd-table-node__columns" onClick={() => setExpanded((value) => !value)} aria-expanded={expanded}>{expanded ? 'Hide columns' : `Columns (${table.columns.length})`}</button>{expanded && <ul>{table.columns.map((column) => <li key={column.name}>{column.name}</li>)}</ul>}</div>;
}

/**
 * A self-referencing foreign key (`parent_id` pointing at its own table) leaves
 * both endpoints on the same node, and `getBezierPath` then returns a nearly
 * flat curve that lies entirely INSIDE that node's box. React Flow paints node
 * divs after the edge layer with `pointer-events: all`, so the node always wins
 * hit-testing and the edge — line and hover target alike — is unreachable.
 * Route the loop above the node instead, clear of its box.
 */
const SELF_LOOP_HEIGHT = 90;
function selfLoopPath(sourceX: number, sourceY: number, targetX: number, targetY: number): [string, number, number] {
  const apexY = sourceY - SELF_LOOP_HEIGHT;
  // Cubic control points sit a full loop-height above the endpoints, so the
  // curve's own apex clears the node's half-height with room for the label.
  return [
    `M ${sourceX},${sourceY} C ${sourceX + 60},${apexY} ${targetX - 60},${apexY} ${targetX},${targetY}`,
    (sourceX + targetX) / 2,
    sourceY - SELF_LOOP_HEIGHT * 0.75,
  ];
}

/** A focusable edge keeps the relationship's join mapping discoverable without editing it. */
function RelationshipEdge({ id, data, source, target, sourceX, sourceY, sourcePosition, targetX, targetY, targetPosition, markerEnd, style, label }: EdgeProps) {
  const [showColumns, setShowColumns] = useState(false);
  const [path, labelX, labelY] = source === target
    ? selfLoopPath(sourceX, sourceY, targetX, targetY)
    : getBezierPath({ sourceX, sourceY, sourcePosition, targetX, targetY, targetPosition });
  const columns = (data as ErdEdge['data'] | undefined)?.columns ?? 'Join columns unavailable';
  return <g data-erd-edge={id} data-label-x={labelX} data-label-y={labelY}>
    {/* The edge's own label (M2M junction, polymorphic discriminator) is drawn
        by BaseEdge only when it is handed over: a custom edge type receives it
        as a prop and React Flow does not render it for us. */}
    <BaseEdge path={path} markerEnd={markerEnd} style={style} />
    <path d={path} fill="none" stroke="transparent" strokeWidth={20} tabIndex={0} role="img" aria-label={`Relationship join columns: ${columns}`} onMouseEnter={() => setShowColumns(true)} onMouseLeave={() => setShowColumns(false)} onFocus={() => setShowColumns(true)} onBlur={() => setShowColumns(false)} />
    {/*
      z-index is inline and load-bearing, not decoration: the edge-label layer
      is a SIBLING that precedes `.react-flow__nodes` in the same stacking
      context, and every node div carries `z-index: 0`. At the default `auto`
      the tooltip renders but is painted over by the node boxes it sits between,
      which is how the join columns stayed invisible in the running app.
    */}
    {/* The label (M2M junction, polymorphic discriminator) is an HTML label in
        the edge-label layer, above the nodes (z-index, see the tooltip below).
        Drawn by BaseEdge it was SVG text under the node boxes, and a label
        longer than the gap between two nodes was clipped by them ("/2M via
        Product Tag", UI-038). */}
    {label ? <EdgeLabelRenderer><div className="erd-edge-label" style={{ zIndex: 5, transform: `translate(-50%, -50%) translate(${labelX}px,${labelY}px)` }}>{label}</div></EdgeLabelRenderer> : null}
    {showColumns && <EdgeLabelRenderer><div className="erd-edge-tooltip" role="tooltip" style={{ zIndex: 10, transform: `translate(-50%, -50%) translate(${labelX}px,${labelY}px)` }}>Join columns: {columns}</div></EdgeLabelRenderer>}
  </g>;
}

const edgeTypes = { relationship: RelationshipEdge };

/** Pairs each drawn path with its edge: dashes (polymorphic lines animate dashed), arrowhead, label and where it sits. */
function drawnEdges(edges: readonly ErdEdge[]): ErdExportEdge[] {
  const byId = new Map(edges.map((edge) => [edge.id, edge]));
  return [...document.querySelectorAll<SVGGElement>('.erd-canvas [data-erd-edge]')].flatMap((group) => {
    const edge = byId.get(group.dataset.erdEdge ?? '');
    const d = group.querySelector('.react-flow__edge-path')?.getAttribute('d');
    if (!edge || !d) return [];
    const dashes = edge.animated ? '5' : (edge.style?.strokeDasharray as string | undefined);
    return [{ d, dashes, arrow: Boolean(edge.markerEnd), label: edge.label as string | undefined, labelX: Number(group.dataset.labelX), labelY: Number(group.dataset.labelY) }];
  });
}

/**
 * Fits the viewport to what is shown whenever the shown set changes (a table filter, a hop
 * count, a schema cluster), not only on mount: `<ReactFlow fitView>` fits once, so picking
 * one table out of 269 left the viewport on the old layout's corner and the canvas looked
 * empty (its nodes sat thousands of pixels away). It waits for the nodes to be measured, and
 * for the frame after, so it fits the new node set rather than the one being replaced.
 */
function FitToShown({ shown }: { shown: string }) {
  const { fitView } = useReactFlow();
  const measured = useNodesInitialized();
  useEffect(() => {
    if (!measured) return undefined;
    const frame = requestAnimationFrame(() => { void fitView({ padding: 0.15 }); });
    return () => cancelAnimationFrame(frame);
  }, [shown, measured, fitView]);
  return null;
}

/** The N-hop box's range: past 10 hops a neighbourhood is most of any schema. */
const MAX_HOPS = 10;
const NODE_WIDTH = 220;
const NODE_HEIGHT = 90;
const EXPORT_PADDING = 100;
const escapeXml = (text: string) => text.replace(/[<>&"']/g, (c) => ({ '<': '&lt;', '>': '&gt;', '&': '&amp;', '"': '&quot;', "'": '&apos;' }[c] as string));

/** What the exporter needs from a placed node: React Flow's measured size wins over the layout box. */
export interface ErdExportNode { id: string; position: { x: number; y: number }; measured?: { width?: number; height?: number }; data: Table; }

/** One relationship line of the export: the path React Flow drew and what tells its kind apart. */
export interface ErdExportEdge { d: string; dashes?: string; arrow?: boolean; label?: string; labelX?: number; labelY?: number; }

/** The colours of an exported diagram. */
export interface ErdExportPalette { background: string; card: string; cardBorder: string; edge: string; title: string; key: string; }

/**
 * Export palettes, one per theme. The exported image is a standalone file read
 * outside the app (a document, a slide), so it carries literal colours rather
 * than the app's CSS tokens; each pair keeps the title and key text above
 * WCAG AA on its card. The export follows the theme on screen.
 */
export const ERD_EXPORT_PALETTES: Record<ResolvedTheme, ErdExportPalette> = {
  light: { background: '#ffffff', card: '#ffffff', cardBorder: '#94a3b8', edge: '#64748b', title: '#0f172a', key: '#475569' },
  dark: { background: '#0f172a', card: '#1e293b', cardBorder: '#475569', edge: '#94a3b8', title: '#f8fafc', key: '#b4c0d2' },
};

/**
 * A self-contained SVG of the diagram: the relationship paths React Flow drew
 * (flow coordinates), with their arrowheads, dashes and labels, plus a box per
 * table with its name and key. React Flow's
 * own edge layer is an SVG but the table cards are HTML, so serializing that
 * layer alone exports lines with no tables.
 */
export function buildErdExportSvg(nodes: readonly ErdExportNode[], edges: readonly ErdExportEdge[], palette: ErdExportPalette = ERD_EXPORT_PALETTES.light): string {
  const boxes = nodes.map((node) => ({ node, w: node.measured?.width ?? NODE_WIDTH, h: node.measured?.height ?? NODE_HEIGHT }));
  const minX = Math.min(0, ...boxes.map((b) => b.node.position.x)) - EXPORT_PADDING;
  const minY = Math.min(0, ...boxes.map((b) => b.node.position.y)) - EXPORT_PADDING;
  const maxX = Math.max(0, ...boxes.map((b) => b.node.position.x + b.w)) + EXPORT_PADDING;
  const maxY = Math.max(0, ...boxes.map((b) => b.node.position.y + b.h)) + EXPORT_PADDING;
  const width = Math.ceil(maxX - minX);
  const height = Math.ceil(maxY - minY);
  const arrow = `<defs><marker id="erd-arrow" viewBox="0 0 10 10" refX="10" refY="5" markerWidth="10" markerHeight="10" markerUnits="userSpaceOnUse" orient="auto"><path d="M0 0L10 5L0 10z" fill="${palette.edge}"/></marker></defs>`;
  const paths = edges.map((edge) => `<path d="${escapeXml(edge.d)}" fill="none" stroke="${palette.edge}" stroke-width="1.5"${edge.dashes ? ` stroke-dasharray="${escapeXml(edge.dashes)}"` : ''}${edge.arrow ? ' marker-end="url(#erd-arrow)"' : ''}/>`).join('');
  const cards = boxes.map(({ node, w, h }) => {
    const { x, y } = node.position;
    const title = escapeXml(node.data.label || node.data.name);
    const pk = escapeXml(keyText(node.data));
    return `<g><rect x="${x}" y="${y}" width="${w}" height="${h}" rx="6" fill="${palette.card}" stroke="${palette.cardBorder}"/><text x="${x + 10}" y="${y + 24}" font-family="sans-serif" font-size="14" font-weight="600" fill="${palette.title}">${title}</text><text x="${x + 10}" y="${y + 46}" font-family="sans-serif" font-size="12" fill="${palette.key}">${pk}</text></g>`;
  }).join('');
  // Last, above the cards, as on screen: a label is wider than a short line.
  const labels = edges.map(({ label, labelX = 0, labelY = 0 }) => {
    if (!label) return '';
    const width = edgeLabelWidth(label);
    return `<g><rect x="${labelX - width / 2}" y="${labelY - 9}" width="${width}" height="18" rx="4" fill="${palette.background}" stroke="${palette.cardBorder}"/><text x="${labelX}" y="${labelY + 4}" text-anchor="middle" font-family="sans-serif" font-size="11" fill="${palette.title}">${escapeXml(label)}</text></g>`;
  }).join('');
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}" viewBox="${minX} ${minY} ${width} ${height}"><rect x="${minX}" y="${minY}" width="${width}" height="${height}" fill="${palette.background}"/>${arrow}${paths}${cards}${labels}</svg>`;
}

export interface ErdPaneProps {
  fetcher: GraphQLFetcher;
  onOpenTable: (name: string) => void;
  /** One-shot focus request from the shell ("Open in ERD"): pre-selects this
   *  table's neighborhood once the graph has loaded. Consumed via the callback
   *  so a pane remount cannot replay it (same contract as ChartPane's
   *  initialDefinition). */
  initialFilter?: string | null;
  onInitialFilterConsumed?: () => void;
}
export function ErdPane({ fetcher, onOpenTable, initialFilter, onInitialFilterConsumed }: ErdPaneProps) {
  const [graph, setGraph] = useState<ErdGraph>({ nodes: [], edges: [] });
  const theme = useResolvedTheme();
  const [filter, setFilter] = useState('');
  const [hops, setHops] = useState(1);
  const [cluster, setCluster] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [exportStatus, setExportStatus] = useState<string | null>(null);
  useEffect(() => { let active = true; fetcher.query<{ _dbSchema: ErdSchemaTable[] }>(GET_ERD_SCHEMA).then((result) => layoutErd(mapSchemaToErd(normalizeErdSchema(result._dbSchema)))).then((next) => { if (active) setGraph(next); }).catch((reason: Error) => { if (active) setError(reason.message); }); return () => { active = false; }; }, [fetcher]);
  // Apply the shell's focus request once the graph is in. A table with no box
  // (junction tables are folded away, names can drift) shows the whole diagram,
  // never an earlier request's neighbourhood. A schema cluster picked before
  // would hide a table of another schema, so the request leaves it too.
  useEffect(() => {
    if (!initialFilter || graph.nodes.length === 0) return;
    setFilter(graph.nodes.some((node) => node.id === initialFilter) ? initialFilter : '');
    setCluster('');
    onInitialFilterConsumed?.();
  }, [initialFilter, graph, onInitialFilterConsumed]);
  const schemaNames = useMemo(() => [...new Set(graph.nodes.map((node) => schemaName(node.data)))], [graph]);
  const clustered = useMemo(() => cluster ? { nodes: graph.nodes.filter((node) => schemaName(node.data) === cluster), edges: graph.edges.filter((edge) => graph.nodes.find((node) => node.id === edge.source && schemaName(node.data) === cluster) && graph.nodes.find((node) => node.id === edge.target && schemaName(node.data) === cluster)) } : graph, [cluster, graph]);
  const display = useMemo(() => filter ? neighborhood(clustered, filter, hops) : clustered, [clustered, filter, hops]);
  const nodes = useMemo(() => display.nodes.map((node) => ({ ...node, data: { table: node.data, onOpenTable } })), [display.nodes, onOpenTable]);
  const edges = useMemo(() => display.edges.map((edge) => ({ ...edge, type: 'relationship' })), [display.edges]);
  const shown = useMemo(() => display.nodes.map((node) => node.id).join('\u0000'), [display.nodes]);
  const exportPng = async () => { const blob = new Blob([buildErdExportSvg(display.nodes, drawnEdges(display.edges), ERD_EXPORT_PALETTES[theme])], { type: 'image/svg+xml' }); const image = new Image(); image.onload = () => { const canvas = document.createElement('canvas'); canvas.width = image.width || 1200; canvas.height = image.height || 800; canvas.getContext('2d')?.drawImage(image, 0, 0); canvas.toBlob((png) => { if (!png) { setExportStatus('Export failed: the diagram could not be drawn.'); return; } saveBlobFile('bifrostql-erd.png', png).then((path) => setExportStatus(path ? `Saved ${path}` : null)).catch((reason: unknown) => setExportStatus(`Export failed: ${reason instanceof Error ? reason.message : String(reason)}`)); }, 'image/png'); }; image.src = URL.createObjectURL(blob); };
  if (error) return <div role="alert">Could not load diagram: {error}</div>;
  return <section className="erd-pane"><div className="erd-toolbar bifrost-controls" role="group" aria-label="Diagram tools"><label>Table <select value={filter} onChange={(event) => setFilter(event.target.value)}><option value="">All tables</option>{graph.nodes.map((node) => <option key={node.id} value={node.id}>{node.data.label || node.id}</option>)}</select></label><label>N-hop <IntegerInput aria-label="N-hop neighbors" fieldName="N-hop" min={1} max={MAX_HOPS} value={hops} onValueChange={(n) => { if (n !== null) setHops(n); }} /></label>{graph.nodes.length > 100 && <label>Schema cluster <select value={cluster} onChange={(event) => setCluster(event.target.value)}><option value="">All schemas</option>{schemaNames.map((name) => <option key={name}>{name}</option>)}</select></label>}<button type="button" className="bifrost-btn" onClick={() => { setExportStatus(null); void exportPng(); }}>Export PNG</button><span role="status">{exportStatus}</span></div><div className="erd-canvas"><ReactFlow nodes={nodes} edges={edges} nodeTypes={{ table: TableNode }} edgeTypes={edgeTypes} forceColorMode={theme} fitView><FitToShown shown={shown} /><MiniMap /><Controls /><Background /></ReactFlow></div></section>;
}
