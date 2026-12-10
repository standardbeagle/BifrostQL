import { useEffect, useRef, type KeyboardEvent } from 'react';
import type { DbaColumnSpec } from '../types';
import { formatValue, metricValue, shareOfParent, type TreeRow, type TreeState } from './tree-model';

export type SortKey = { key: string; dir: 'asc' | 'desc' } | null;

export interface TreeGridProps {
  state: TreeState;
  rows: TreeRow[];
  columns: DbaColumnSpec[];
  selected: string | null;
  focused: string | null;
  sort: SortKey;
  errors: Record<string, string>;
  onFocusRow: (id: string) => void;
  onSelect: (id: string) => void;
  onToggle: (id: string, open: boolean) => void;
  onExpandSiblings: (id: string) => void;
  onLoadMore: (parent: string, offset: number) => void;
  onRetry: (parent: string) => void;
  onSort: (key: string) => void;
}

/** Badges worth a chip; anything else the host sends is shown too, these just get a tone. */
const WARN_BADGES = new Set(['unused', 'duplicate', 'disabled', 'invalid', 'stale-stats', 'never-analyzed', 'offline']);

/**
 * The Explorer's WAI-ARIA treegrid (spec 2a): one row per loaded node, levels expanded lazily.
 * Up/Down move, Right opens (or steps to the first child), Left closes (or steps to the
 * parent), Home/End jump, Enter or Space selects the row for the detail panel, `*` opens every
 * sibling. One row holds the tab stop (roving tabindex). Column headers sort within each level.
 */
