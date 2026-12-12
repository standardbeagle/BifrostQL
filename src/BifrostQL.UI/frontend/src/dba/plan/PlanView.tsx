import { useCallback, useMemo, useState } from 'react';
import { isNativeSaveAvailable, saveTextFileNative } from '../../lib/file-bridge';
import { bridgeErrorText } from '../../lib/native-bridge';
import type { DbaPlanNode, DbaPlanResult } from '../types';
import { PlanGraph, heatStyle } from './PlanGraph';
import {
  downloadName,
  flattenPlan,
  formatPct,
  formatRows,
  icicle,
  isMisestimate,
  objectLabel,
  operatorRows,
  rowsOut,
  touchedObjects,
} from './plan-model';
import './plan.css';
import { WarningIcon } from '../../lib/icons';

type PlanTab = 'graph' | 'operators' | 'icicle' | 'raw';

const TABS: [PlanTab, string][] = [
  ['graph', 'Graph'],
  ['operators', 'Operators'],
  ['icicle', 'Icicle'],
  ['raw', 'Raw'],
];

function num(v: number | null, digits = 2): string {
  if (v === null) return '';
  return Math.abs(v) >= 1000 ? Math.round(v).toLocaleString() : String(Math.round(v * 10 ** digits) / 10 ** digits);
}

/** The selected operator: its numbers, predicates, output and every engine property. */
export function PlanNodeDetail({ node, hasCostModel }: { node: DbaPlanNode; hasCostModel: boolean }) {
  const object = objectLabel(node);
  const rows: [string, string][] = [
    ['Operator', node.operator],
    ...(node.logicalOperator ? [['Logical operator', node.logicalOperator] as [string, string]] : []),
    ...(object ? [['Object', object] as [string, string]] : []),
    ...(hasCostModel ? [['Cost share', formatPct(node.selfCostPct)], ['Subtree cost', num(node.estimatedSubtreeCost, 4)]] as [string, string][] : []),
    ['Estimated rows', num(node.estimatedRows)],
    ...(node.actualRows !== null ? [['Actual rows', num(node.actualRows)], ['Executions', num(node.actualExecutions)]] as [string, string][] : []),
    ...(node.actualTimeMs !== null ? [['Actual time (ms)', num(node.actualTimeMs, 3)] as [string, string]] : []),
  ];
  return (
    <div className="dba-plan-detail" role="group" aria-label={`Operator ${node.operator}`}>
      <h4 className="dba-plan-detail__title">{node.operator}</h4>
      {isMisestimate(node) && (
        <p className="dba-plan-detail__misestimate" role="note">The actual row count differs from the estimate by more than 10 times: statistics may be stale.</p>
      )}
      {node.warnings.length > 0 && (
        <ul className="dba-plan-detail__warnings" aria-label="Warnings">
          {node.warnings.map((w, i) => <li key={i}>{w}</li>)}
        </ul>
      )}
      <dl className="dba-plan-detail__props">
        {rows.filter(([, v]) => v !== '').map(([k, v]) => (
          <div key={k}><dt>{k}</dt><dd>{v}</dd></div>
        ))}
      </dl>
      {node.predicates.length > 0 && (
        <>
          <h5>Predicates</h5>
          <ul className="dba-plan-detail__predicates">
            {node.predicates.map((p, i) => <li key={i}><span className="dba-plan-detail__kind">{p.kind}</span> <code>{p.text}</code></li>)}
          </ul>
        </>
      )}
      {node.outputColumns.length > 0 && (
        <>
          <h5>Output</h5>
          <p className="dba-plan-detail__output"><code>{node.outputColumns.join(', ')}</code></p>
        </>
      )}
      {Object.keys(node.properties).length > 0 && (
        <details>
          <summary>All properties ({Object.keys(node.properties).length})</summary>
          <dl className="dba-plan-detail__props">
            {Object.entries(node.properties).map(([k, v]) => <div key={k}><dt>{k}</dt><dd>{v}</dd></div>)}
          </dl>
        </details>
      )}
    </div>
  );
}

