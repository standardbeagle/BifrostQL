import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { BridgeError, bridgeErrorText } from '../../lib/native-bridge';
import { dbaTreeChildren } from '../dba-bridge';
import { DbaRequestStatus, DbaUnavailableCard } from '../DbaUnavailableCard';
import type { DbaNode, DbaNodeRef } from '../types';
import { NodeDetailPanel } from './NodeDetailPanel';
import { SpaceView } from './SpaceView';
import { TreeGrid, type SortKey } from './TreeGrid';
import {
  ROOT, addPage, emptyTree, expandableSiblings, markUnavailable, setExpanded, sortTree, treeColumns, visibleRows, type TreeState,
} from './tree-model';
import './explorer.css';

type ExplorerMode = 'tree' | 'space';

/**
 * The Explorer (slice A, spec 2a/2d): the object tree from server down to partitions with
 * sizes and row counts, loaded one level at a time as nodes open, the selected node's
 * detail beside it, and the space map. The pane deck keeps it mounted, so what is open and
 * selected survives a switch to another pane.
 */
export function ExplorerView() {
  const [mode, setMode] = useState<ExplorerMode>('tree');
  const [tree, setTree] = useState<TreeState>(emptyTree);
  const [loading, setLoading] = useState<Record<string, boolean>>({});
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [rootError, setRootError] = useState<string | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const [focused, setFocused] = useState<string | null>(null);
  const [sort, setSort] = useState<SortKey>(null);
  const [spaceRoot, setSpaceRoot] = useState<{ ref: DbaNodeRef; label: string } | null>(null);
  const controllers = useRef(new Map<string, AbortController>());
  const autoOpened = useRef(new Set<string>());

  useEffect(() => () => {
    for (const c of controllers.current.values()) c.abort();
  }, []);

  const load = useCallback((parent: string, ref: DbaNodeRef | null, offset = 0) => {
    controllers.current.get(parent)?.abort();
    const mine = new AbortController();
    controllers.current.set(parent, mine);
    setLoading((l) => ({ ...l, [parent]: true }));
    setErrors(({ [parent]: _gone, ...rest }) => rest);
    if (parent === ROOT) setRootError(null);
    dbaTreeChildren({ parent: ref, offset }, { signal: mine.signal }).then(
      (section) => {
        if (mine.signal.aborted) return;
        controllers.current.delete(parent);
        setLoading((l) => ({ ...l, [parent]: false }));
        setTree((t) => (section.data
          ? addPage(t, parent, section.data, section.partial, offset > 0)
          : section.unavailable ? markUnavailable(t, parent, section.unavailable) : t));
      },
      (e: unknown) => {
        if (mine.signal.aborted || (e instanceof BridgeError && e.kind === 'aborted')) return;
        controllers.current.delete(parent);
        setLoading((l) => ({ ...l, [parent]: false }));
        const text = bridgeErrorText(e);
        if (parent === ROOT) setRootError(text);
        else {
          setErrors((all) => ({ ...all, [parent]: text }));
          setTree((t) => markUnavailable(t, parent, { code: 'timeout', sentence: text, remedy: null, feature: 'tree' }));
        }
      },
    );
  }, []);

  useEffect(() => load(ROOT, null), [load]);

  const treeRef = useRef(tree);
  treeRef.current = tree;
  const toggle = useCallback((id: string, open: boolean) => {
    const t = treeRef.current;
    const node = t.nodes[id];
    if (open && node && !t.children[id] && !controllers.current.has(id)) load(id, node.ref);
    setTree((s) => setExpanded(s, id, open));
  }, [load]);

  // First visit: open the server and then the current database, so the tables are one look away.
  useEffect(() => {
    const open = (id: string | undefined) => {
      if (!id || autoOpened.current.has(id)) return;
      autoOpened.current.add(id);
      toggle(id, true);
    };
    const top = tree.children[ROOT]?.ids;
    if (top?.length === 1) open(top[0]);
    const server = top?.[0];
    const dbs = server ? tree.children[server]?.ids : undefined;
    const current = dbs?.find((id) => tree.nodes[id]?.badges.includes('current') && tree.nodes[id]?.hasChildren);
    if (current) open(current);
  }, [tree, toggle]);

  const shown = useMemo(() => sortTree(tree, sort), [tree, sort]);
  const rows = useMemo(() => visibleRows(shown, loading), [shown, loading]);
  const columns = useMemo(() => treeColumns(tree), [tree]);
  const selectedNode: DbaNode | null = selected ? tree.nodes[selected] ?? null : null;
  const rootReason = tree.unavailable[ROOT];
  const levelPartial = useMemo(() => {
    const seen = new Map<string, string>();
    for (const [parent, list] of Object.entries(tree.children)) {
      if (parent !== ROOT && !tree.expanded[parent]) continue;
      for (const p of list.partial) seen.set(p.sentence, p.remedy ?? '');
    }
    return [...seen.entries()];
  }, [tree]);

  const refresh = () => {
    for (const c of controllers.current.values()) c.abort();
    controllers.current.clear();
    autoOpened.current.clear();
    setTree(emptyTree());
    setLoading({});
    setErrors({});
    setSelected(null);
    load(ROOT, null);
  };

  return (
    <div className="dba-view dba-explorer">
      <div className="dba-explorer-toolbar">
        <fieldset className="dba-explorer-toggle">
          <legend className="dba-visually-hidden">Explorer view</legend>
          <button type="button" aria-pressed={mode === 'tree'} className="dba-explorer-toggle__btn" onClick={() => setMode('tree')}>Objects</button>
          <button type="button" aria-pressed={mode === 'space'} className="dba-explorer-toggle__btn" onClick={() => setMode('space')}>Space map</button>
        </fieldset>
        {mode === 'tree' && <button type="button" className="dba-link-button" onClick={refresh}>Refresh</button>}
      </div>

      {mode === 'space' ? (
        <SpaceView root={spaceRoot?.ref ?? null} rootLabel={spaceRoot?.label ?? null} onClearRoot={() => setSpaceRoot(null)} />
      ) : (
        <>
          <DbaRequestStatus loading={!!loading[ROOT] && !tree.children[ROOT]} error={rootError} onRetry={() => load(ROOT, null)} />
          {rootReason && <DbaUnavailableCard reason={rootReason} title="Objects" />}
          {levelPartial.length > 0 && (
            <ul className="dba-partial" aria-label="Parts not shown">
              {levelPartial.map(([sentence, remedy]) => <li key={sentence}>{sentence}{remedy ? ` ${remedy}` : ''}</li>)}
            </ul>
          )}
          {tree.children[ROOT] && (
            <div className="dba-explorer-split">
              <div className="dba-explorer-tree">
                <TreeGrid
                  state={tree}
                  rows={rows}
                  columns={columns}
                  selected={selected}
                  focused={focused}
                  sort={sort}
                  errors={errors}
                  onFocusRow={setFocused}
                  onSelect={setSelected}
                  onToggle={toggle}
                  onExpandSiblings={(id) => expandableSiblings(tree, id).forEach((sib) => toggle(sib, true))}
                  onLoadMore={(parent, offset) => load(parent, tree.nodes[parent]?.ref ?? null, offset)}
                  onRetry={(parent) => load(parent, tree.nodes[parent]?.ref ?? null)}
                  onSort={(key) => setSort((s) => (s?.key === key ? (s.dir === 'desc' ? { key, dir: 'asc' } : null) : { key, dir: key === 'name' ? 'asc' : 'desc' }))}
                />
              </div>
              <div className="dba-explorer-side">
                {selectedNode
                  ? <NodeDetailPanel node={selectedNode} onShowSpace={(n) => { setSpaceRoot({ ref: n.ref, label: n.name }); setMode('space'); }} />
                  : <p className="dba-status-line">Select an object to see its details. Arrow keys move through the tree; Enter selects; * opens every sibling.</p>}
              </div>
            </div>
          )}
        </>
      )}
    </div>
  );
}