export function TreeGrid(props: TreeGridProps) {
  const { state, rows, columns, selected, focused, sort, errors } = props;
  const rowRefs = useRef(new Map<string, HTMLTableRowElement>());
  const focusable = rows.filter((r) => r.type === 'node' || r.type === 'more' || (r.type === 'notice' && errors[r.parent]));
  const tabStop = focusable.some((r) => r.id === focused) ? focused : focusable[0]?.id ?? null;
  const pendingFocus = useRef<string | null>(null);

  useEffect(() => {
    const id = pendingFocus.current;
    if (id && rowRefs.current.get(id)) {
      rowRefs.current.get(id)?.focus();
      pendingFocus.current = null;
    }
  });

  const move = (id: string) => {
    pendingFocus.current = id;
    props.onFocusRow(id);
    rowRefs.current.get(id)?.focus();
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTableRowElement>, row: TreeRow) => {
    const index = focusable.findIndex((r) => r.id === row.id);
    const node = row.type === 'node' ? row.node : null;
    switch (event.key) {
      case 'ArrowDown':
        if (index < focusable.length - 1) move(focusable[index + 1].id);
        break;
      case 'ArrowUp':
        if (index > 0) move(focusable[index - 1].id);
        break;
      case 'Home':
        if (focusable.length) move(focusable[0].id);
        break;
      case 'End':
        if (focusable.length) move(focusable[focusable.length - 1].id);
        break;
      case 'ArrowRight':
        if (node?.hasChildren && !node.disabledReason) {
          if (!state.expanded[row.id]) props.onToggle(row.id, true);
          else {
            const first = rows.find((r) => r.parent === row.id && r.type !== 'loading');
            if (first && focusable.some((f) => f.id === first.id)) move(first.id);
          }
        }
        break;
      case 'ArrowLeft':
        if (node && state.expanded[row.id]) props.onToggle(row.id, false);
        else if (row.parent && rowRefs.current.has(row.parent)) move(row.parent);
        break;
      case 'Enter':
      case ' ':
        if (row.type === 'node') props.onSelect(row.id);
        else if (row.type === 'more') props.onLoadMore(row.parent, row.nextOffset);
        else if (row.type === 'notice') props.onRetry(row.parent);
        break;
      case '*':
        if (row.type === 'node') props.onExpandSiblings(row.id);
        break;
      default:
        return;
    }
    event.preventDefault();
  };

  const ref = (id: string) => (el: HTMLTableRowElement | null) => {
    if (el) rowRefs.current.set(id, el);
    else rowRefs.current.delete(id);
  };

  return (
    <table role="treegrid" aria-label="Database objects" className="dba-tree">
      <thead>
        <tr>
          <th scope="col" aria-sort={sort?.key === 'name' ? (sort.dir === 'asc' ? 'ascending' : 'descending') : undefined}>
            <button type="button" className="dba-tree__sort" onClick={() => props.onSort('name')}>Name</button>
          </th>
          {columns.map((c) => (
            <th key={c.key} scope="col" className="dba-tree__num" aria-sort={sort?.key === c.key ? (sort.dir === 'asc' ? 'ascending' : 'descending') : undefined}>
              <button type="button" className="dba-tree__sort" onClick={() => props.onSort(c.key)}>{c.label}{c.estimated ? ' ≈' : ''}</button>
            </th>
          ))}
          <th scope="col" className="dba-tree__share-col">% of parent</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((row) => {
          const indent = { paddingInlineStart: `${(row.level - 1) * 16 + 4}px` };
          if (row.type === 'loading') {
            return (
              <tr key={row.id} aria-level={row.level} className="dba-tree__row dba-tree__row--aux">
                <td role="gridcell" colSpan={columns.length + 2} style={indent}><span className="dba-loading">Loading…</span></td>
              </tr>
            );
          }
          if (row.type === 'more') {
            return (
              <tr key={row.id} ref={ref(row.id)} aria-level={row.level} tabIndex={tabStop === row.id ? 0 : -1}
                className="dba-tree__row dba-tree__row--aux" onFocus={() => props.onFocusRow(row.id)} onKeyDown={(e) => onKeyDown(e, row)}>
                <td role="gridcell" colSpan={columns.length + 2} style={indent}>
                  <button type="button" tabIndex={-1} className="dba-link-button" onClick={() => props.onLoadMore(row.parent, row.nextOffset)}>Load more</button>
                </td>
              </tr>
            );
          }
          if (row.type === 'notice') {
            const error = errors[row.parent];
            return (
              <tr key={row.id} ref={ref(row.id)} aria-level={row.level} tabIndex={error ? (tabStop === row.id ? 0 : -1) : undefined}
                className="dba-tree__row dba-tree__row--aux" onKeyDown={error ? (e) => onKeyDown(e, row) : undefined}>
                <td role="gridcell" colSpan={columns.length + 2} style={indent}>
                  <span className={error ? 'dba-tree__error' : 'dba-tree__notice'}>{error ?? row.reason.sentence}</span>
                  {row.reason.remedy && !error && <code className="dba-tree__remedy">{row.reason.remedy}</code>}
                  {error && <button type="button" tabIndex={-1} className="dba-link-button" onClick={() => props.onRetry(row.parent)}>Retry</button>}
                </td>
              </tr>
            );
          }
          const { node } = row;
          const expandable = node.hasChildren && !node.disabledReason;
          const open = !!state.expanded[row.id];
          const share = shareOfParent(state, row.id);
          return (
            <tr
              key={row.id}
              ref={ref(row.id)}
              aria-level={row.level}
              aria-posinset={row.posInSet}
              aria-setsize={row.setSize}
              aria-expanded={expandable ? open : undefined}
              aria-selected={selected === row.id}
              aria-disabled={node.disabledReason ? true : undefined}
              tabIndex={tabStop === row.id ? 0 : -1}
              data-node-kind={node.ref.kind}
              data-node-name={node.name}
              className={`dba-tree__row${selected === row.id ? ' dba-tree__row--selected' : ''}${node.disabledReason ? ' dba-tree__row--disabled' : ''}`}
              onFocus={() => props.onFocusRow(row.id)}
              onClick={() => props.onSelect(row.id)}
              onKeyDown={(e) => onKeyDown(e, row)}
            >
              <td role="gridcell" className="dba-tree__name" style={indent}>
                <span
                  className="dba-tree__twisty"
                  aria-hidden="true"
                  onClick={expandable ? (e) => { e.stopPropagation(); props.onToggle(row.id, !open); } : undefined}
                >
                  {expandable ? (open ? '▾' : '▸') : ''}
                </span>
                <span className="dba-tree__kind">{node.ref.kind}</span>
                <span className="dba-tree__label">{node.name}</span>
                {node.badges.map((b) => (
                  <span key={b} className={`dba-badge${WARN_BADGES.has(b) ? ' dba-badge--warn' : ''}`}>{b}</span>
                ))}
                {node.disabledReason && <span className="dba-tree__reason">{node.disabledReason}</span>}
              </td>
              {columns.map((c) => {
                const estimated = c.key === 'rows' ? node.metrics.rowsEstimated : !!c.estimated;
                return (
                  <td key={c.key} role="gridcell" className="dba-tree__num" data-col={c.key}>
                    {formatValue(c.unit, metricValue(node.metrics, c.key), estimated)}
                  </td>
                );
              })}
              <td role="gridcell" className="dba-tree__share">
                {share !== null && (
                  <span className="dba-share" title={`${share.toFixed(1)} % of the parent's reserved space`}>
                    <span className="dba-share__bar" style={{ inlineSize: `${share}%` }} />
                    <span className="dba-share__text">{share.toFixed(share < 10 ? 1 : 0)} %</span>
                  </span>
                )}
              </td>
            </tr>
          );
        })}
      </tbody>
    </table>
  );
}