function OperatorTable({ result, selectedId, onSelect }: { result: DbaPlanResult; selectedId: string | null; onSelect: (id: string) => void }) {
  const { plan } = result;
  const rows = operatorRows(plan);
  return (
    <table className="dba-plan-operators">
      <caption className="bifrost-sr-only">Operators{plan.hasCostModel ? ', most costly first' : ', in plan order'}</caption>
      <thead>
        <tr>
          <th scope="col">Operator</th>
          <th scope="col">Object</th>
          {plan.hasCostModel && <th scope="col">Cost</th>}
          <th scope="col">Est. rows</th>
          {plan.isActual && <th scope="col">Actual rows</th>}
          {plan.isActual && <th scope="col">Time (ms)</th>}
          <th scope="col">Notes</th>
        </tr>
      </thead>
      <tbody>
        {rows.map(({ node, depth }) => (
          <tr key={node.id} aria-selected={node.id === selectedId} data-misestimate={isMisestimate(node) ? 'true' : undefined}>
            <td>
              <button type="button" className="dba-link-button" style={{ paddingLeft: plan.hasCostModel ? 0 : depth * 12 }} onClick={() => onSelect(node.id)}>
                {node.operator}
              </button>
            </td>
            <td>{objectLabel(node) ?? ''}</td>
            {plan.hasCostModel && <td style={heatStyle(node.selfCostPct)}>{formatPct(node.selfCostPct)}</td>}
            <td>{num(node.estimatedRows)}</td>
            {plan.isActual && <td>{num(node.actualRows)}</td>}
            {plan.isActual && <td>{num(node.actualTimeMs, 3)}</td>}
            <td>{[isMisestimate(node) ? 'misestimate' : null, ...node.warnings].filter(Boolean).join('; ')}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

const ICICLE_ROW = 30;

function Icicle({ result, selectedId, onSelect }: { result: DbaPlanResult; selectedId: string | null; onSelect: (id: string) => void }) {
  const rects = useMemo(() => icicle(result.plan), [result.plan]);
  const depth = rects.reduce((d, r) => Math.max(d, r.depth), 0) + 1;
  return (
    <div className="dba-plan-icicle" style={{ height: depth * ICICLE_ROW }} role="group" aria-label={result.plan.hasCostModel ? 'Icicle: width is subtree cost' : 'Icicle: width is the number of operators below'}>
      {rects.map(({ node, depth: d, x, width }) => (
        <button
          key={node.id}
          type="button"
          className="dba-plan-icicle__cell"
          aria-pressed={node.id === selectedId}
          title={`${node.operator}${objectLabel(node) ? ` on ${objectLabel(node)}` : ''}`}
          style={{ left: `${x * 100}%`, width: `${width * 100}%`, top: d * ICICLE_ROW, height: ICICLE_ROW - 2, ...heatStyle(node.selfCostPct) }}
          onClick={() => onSelect(node.id)}
        >
          {node.operator}
        </button>
      ))}
    </div>
  );
}

/**
 * A plan four ways (spec 2c): the graph, a sortable operator list, an icicle (width = subtree
 * cost) and the engine's raw text, with the selected operator's detail beside them, the plan's
 * warnings and missing-index hints above, the tables and indexes it touches, and a download
 * of the raw plan (`.sqlplan` for SQL Server, which SSMS opens).
 */
export function PlanView({ result }: { result: DbaPlanResult }) {
  const { plan } = result;
  const [tab, setTab] = useState<PlanTab>('graph');
  const firstHot = useMemo(() => operatorRows(plan)[0]?.node.id ?? plan.root.id, [plan]);
  const [selectedId, setSelectedId] = useState<string | null>(firstHot);
  const [saveNote, setSaveNote] = useState<string | null>(null);
  const byId = useMemo(() => new Map(flattenPlan(plan).map((f) => [f.node.id, f.node])), [plan]);
  const selected = selectedId ? byId.get(selectedId) ?? null : null;
  const touched = useMemo(() => touchedObjects(plan), [plan]);
  const select = useCallback((id: string) => setSelectedId(id), []);

  const download = async () => {
    setSaveNote(null);
    try {
      const saved = await saveTextFileNative(downloadName(result.rawFormat), result.raw, 'Save plan');
      setSaveNote(saved.saved ? `Saved${saved.path ? ` to ${saved.path}` : ''}.` : null);
    } catch (err) {
      setSaveNote(bridgeErrorText(err));
    }
  };

  const total = plan.root.actualRows ?? plan.root.estimatedRows;
  return (
    <div className="dba-plan" data-plan-actual={plan.isActual ? 'true' : 'false'}>
      <p className="dba-plan__summary">
        {plan.isActual ? 'Actual plan' : 'Estimated plan'} · {byId.size} operators
        {plan.hasCostModel && plan.root.estimatedSubtreeCost !== null ? ` · cost ${num(plan.root.estimatedSubtreeCost, 4)}` : ''}
        {total !== null ? ` · ${formatRows(rowsOut(plan.root) ?? total)}` : ''}
        {!plan.hasCostModel && ' · This engine has no cost model, so operators are sized evenly.'}
      </p>
      {plan.warnings.length > 0 && (
        <ul className="dba-plan__warnings" aria-label="Plan warnings">
          {plan.warnings.map((w, i) => <li key={i}><WarningIcon className="dba-plan__warn-icon" size={12} aria-hidden="true" /> {w}</li>)}
        </ul>
      )}
      {plan.missingIndexes.length > 0 && (
        <ul className="dba-plan__missing" aria-label="Missing index hints">
          {plan.missingIndexes.map((m, i) => (
            <li key={i}>
              The engine wanted an index on {[m.table.schema, m.table.table].filter(Boolean).join('.')}
              {' '}({[...m.equalityColumns, ...m.inequalityColumns].join(', ')})
              {m.includeColumns.length > 0 ? ` including (${m.includeColumns.join(', ')})` : ''}
              {m.impact !== null ? `, estimated ${Math.round(m.impact)}% better` : ''}. The Advisor tab weighs it against the workload.
            </li>
          ))}
        </ul>
      )}
      <div className="dba-plan__toolbar">
        <div role="tablist" aria-label="Plan views" className="dba-plan__tabs">
          {TABS.map(([key, label]) => (
            <button
              key={key}
              type="button"
              role="tab"
              aria-selected={tab === key}
              tabIndex={tab === key ? 0 : -1}
              className="dba-tab"
              onClick={() => setTab(key)}
              onKeyDown={(e) => {
                const i = TABS.findIndex(([k]) => k === key);
                const next = e.key === 'ArrowRight' ? (i + 1) % TABS.length : e.key === 'ArrowLeft' ? (i - 1 + TABS.length) % TABS.length : null;
                if (next === null) return;
                e.preventDefault();
                setTab(TABS[next][0]);
                (e.currentTarget.parentElement?.children[next] as HTMLElement | undefined)?.focus();
              }}
            >
              {label}
            </button>
          ))}
        </div>
        {isNativeSaveAvailable() && (
          <button type="button" className="bifrost-btn" onClick={() => void download()}>
            Download {downloadName(result.rawFormat).split('.').pop()}
          </button>
        )}
        {saveNote && <span role="status" className="dba-plan__save-note">{saveNote}</span>}
      </div>
      <div className="dba-plan__body bifrost-split">
        <div className="dba-plan__main bifrost-split__main" role="tabpanel" aria-label={TABS.find(([k]) => k === tab)![1]}>
          {tab === 'graph' && <PlanGraph plan={plan} selectedId={selectedId} onSelect={select} />}
          {tab === 'operators' && <OperatorTable result={result} selectedId={selectedId} onSelect={select} />}
          {tab === 'icicle' && <Icicle result={result} selectedId={selectedId} onSelect={select} />}
          {tab === 'raw' && <pre className="dba-plan__raw" tabIndex={0}><code>{result.raw}</code></pre>}
        </div>
        <aside className="dba-plan__side bifrost-split__side bifrost-split__side--end" aria-label="Selected operator">
          {selected ? <PlanNodeDetail node={selected} hasCostModel={plan.hasCostModel} /> : <p>Select an operator to see its details.</p>}
          {touched.writes.length > 0 && (
            <>
              <h5>Tables and indexes it writes</h5>
              <ul className="dba-plan__touched" aria-label="Tables and indexes it writes">{touched.writes.map((t) => <li key={t}>{t}</li>)}</ul>
            </>
          )}
          {touched.reads.length > 0 && (
            <>
              <h5>Tables and indexes it reads</h5>
              <ul className="dba-plan__touched" aria-label="Tables and indexes it reads">{touched.reads.map((t) => <li key={t}>{t}</li>)}</ul>
            </>
          )}
        </aside>
      </div>
    </div>
  );
}
