import { useEffect, useRef, useState } from 'react';
import { getBuilderSchema } from '../../lib/builder-bridge';
import { useSchemaGeneration } from '../../lib/schema-reload';
import { getTableDdl } from '../../lib/file-bridge';
import { BridgeError, bridgeErrorText } from '../../lib/native-bridge';
import { dbaExactCount, dbaNodeDetail } from '../dba-bridge';
import { useDbaNavigation } from '../dba-navigation';
import { DbaRequestStatus, DbaSectionView, DbaUnavailableCard } from '../DbaUnavailableCard';
import type { DbaNode, DbaNodeDetail } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { formatValue, modelTableFor, type ModelTable } from './tree-model';
import { plural } from '../../lib/plural';

/** Kinds the space map can be rooted at. */
export const SPACE_ROOT_KINDS = new Set(['database', 'schema', 'table']);

const COUNTABLE = new Set(['table', 'partition']);

/**
 * The loaded model's tables, fetched when a node first offers "Open in grid", and again for the
 * next such node after a schema reload (a table made since is then offered).
 */
export function useModelTables(wanted: boolean): ModelTable[] | null {
  const [tables, setTables] = useState<ModelTable[] | null>(null);
  const schemaGeneration = useSchemaGeneration();
  const asked = useRef<number | null>(null);
  useEffect(() => {
    if (!wanted || asked.current === schemaGeneration) return;
    asked.current = schemaGeneration;
    // A read superseded by a reload's, or outlived by the panel, changes nothing; one that never
    // answered is asked again by the next run (a StrictMode remount, a re-wanted node).
    let live = true;
    let answered = false;
    getBuilderSchema().then(
      (schema) => { answered = true; if (live) setTables(schema.tables.map((t) => ({ schema: t.schema, name: t.name, graphQlName: t.graphQlName }))); },
      () => { answered = true; if (live) setTables([]); },
    );
    return () => {
      live = false;
      if (!answered) asked.current = null;
    };
  }, [wanted, schemaGeneration]);
  return tables;
}

/**
 * The selected node's detail (spec 2a): its properties, its definition (an index's from the
 * catalog; a table's through the shared `get-table-ddl`), an exact row count on request (a
 * full scan, cancellable), and the ways out: the space map rooted here, the table in the
 * grid and in the ER diagram when the loaded model has it.
 */
