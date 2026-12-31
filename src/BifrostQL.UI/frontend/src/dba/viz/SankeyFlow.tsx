import { useId, useState } from 'react';
import { UTF8_BOM } from '@standardbeagle/edit-db';
import { ResponsiveContainer, Sankey, Tooltip } from 'recharts';
import { SankeyLinkShape, SankeyNodeShape } from '../../charts/sankey-shapes';
import { saveTextFileNative } from '../../lib/file-bridge';
import { bridgeErrorText } from '../../lib/native-bridge';
import { formatBytes } from '../bytes';
import { formatCount } from '../monitor/format';
import { flowCsv, flowRows, type Flow } from './flows';
import { plural } from '../../lib/plural';

const formatFlowValue = (flow: Flow, value: number) =>
  flow.unit === 'bytes' ? formatBytes(value) : `${formatCount(value)} ${flow.unit}`;

/**
 * A flow drawn as a recharts sankey with the Charts pane's node and link shapes, its notes
 * (what is folded or dropped) and a data-table toggle: the table is the text equivalent and
 * what Copy / Save CSV write. Height grows with the busiest column so labels do not collide.
 */
export function SankeyFlow({ flow, title, fileName }: { flow: Flow; title: string; fileName: string }) {
  const [asTable, setAsTable] = useState(false);
  const [status, setStatus] = useState<string | null>(null);
  const tableId = useId();
  if (flow.links.length === 0) {
    return (
      <div className="dba-flow">
        <p role="status" className="dba-flow__empty">Nothing to draw for {title.toLowerCase()}.</p>
        {flow.notes.length > 0 && <ul className="dba-flow__notes">{flow.notes.map((note) => <li key={note}>{note}</li>)}</ul>}
      </div>
    );
  }
  const rows = flowRows(flow);
  const height = Math.max(280, Math.min(1400, columnHeight(flow) * 26 + 40));
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(flowCsv(flow));
      setStatus('Copied the flow as CSV.');
    } catch (err) {
      setStatus(`Could not copy: ${bridgeErrorText(err)}`);
    }
  };
  const save = async () => {
    try {
      const result = await saveTextFileNative(`${fileName}.csv`, UTF8_BOM + flowCsv(flow), `Save ${title}`);
      setStatus(result.saved ? `Saved ${result.path ?? 'the CSV'}.` : null);
    } catch (err) {
      setStatus(`Could not save: ${bridgeErrorText(err)}`);
    }
  };
  return (
    <div className="dba-flow">
      <div className="dba-flow__toolbar">
        <button type="button" className="dba-dt-button" aria-pressed={asTable} aria-controls={tableId} onClick={() => setAsTable((v) => !v)}>
          {asTable ? 'Show diagram' : 'Show as table'}
        </button>
        <button type="button" className="dba-dt-button" onClick={() => void copy()}>Copy CSV</button>
        <button type="button" className="dba-dt-button" onClick={() => void save()}>Save CSV…</button>
        {status && <span role="status" className="dba-flow__status">{status}</span>}
      </div>
      {asTable ? (
        <table id={tableId} className="dba-mon-table">
          <caption className="dba-mon-sr">{title}</caption>
          <thead><tr><th scope="col">From</th><th scope="col">To</th><th scope="col">{flow.unit === 'bytes' ? 'Size' : flow.unit}</th></tr></thead>
          <tbody>
            {rows.map((row, i) => (
              <tr key={i}><td>{row.from}</td><td>{row.to}</td><td className="dba-num">{formatFlowValue(flow, row.value)}</td></tr>
            ))}
          </tbody>
        </table>
      ) : (
        <figure id={tableId} className="dba-flow__figure" aria-label={`${title}: ${plural(rows.length, 'flow')}. Use "Show as table" for the values.`} data-theme-palette="tokens">
          <ResponsiveContainer width="100%" height={height}>
            <Sankey
              data={{ nodes: flow.nodes.map((node) => ({ name: node.name })), links: flow.links }}
              nodePadding={14}
              nodeWidth={10}
              iterations={64}
              node={<SankeyNodeShape />}
              link={<SankeyLinkShape />}
              margin={{ top: 12, right: 160, bottom: 12, left: 160 }}
            >
              <Tooltip formatter={(value) => formatFlowValue(flow, Number(value))} />
            </Sankey>
          </ResponsiveContainer>
        </figure>
      )}
      {flow.notes.length > 0 && <ul className="dba-flow__notes">{flow.notes.map((note) => <li key={note}>{note}</li>)}</ul>}
    </div>
  );
}

/** The most nodes any one column of the sankey holds (its depth from a source). */
function columnHeight(flow: Flow): number {
  const depth = new Array<number>(flow.nodes.length).fill(0);
  // Links run left to right; relax until stable (the flow is acyclic, so |nodes| passes suffice).
  for (let pass = 0; pass < flow.nodes.length; pass++) {
    let changed = false;
    for (const link of flow.links) {
      if (depth[link.target] < depth[link.source] + 1) { depth[link.target] = depth[link.source] + 1; changed = true; }
    }
    if (!changed) break;
  }
  const counts = new Map<number, number>();
  for (const d of depth) counts.set(d, (counts.get(d) ?? 0) + 1);
  return Math.max(1, ...counts.values());
}
