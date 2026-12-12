import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { dbaColumnSearch } from '../dba-bridge';
import { useDbaNavigation } from '../dba-navigation';
import { DbaRequestStatus, DbaUnavailableCard } from '../DbaUnavailableCard';
import type { DbaColumnHit, DbaColumnMatch, DbaTypeFamily } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { plural } from '../../lib/plural';

export const TYPE_FAMILIES: readonly DbaTypeFamily[] = ['text', 'number', 'date', 'binary', 'bool', 'json', 'uuid', 'other'];
const MATCHES: readonly [DbaColumnMatch, string][] = [['contains', 'Contains'], ['prefix', 'Starts with'], ['exact', 'Exact']];
/** How long typing pauses before the search runs. */
export const SEARCH_DEBOUNCE_MS = 200;

/** Hits grouped by their table, in the host's order (schema, table, column). */
export function groupHits(rows: DbaColumnHit[]): { key: string; schema: string; table: string; isView: boolean; hits: DbaColumnHit[] }[] {
  const groups = new Map<string, { key: string; schema: string; table: string; isView: boolean; hits: DbaColumnHit[] }>();
  for (const hit of rows) {
    const key = `${hit.schema}.${hit.table}`;
    let group = groups.get(key);
    if (!group) {
      group = { key, schema: hit.schema, table: hit.table, isView: hit.isView, hits: [] };
      groups.set(key, group);
    }
    group.hits.push(hit);
  }
  return [...groups.values()];
}