export function NodeDetailPanel({ node, onShowSpace }: { node: DbaNode; onShowSpace?: (node: DbaNode) => void }) {
  const navigation = useDbaNavigation();
  const detail = useDbaRequest((signal) => dbaNodeDetail({ node: node.ref }, { signal }), [node.ref.id]);
  const data: DbaNodeDetail | null = detail.data?.data ?? null;
  const tables = useModelTables(!!data?.openTable && !!(navigation.openTable || navigation.openDiagram));
  const modelTable = data && tables ? modelTableFor(data.openTable, tables) : null;

  return (
    <section className="dba-explorer-detail" aria-label={`Details of ${node.name}`}>
      <h4 className="dba-explorer-detail__title">
        <span className="dba-tree__kind">{node.ref.kind}</span> {node.name}
      </h4>
      {node.disabledReason && <p className="dba-explorer-detail__reason">{node.disabledReason}</p>}
      <div className="dba-explorer-detail__actions">
        {COUNTABLE.has(node.ref.kind) && <ExactCount key={node.ref.id} node={node} />}
        {onShowSpace && SPACE_ROOT_KINDS.has(node.ref.kind) && !node.disabledReason && (
          <button type="button" className="bifrost-btn" onClick={() => onShowSpace(node)}>Show in space map</button>
        )}
        {modelTable && navigation.openTable && (
          <button type="button" className="bifrost-btn" onClick={() => navigation.openTable?.(modelTable.graphQlName)}>Open in grid</button>
        )}
        {modelTable && navigation.openDiagram && (
          <button type="button" className="bifrost-btn" onClick={() => navigation.openDiagram?.(modelTable.graphQlName)}>Open in ER diagram</button>
        )}
      </div>
      <DbaRequestStatus loading={detail.loading} error={detail.error} onRetry={detail.reload} />
      {detail.data && (
        <DbaSectionView section={detail.data} title="Details">
          {(d) => (
            <>
              <table className="dba-props">
                <caption className="dba-visually-hidden">Properties</caption>
                <tbody>
                  {d.properties.filter((p) => p.value !== null && p.value !== '').map((p, i) => (
                    <tr key={`${p.label}-${i}`}>
                      <th scope="row">{p.label}</th>
                      <td>{formatValue(p.unit, p.value)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
              <Definition key={node.ref.id} ddl={d.ddl} openTable={d.openTable} />
            </>
          )}
        </DbaSectionView>
      )}
    </section>
  );
}

function Definition({ ddl, openTable }: { ddl: string | null; openTable: { schema: string; name: string } | null }) {
  const [tableDdl, setTableDdl] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  const text = ddl ?? tableDdl;

  const load = () => {
    if (!openTable) return;
    setError(null);
    getTableDdl(`${openTable.schema}.${openTable.name}`).then((r) => setTableDdl(r.ddl), (e: unknown) => setError(bridgeErrorText(e)));
  };
  const copy = () => {
    if (!text) return;
    void navigator.clipboard?.writeText(text).then(() => setCopied(true), () => setCopied(false));
  };

  if (!text) {
    return openTable ? (
      <div className="dba-explorer-detail__ddl">
        <button type="button" className="dba-link-button" onClick={load}>Show DDL</button>
        {error && <p className="dba-request-error" role="alert">{error}</p>}
      </div>
    ) : null;
  }
  return (
    <div className="dba-explorer-detail__ddl">
      <div className="dba-explorer-detail__ddl-head">
        <span>Definition</span>
        <button type="button" className="dba-link-button" onClick={copy}>{copied ? 'Copied' : 'Copy'}</button>
      </div>
      <pre className="dba-unavailable__remedy" tabIndex={0} aria-label="Definition"><code>{text}</code></pre>
    </div>
  );
}

/** "Count rows": one COUNT over the table or partition, with Cancel while it runs. */
function ExactCount({ node }: { node: DbaNode }) {
  const [state, setState] = useState<{ running: boolean; text: string | null; error: string | null; reason: import('../types').DbaUnavailable | null }>(
    { running: false, text: null, error: null, reason: null },
  );
  const controller = useRef<AbortController | null>(null);
  useEffect(() => () => controller.current?.abort(), []);

  const run = () => {
    const mine = new AbortController();
    controller.current = mine;
    setState({ running: true, text: null, error: null, reason: null });
    dbaExactCount({ node: node.ref }, { signal: mine.signal }).then(
      (section) => {
        if (mine.signal.aborted) return;
        if (section.data) {
          setState({ running: false, text: `${plural(section.data.rows, 'row')} exactly (${formatValue('ms', section.data.elapsedMs)})`, error: null, reason: null });
        } else {
          setState({ running: false, text: null, error: null, reason: section.unavailable });
        }
      },
      (e: unknown) => {
        if (mine.signal.aborted || (e instanceof BridgeError && e.kind === 'aborted')) return;
        setState({ running: false, text: null, error: bridgeErrorText(e), reason: null });
      },
    );
  };
  const cancel = () => {
    controller.current?.abort();
    setState({ running: false, text: 'Count cancelled.', error: null, reason: null });
  };

  return (
    <span className="dba-explorer-count">
      {state.running
        ? <button type="button" className="bifrost-btn" onClick={cancel}>Cancel count</button>
        : <button type="button" className="bifrost-btn" onClick={run}>Count rows</button>}
      <span role="status" className="dba-status-line">{state.running ? 'Counting…' : state.text ?? ''}</span>
      {state.error && <span className="dba-request-error" role="alert">{state.error}</span>}
      {state.reason && <DbaUnavailableCard reason={state.reason} title="Exact count" />}
    </span>
  );
}
