import { useId, useMemo, useState } from 'react';
import { dbaMonitorSnapshot, dbaPlan, dbaRecordingList, dbaRecordingPoll, dbaSpace } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import type { DbaCapturedStatement } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { fkFlow, planAccesses, spaceFlow, workloadFlow, type FkEdge, type WorkloadItem } from '../viz/flows';
import { SankeyFlow } from '../viz/SankeyFlow';
import { bridgeErrorText } from '../../lib/native-bridge';
import { formatTimestamp } from '../time';
import { plural } from '../../lib/plural';

type FlowKind = 'space' | 'rows' | 'workload';

const FLOW_TABS: readonly (readonly [FlowKind, string])[] = [
  ['space', 'Space'],
  ['rows', 'Row flow (foreign keys)'],
  ['workload', 'Workload'],
];

/**
 * The flow diagrams (spec 2d): where the space goes (database → filegroup/tablespace →
 * table → index), how rows fan out along foreign keys, and where a recording's statements
 * go (source → table → index → access type). Each loads when chosen, not on every poll.
 */
export function FlowsPanel({ engine }: { engine: string }) {
  const [kind, setKind] = useState<FlowKind>('space');
  const id = useId();
  return (
    <section className="dba-mon-flows" aria-labelledby={`${id}-title`}>
      <h3 id={`${id}-title`} className="dba-mon-tile__title">Flows</h3>
      <div role="radiogroup" aria-label="Flow diagram" className="dba-mon-segment">
        {FLOW_TABS.map(([value, label]) => (
          <label key={value} className={kind === value ? 'dba-mon-segment__on' : undefined}>
            <input type="radio" name={`${id}-flow`} value={value} checked={kind === value} onChange={() => setKind(value)} />
            {label}
          </label>
        ))}
      </div>
      {kind === 'space' && <SpaceFlowView />}
      {kind === 'rows' && <RowFlowView />}
      {kind === 'workload' && <WorkloadFlowView engine={engine} />}
    </section>
  );
}

function SpaceFlowView() {
  const [metric, setMetric] = useState<'reserved' | 'used'>('reserved');
  const [depth, setDepth] = useState(3);
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaSpace({ root: null, depth }, { signal }), [depth]);
  return (
    <div className="dba-mon-flow">
      <div className="dba-mon-toolbar">
        <label>Size <select value={metric} onChange={(e) => setMetric(e.target.value as 'reserved' | 'used')}>
          <option value="reserved">Reserved</option><option value="used">Used</option>
        </select></label>
        <label>Levels <select value={depth} onChange={(e) => setDepth(Number(e.target.value))}>
          <option value={2}>2</option><option value={3}>3</option><option value={4}>4</option>
        </select></label>
      </div>
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {data && (
        <DbaSectionView section={data} title="Space flow">
          {(space) => <SankeyFlow flow={spaceFlow(space.tree, { metric, depth })} title="Space flow" fileName="space-flow" />}
        </DbaSectionView>
      )}
    </div>
  );
}

function RowFlowView() {
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaMonitorSnapshot({ include: ['fkflow'] }, { signal }), []);
  const section = data?.sections.fkflow;
  return (
    <div className="dba-mon-flow">
      <div className="dba-mon-toolbar"><button type="button" className="dba-dt-button" onClick={reload}>Refresh</button></div>
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {section && (
        <DbaSectionView section={section} title="Row flow">
          {(flow) => {
            const edges: FkEdge[] = flow.rows.map((row) => ({
              parentSchema: String(row.values.parentSchema ?? ''),
              parentTable: String(row.values.parentTable ?? ''),
              childSchema: String(row.values.childSchema ?? ''),
              childTable: String(row.values.childTable ?? ''),
              childRows: typeof row.values.childRows === 'number' ? row.values.childRows : null,
            }));
            return <SankeyFlow flow={fkFlow(edges)} title="Row flow along foreign keys" fileName="row-flow" />;
          }}
        </DbaSectionView>
      )}
    </div>
  );
}