function useDebounced<V>(value: V, ms: number): V {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

/**
 * Find a column by name across the whole database (spec G1): a modal palette opened by
 * Ctrl+Shift+F or the pane's "Find column" button. The term goes to the host as a parameter;
 * results are grouped by table and each hit can open its table in the Data pane, focus it in
 * the ER diagram, or show it in the View diff tab. Escape closes and returns focus.
 */
export function ColumnSearchPalette({ open, onClose }: { open: boolean; onClose: () => void }) {
  const nav = useDbaNavigation();
  const [term, setTerm] = useState('');
  const [match, setMatch] = useState<DbaColumnMatch>('contains');
  const [families, setFamilies] = useState<DbaTypeFamily[]>([]);
  const [includeHidden, setIncludeHidden] = useState(true);
  const input = useRef<HTMLInputElement>(null);
  const list = useRef<HTMLDivElement>(null);
  const returnFocus = useRef<HTMLElement | null>(null);
  const titleId = useId();
  const debounced = useDebounced(term.trim(), SEARCH_DEBOUNCE_MS);

  useEffect(() => {
    if (!open) return;
    returnFocus.current = document.activeElement as HTMLElement | null;
    input.current?.focus();
    return () => returnFocus.current?.focus?.();
  }, [open]);

  const familyKey = families.join(',');
  const search = useDbaRequest(
    (signal) => dbaColumnSearch({ term: debounced, match, typeFamilies: families, includeHidden, limit: 200 }, { signal }),
    [debounced, match, familyKey, includeHidden],
    { enabled: open && debounced.length > 0 },
  );
  const groups = useMemo(() => (search.data?.data ? groupHits(search.data.data.rows) : []), [search.data]);

  if (!open) return null;

  const close = () => onClose();
  const toggleFamily = (family: DbaTypeFamily) =>
    setFamilies((current) => (current.includes(family) ? current.filter((f) => f !== family) : [...current, family]));

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      close();
      return;
    }
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      const hits = [...(list.current?.querySelectorAll<HTMLElement>('[data-dt-hit]') ?? [])];
      if (hits.length === 0) return;
      const at = hits.indexOf(document.activeElement as HTMLElement);
      const next = event.key === 'ArrowDown' ? Math.min(at + 1, hits.length - 1) : at <= 0 ? -1 : at - 1;
      event.preventDefault();
      if (next === -1) input.current?.focus();
      else hits[next].focus();
    }
  };

  const go = (action: () => void) => {
    action();
    close();
  };

  const section = search.data;
  const result = section?.data ?? null;

  return (
    <div className="dba-dt-backdrop" onMouseDown={(e) => { if (e.target === e.currentTarget) close(); }}>
      <div role="dialog" aria-modal="true" aria-labelledby={titleId} className="dba-palette dba-dt-palette" onKeyDown={onKeyDown}>
        <div className="dba-dt-palette__head">
          <h2 id={titleId} className="dba-dt-title">Find column</h2>
          <button type="button" className="dba-dt-button" onClick={close}>Close</button>
        </div>
        <div className="dba-dt-controls">
          <label className="dba-dt-field">
            <span>Column name</span>
            <input
              ref={input}
              className="dba-dt-input"
              type="search"
              value={term}
              maxLength={256}
              placeholder="email, customer_id…"
              onChange={(e) => setTerm(e.target.value)}
            />
          </label>
          <label className="dba-dt-field">
            <span>Match</span>
            <select className="dba-dt-input" value={match} onChange={(e) => setMatch(e.target.value as DbaColumnMatch)}>
              {MATCHES.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </select>
          </label>
          <label className="dba-dt-check">
            <input type="checkbox" checked={includeHidden} onChange={(e) => setIncludeHidden(e.target.checked)} />
            Include columns hidden from the API
          </label>
        </div>
        <fieldset className="dba-dt-families">
          <legend>Type</legend>
          {TYPE_FAMILIES.map((family) => (
            <label key={family} className="dba-dt-chip">
              <input type="checkbox" checked={families.includes(family)} onChange={() => toggleFamily(family)} />
              {family}
            </label>
          ))}
        </fieldset>

        <div className="dba-dt-results" ref={list}>
          {debounced.length === 0 && <p className="dba-dt-hint">Type part of a column name.</p>}
          <DbaRequestStatus loading={search.loading} error={search.error} onRetry={search.reload} />
          {section?.unavailable && <DbaUnavailableCard reason={section.unavailable} title="Find column" />}
          {result && debounced.length > 0 && (
            <>
              <p role="status" className="dba-dt-count">
                {result.rows.length === 0
                  ? 'No column matches.'
                  : `${result.truncated ? `${result.rows.length.toLocaleString()}+ columns` : plural(result.rows.length, 'column')} in ${plural(groups.length, 'table')}`}
                {result.truncated && ' (showing the first ones; narrow the search to see the rest)'}
              </p>
              {groups.map((group) => (
                <section key={group.key} className="dba-dt-group" aria-label={`${group.schema}.${group.table}`}>
                  <h3 className="dba-dt-group__title">
                    {group.schema}.{group.table}
                    {group.isView && <span className="dba-dt-badge">view</span>}
                  </h3>
                  <ul className="dba-dt-hits">
                    {group.hits.map((hit) => (
                      <li key={hit.column} className="dba-dt-hit-row">
                        <span tabIndex={-1} data-dt-hit className="dba-dt-hit">
                          <span className="dba-dt-hit__name">{hit.column}</span>
                          <span className="dba-dt-hit__type">{hit.dataType}</span>
                          <span className="dba-dt-badge" data-family={hit.family}>{hit.family}</span>
                          {hit.isPk && <span className="dba-dt-badge">key</span>}
                          {hit.fkTo && <span className="dba-dt-badge">→ {hit.fkTo.table}.{hit.fkTo.column}</span>}
                          {hit.hiddenInApi && <span className="dba-dt-badge dba-dt-badge--warn">hidden in API</span>}
                          {!hit.inModel && <span className="dba-dt-badge dba-dt-badge--warn">not in API</span>}
                          {hit.label && <span className="dba-dt-badge">label: {hit.label}</span>}
                        </span>
                        <span className="dba-dt-hit__actions">
                          {hit.graphQlTable && nav.openTable && (
                            <button type="button" className="dba-dt-button" data-dt-hit
                              aria-label={`Open table ${hit.table} in the Data pane`}
                              onClick={() => go(() => nav.openTable!(hit.graphQlTable!))}>Open table</button>
                          )}
                          {hit.graphQlTable && nav.openDiagram && (
                            <button type="button" className="dba-dt-button" data-dt-hit
                              aria-label={`Diagram: show ${hit.table} in the ER diagram`}
                              onClick={() => go(() => nav.openDiagram!(hit.graphQlTable!))}>Diagram</button>
                          )}
                          {nav.focusTable && !hit.isView && (
                            <button type="button" className="dba-dt-button" data-dt-hit
                              aria-label={`View diff: compare ${hit.table} raw and API rows`}
                              onClick={() => go(() => nav.focusTable!({ tab: 'viewdiff', schema: hit.schema, table: hit.table }))}>View diff</button>
                          )}
                        </span>
                      </li>
                    ))}
                  </ul>
                </section>
              ))}
            </>
          )}
        </div>
      </div>
    </div>
  );
}