/** Statements grouped by fingerprint (or text): one workload item each. */
function groupStatements(events: DbaCapturedStatement[]): (WorkloadItem & { text: string })[] {
  const groups = new Map<string, WorkloadItem & { text: string }>();
  for (const event of events) {
    const source = event.source === 'server' ? event.app || 'other applications' : event.source;
    const key = `${source}\u0000${event.fingerprint ?? event.text}`;
    const group = groups.get(key) ?? { source, executions: 0, reads: null, accesses: [], text: event.text };
    group.executions += 1;
    if (event.logicalReads !== null) group.reads = (group.reads ?? 0) + event.logicalReads;
    groups.set(key, group);
  }
  return [...groups.values()].sort((a, b) => b.executions - a.executions);
}

/** How many of the busiest statements "Read plans" explains (estimated plans; nothing runs). */
const PLAN_LIMIT = 15;

function WorkloadFlowView({ engine }: { engine: string }) {
  const [recordingId, setRecordingId] = useState<string>('');
  const [measure, setMeasure] = useState<'executions' | 'reads'>('executions');
  const [plans, setPlans] = useState<Record<string, WorkloadItem['accesses']>>({});
  const [planStatus, setPlanStatus] = useState<string | null>(null);
  const list = useDbaRequest((signal) => dbaRecordingList({ signal }), []);
  const recordings = list.data?.recordings ?? [];
  const chosen = recordingId || recordings[0]?.recordingId || '';
  const events = useDbaRequest(
    (signal) => dbaRecordingPoll({ recordingId: chosen, afterSeq: 0, max: 2000 }, { signal }),
    [chosen],
    { enabled: chosen !== '' },
  );
  const items = useMemo(() => groupStatements(events.data?.events ?? []), [events.data]);
  const withPlans = items.map((item) => ({ ...item, accesses: plans[item.text] ?? [] }));

  const readPlans = async () => {
    setPlanStatus('Reading estimated plans…');
    const next = { ...plans };
    let failed = 0;
    for (const item of items.slice(0, PLAN_LIMIT)) {
      if (next[item.text]) continue;
      try {
        const result = await dbaPlan({ statement: item.text, mode: 'estimated' });
        if (result.data) next[item.text] = planAccesses(result.data.plan.root, engine);
        else failed += 1;
      } catch (err) {
        failed += 1;
        if (failed === 1) setPlanStatus(`A plan could not be read: ${bridgeErrorText(err)}`);
      }
    }
    setPlans(next);
    setPlanStatus(failed > 0 ? `${failed.toLocaleString()} of the busiest ${plural(Math.min(PLAN_LIMIT, items.length), 'statement')} ${failed === 1 ? 'has' : 'have'} no plan.` : null);
  };

  return (
    <div className="dba-mon-flow">
      <DbaRequestStatus loading={list.loading} error={list.error} onRetry={list.reload} />
      {list.data && recordings.length === 0 && (
        <p role="note" className="dba-mon-muted">No recording yet. Start one on the Recording tab; its statements flow here from source to table, index and access type.</p>
      )}
      {recordings.length > 0 && (
        <>
          <div className="dba-mon-toolbar">
            <label>Recording <select value={chosen} onChange={(e) => { setRecordingId(e.target.value); setPlans({}); }}>
              {recordings.map((r) => <option key={r.recordingId} value={r.recordingId}>{formatTimestamp(r.startedAt)} · {plural(r.eventCount, 'statement')} · {r.state}</option>)}
            </select></label>
            <label>Width <select value={measure} onChange={(e) => setMeasure(e.target.value as 'executions' | 'reads')}>
              <option value="executions">Executions</option><option value="reads">Logical reads</option>
            </select></label>
            <button type="button" className="dba-dt-button" onClick={() => void readPlans()} disabled={items.length === 0}>Read plans of the busiest {Math.min(PLAN_LIMIT, items.length)}</button>
            <button type="button" className="dba-dt-button" onClick={events.reload}>Refresh</button>
            {planStatus && <span role="status">{planStatus}</span>}
          </div>
          <DbaRequestStatus loading={events.loading} error={events.error} onRetry={events.reload} />
          {events.data && <SankeyFlow flow={workloadFlow(withPlans, measure)} title="Workload flow" fileName="workload-flow" />}
        </>
      )}
    </div>
  );
}
