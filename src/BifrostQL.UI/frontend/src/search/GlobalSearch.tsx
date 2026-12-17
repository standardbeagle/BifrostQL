import { Fragment, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import { dbaSearch } from '../dba/dba-bridge';
import type { DbaGridFilter, DbaNavigation } from '../dba/dba-navigation';
import { DbaRequestStatus, DbaUnavailableCard } from '../dba/DbaUnavailableCard';
import type { DbaContentHit, DbaSearchHit, DbaSearchKind, DbaSearchResult } from '../dba/types';
import { useDbaRequest } from '../dba/useDbaRequest';
import { useSchemaGeneration } from '../lib/schema-reload';
import { plural } from '../lib/plural';
import {
  addOperator, chipLabel, DATA_FAMILIES, highlightTerms, MATCH_MODES, panelOf, parseQuery, quoteValue, removeToken,
  SEARCH_KINDS, toPayload, withPanel, type AdvancedState, type MatchMode, type SearchKind,
} from './search-query';
import '../dba/datatools.css';
import './search.css';

/** How long typing pauses before the search runs. */
export const SEARCH_DEBOUNCE_MS = 200;

/** The object hits one search shows (the host's limit; it says when there are more). */
export const SEARCH_LIMIT = 200;

const KIND_LABELS: Record<SearchKind, [string, string]> = {
  schema: ['Schema', 'Schemas'],
  table: ['Table', 'Tables'],
  view: ['View', 'Views'],
  column: ['Column', 'Columns'],
  index: ['Index', 'Indexes'],
  constraint: ['Constraint', 'Constraints'],
  procedure: ['Procedure', 'Procedures'],
  function: ['Function', 'Functions'],
  trigger: ['Trigger', 'Triggers'],
  sequence: ['Sequence', 'Sequences'],
  type: ['Type', 'Types'],
  content: ['Row', 'Rows'],
};

const MATCH_LABELS: Record<MatchMode, string> = { contains: 'Contains', prefix: 'Starts with', exact: 'Exact name' };

export function useDebounced<V>(value: V, ms: number): V {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

/** `text` with every occurrence of the terms marked (case-insensitive). */
export function highlight(text: string, terms: readonly string[]): ReactNode {
  const usable = terms.filter((t) => t.trim().length > 0);
  if (usable.length === 0 || text.length === 0) return text;
  const pattern = new RegExp(`(${usable.map((t) => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|')})`, 'gi');
  const parts = text.split(pattern);
  return parts.map((part, i) => (i % 2 === 1 ? <mark key={i} className="bifrost-search__mark">{part}</mark> : <Fragment key={i}>{part}</Fragment>));
}

/** A hit's path: schema.table.name (schema.name for objects that belong to no table). */
export function hitPath(hit: Pick<DbaSearchHit, 'schema' | 'table' | 'name'>): string {
  return [hit.schema, hit.table, hit.name].filter((p) => p !== null && p !== '').join('.');
}

/** The grid filter that opens exactly one content hit's row: an `_eq` on every key column. */
export function rowFilter(hit: DbaContentHit): DbaGridFilter[] | null {
  if (hit.key.length === 0) return null;
  return hit.key.map((k) => ({ column: k.graphQlColumn, operator: '_eq', value: k.value }));
}

/** Hits grouped by kind, in the host's order. */
export function groupByKind(hits: DbaSearchHit[]): { kind: DbaSearchKind; hits: DbaSearchHit[] }[] {
  const groups = new Map<DbaSearchKind, DbaSearchHit[]>();
  for (const hit of hits) {
    const list = groups.get(hit.kind) ?? [];
    list.push(hit);
    groups.set(hit.kind, list);
  }
  return SEARCH_KINDS.filter((k): k is DbaSearchKind => k !== 'content' && groups.has(k as DbaSearchKind))
    .map((kind) => ({ kind, hits: groups.get(kind)! }));
}

/** The one-line count for a result. */
export function resultCount(result: DbaSearchResult): string {
  const objects = result.total === 0 ? 'No schema object matches' : `${result.total.toLocaleString()} schema ${result.total === 1 ? 'object' : 'objects'}`;
  const rows = result.content.state === 'searched'
    ? `, ${result.content.hits.length}${result.content.truncated || result.content.tables.some((t) => t.more) ? '+' : ''} ${result.content.hits.length === 1 ? 'row' : 'rows'}`
    : '';
  return `${objects}${rows}.`;
}

export interface GlobalSearchProps {
  open: boolean;
  /** The box's text when the dialog opens (Find column opens with `kind:column `). */
  initialQuery?: string;
  onClose: () => void;
  /** The jumps out: the Data pane (filtered to a row), the ER diagram, View diff. Absent ones hide their buttons. */
  navigation?: DbaNavigation;
}

/**
 * The whole-database search (Ctrl+K anywhere, or the header's Search button): every kind of
 * schema object by name, definition and comment, plus row data while the database is under the
 * size limit. The box takes Google-style operators (`search-query.ts`), shown as chips; the
 * advanced panel edits the same text. Facets count the whole match set and narrow on click.
 * Arrow keys move through the results, Enter opens one, Escape closes and returns focus.
 */
export function GlobalSearch({ open, initialQuery = '', onClose, navigation = {} }: GlobalSearchProps) {
  const [query, setQuery] = useState(initialQuery);
  const [advancedOpen, setAdvancedOpen] = useState(false);
  const [expanded, setExpanded] = useState<string | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const list = useRef<HTMLDivElement>(null);
  const returnFocus = useRef<HTMLElement | null>(null);
  const titleId = useId();
  const hintId = useId();
  const advancedId = useId();
  const generation = useSchemaGeneration();

  useEffect(() => {
    if (!open) return;
    setQuery(initialQuery);
    setExpanded(null);
    returnFocus.current = document.activeElement as HTMLElement | null;
    input.current?.focus();
    // Caret at the end, after a preset such as "kind:column ".
    input.current?.setSelectionRange(initialQuery.length, initialQuery.length);
    return () => returnFocus.current?.focus?.();
  }, [open, initialQuery]);

  const parsed = useMemo(() => parseQuery(query), [query]);
  const debouncedQuery = useDebounced(query, SEARCH_DEBOUNCE_MS);
  const sent = useMemo(() => parseQuery(debouncedQuery), [debouncedQuery]);
  const payloadKey = useMemo(() => JSON.stringify(toPayload(sent.request, SEARCH_LIMIT)), [sent]);
  const search = useDbaRequest(
    (signal) => dbaSearch(JSON.parse(payloadKey) as Record<string, unknown>, { signal }),
    // A schema reload is a new catalog: the same text searches again.
    [payloadKey, generation],
    { enabled: open && !sent.empty },
  );
  const terms = useMemo(() => highlightTerms(sent.request), [sent]);
  const panel = useMemo(() => panelOf(query).state, [query]);

  if (!open) return null;

  const close = () => onClose();
  const go = (action: () => void) => {
    action();
    close();
  };

  const section = search.data;
  const result = section?.data ?? null;
  const groups = result ? groupByKind(result.hits) : [];

  const setPanel = (patch: Partial<AdvancedState>) => setQuery((current) => withPanel(current, { ...panelOf(current).state, ...patch }));
  const narrow = (op: 'kind' | 'schema' | 'in' | 'type', value: string) => {
    setQuery((current) => addOperator(current, op, value));
    input.current?.focus();
  };

  const primary = (hit: DbaSearchHit): (() => void) | null => {
    if (hit.graphQlTable && navigation.openTable) return () => go(() => navigation.openTable!(hit.graphQlTable!));
    if (hit.definition) return () => setExpanded((e) => (e === keyOf(hit) ? null : keyOf(hit)));
    return null;
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      close();
      return;
    }
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      const rows = [...(list.current?.querySelectorAll<HTMLElement>('[data-search-hit]') ?? [])];
      if (rows.length === 0) return;
      const at = rows.indexOf(document.activeElement as HTMLElement);
      const next = event.key === 'ArrowDown' ? Math.min(at + 1, rows.length - 1) : at <= 0 ? -1 : at - 1;
      event.preventDefault();
      if (next === -1) input.current?.focus();
      else rows[next].focus();
    }
  };

  const onRowKeyDown = (event: KeyboardEvent<HTMLElement>, open: (() => void) | null) => {
    if (event.key === 'Enter' && open && event.target === event.currentTarget) {
      event.preventDefault();
      open();
    }
  };

  const content = result?.content ?? null;

  return (
    <div className="dba-dt-backdrop" onMouseDown={(e) => { if (e.target === e.currentTarget) close(); }}>
      <div role="dialog" aria-modal="true" aria-labelledby={titleId} className="dba-palette dba-dt-palette bifrost-search" onKeyDown={onKeyDown}>
        <div className="dba-dt-palette__head">
          <h2 id={titleId} className="dba-dt-title">Search the database</h2>
          <button type="button" className="dba-dt-button" onClick={close}>Close</button>
        </div>
        <div className="bifrost-search__bar">
          <input
            ref={input}
            className="dba-dt-input bifrost-search__input"
            type="search"
            aria-label="Search"
            aria-describedby={hintId}
            value={query}
            maxLength={1000}
            placeholder='email   table:order*   in:customers "acme corp"   -content'
            onChange={(e) => setQuery(e.target.value)}
          />
          <button type="button" className="dba-dt-button" aria-expanded={advancedOpen} aria-controls={advancedId}
            onClick={() => setAdvancedOpen((v) => !v)}>
            Advanced
          </button>
        </div>
        {parsed.tokens.length > 0 && (
          <ul className="bifrost-search__chips" aria-label="Search terms">
            {parsed.tokens.map((t, i) => (
              <li key={`${i}-${t.raw}`} className="bifrost-search__chip" data-chip-type={t.type} data-unknown={t.unknownOp ? 'true' : undefined}>
                <span>{chipLabel(t)}</span>
                {t.type !== 'or' && (
                  <button type="button" className="bifrost-search__chip-remove" aria-label={`Remove ${chipLabel(t)}`}
                    onClick={() => { setQuery((current) => removeToken(current, i)); input.current?.focus(); }}>×</button>
                )}
              </li>
            ))}
          </ul>
        )}
        <div id={hintId} className="bifrost-search__hints">
          {parsed.hints.map((h) => <p key={h} className="dba-dt-hint" role="note">{h}</p>)}
        </div>
        {advancedOpen && (
          <AdvancedPanel id={advancedId} state={panel} onChange={setPanel} />
        )}

        <div className="bifrost-split bifrost-search__body">
          <nav className="bifrost-split__side bifrost-search__facets" aria-label="Narrow the search">
            {result && <Facets result={result} onNarrow={narrow} />}
          </nav>
          <div className="bifrost-split__main dba-dt-results bifrost-search__results" ref={list}>
            {parsed.empty && query.trim().length === 0 && (
              <p className="dba-dt-hint">Type a name, a phrase in quotes, or an operator such as table:, column:, in:orders or kind:procedure.</p>
            )}
            <DbaRequestStatus loading={search.loading} error={search.error} onRetry={search.reload} />
            {section?.unavailable && <DbaUnavailableCard reason={section.unavailable} title="Search" />}
            {section?.partial.map((p) => <p key={p.sentence} className="dba-dt-muted" role="note">{p.sentence}</p>)}
            {result && !sent.empty && (
              <>
                <p role="status" className="dba-dt-count">
                  {resultCount(result)}
                  {result.truncated && ` Showing the first ${result.hits.length}; narrow the search to see the rest.`}
                </p>
                {content && content.state !== 'searched' && content.state !== 'no-terms' && content.reason && (
                  <p className="bifrost-search__content-off" role="note" data-content-state={content.state}>{content.reason}</p>
                )}
                {content?.timedOut && (
                  <p className="dba-dt-muted" role="note">
                    Row search stopped at its time limit after {plural(content.tablesSearched, 'table')} of {content.tablesTotal}.
                  </p>
                )}
                {groups.map((group) => (
                  <section key={group.kind} className="dba-dt-group" aria-label={`${KIND_LABELS[group.kind][1]} (${group.hits.length})`}>
                    <h3 className="dba-dt-group__title">{KIND_LABELS[group.kind][1]} <span className="dba-dt-muted">{group.hits.length}</span></h3>
                    <ul className="dba-dt-hits">
                      {group.hits.map((hit) => {
                        const key = keyOf(hit);
                        const open = primary(hit);
                        return (
                          <li key={key} className="bifrost-search__hit">
                            <div className="dba-dt-hit-row">
                              <span tabIndex={-1} data-search-hit className="dba-dt-hit" onKeyDown={(e) => onRowKeyDown(e, open)}
                                data-kind={hit.kind}>
                                {hit.kind !== 'schema' && <span className="dba-dt-hit__type">{[hit.schema, hit.table].filter(Boolean).join('.')}.</span>}
                                <span className="dba-dt-hit__name">{highlight(hit.name, terms)}</span>
                                {hit.subKind && <span className="dba-dt-badge">{hit.subKind}</span>}
                                {hit.dataType && <span className="dba-dt-hit__type">{hit.dataType}</span>}
                                {hit.family && <span className="dba-dt-badge" data-family={hit.family}>{hit.family}</span>}
                                {hit.hiddenInApi && <span className="dba-dt-badge dba-dt-badge--warn">hidden in API</span>}
                                {hit.matchedIn !== 'name' && hit.matchedIn !== 'scope' && <span className="dba-dt-badge">in {hit.matchedIn}</span>}
                              </span>
                              <span className="dba-dt-hit__actions">
                                {hit.graphQlTable && navigation.openTable && (
                                  <button type="button" className="dba-dt-button"
                                    aria-label={`Open table ${hit.table ?? hit.name} in the Data pane`}
                                    onClick={() => go(() => navigation.openTable!(hit.graphQlTable!))}>Open table</button>
                                )}
                                {hit.graphQlTable && navigation.openDiagram && (
                                  <button type="button" className="dba-dt-button"
                                    aria-label={`Diagram: show ${hit.table ?? hit.name} in the ER diagram`}
                                    onClick={() => go(() => navigation.openDiagram!(hit.graphQlTable!))}>Diagram</button>
                                )}
                                {navigation.focusTable && (hit.kind === 'table' || hit.kind === 'column') && (
                                  <button type="button" className="dba-dt-button"
                                    aria-label={`View diff: compare ${hit.table ?? hit.name} raw and API rows`}
                                    onClick={() => go(() => navigation.focusTable!({ tab: 'viewdiff', schema: hit.schema, table: hit.table ?? hit.name }))}>View diff</button>
                                )}
                                {hit.definition && (
                                  <button type="button" className="dba-dt-button" aria-expanded={expanded === key}
                                    aria-label={`${expanded === key ? 'Hide' : 'Show'} the definition of ${hitPath(hit)}`}
                                    onClick={() => setExpanded((e) => (e === key ? null : key))}>Definition</button>
                                )}
                              </span>
                            </div>
                            {(hit.snippet || hit.detail) && (
                              <p className="bifrost-search__snippet">{highlight(hit.snippet ?? hit.detail ?? '', terms)}</p>
                            )}
                            {expanded === key && hit.definition && (
                              <pre className="bifrost-search__definition" tabIndex={0} aria-label={`Definition of ${hitPath(hit)}`}>{hit.definition}</pre>
                            )}
                          </li>
                        );
                      })}
                    </ul>
                  </section>
                ))}
                {content && content.state === 'searched' && content.hits.length > 0 && (
                  <section className="dba-dt-group" aria-label={`Rows (${content.hits.length})`}>
                    <h3 className="dba-dt-group__title">Rows <span className="dba-dt-muted">{content.hits.length}</span></h3>
                    <ul className="dba-dt-hits">
                      {content.hits.map((hit) => {
                        const filter = rowFilter(hit);
                        const open = hit.graphQlTable && filter && navigation.openTable ? () => go(() => navigation.openTable!(hit.graphQlTable!, filter)) : null;
                        return (
                          <li key={`${hit.schema}.${hit.table}:${hit.keyText}`} className="bifrost-search__hit">
                            <div className="dba-dt-hit-row">
                              <span tabIndex={-1} data-search-hit className="dba-dt-hit" onKeyDown={(e) => onRowKeyDown(e, open)}
                                data-kind="content">
                                <span className="dba-dt-hit__type">{hit.schema}.{hit.table}.{hit.column}</span>
                                {hit.key.length > 0 && <span className="dba-dt-badge">key {hit.keyText}</span>}
                              </span>
                              <span className="dba-dt-hit__actions">
                                {open && (
                                  <button type="button" className="dba-dt-button"
                                    aria-label={`Open row ${hit.keyText} of ${hit.table} in the Data pane`}
                                    onClick={open}>Open row</button>
                                )}
                              </span>
                            </div>
                            <p className="bifrost-search__snippet">{highlight(hit.snippet, terms)}</p>
                          </li>
                        );
                      })}
                    </ul>
                    {content.tables.filter((t) => t.more || t.note).map((t) => (
                      <p key={`${t.schema}.${t.table}`} className="dba-dt-muted">
                        {t.note ? `${t.schema}.${t.table}: ${t.note}` : `${t.schema}.${t.table} has more matching rows; add in:${quoteValue(t.table)} and more words to narrow it.`}
                      </p>
                    ))}
                  </section>
                )}
              </>
            )}
          </div>
        </div>
      </div>
    </div>
  );
}

function keyOf(hit: DbaSearchHit): string {
  return `${hit.kind}:${hit.subKind ?? ''}:${hit.schema}.${hit.table ?? ''}.${hit.name}`;
}

function FacetList({ title, facets, label, onPick }: {
  title: string;
  facets: { value: string; count: number }[];
  label?: (value: string) => string;
  onPick: (value: string) => void;
}) {
  if (facets.length === 0) return null;
  return (
    <section className="bifrost-search__facet" aria-label={title}>
      <h3 className="bifrost-search__facet-title">{title}</h3>
      <ul>
        {facets.slice(0, 12).map((f) => (
          <li key={f.value}>
            {/* The name is the visible text plus a hidden lead-in, so it contains what is seen (WCAG 2.5.3). */}
            <button type="button" className="bifrost-search__facet-button" onClick={() => onPick(f.value)}>
              <span className="bifrost-search__sr-only">Narrow to {title.toLowerCase()} </span>
              <span>{label ? label(f.value) : f.value}</span>{' '}
              <span className="bifrost-search__facet-count">{f.count.toLocaleString()}</span>
            </button>
          </li>
        ))}
      </ul>
    </section>
  );
}

function Facets({ result, onNarrow }: { result: DbaSearchResult; onNarrow: (op: 'kind' | 'schema' | 'in' | 'type', value: string) => void }) {
  return (
    <>
      <FacetList title="Kind" facets={result.facets.kinds} label={(v) => KIND_LABELS[v as SearchKind]?.[1] ?? v} onPick={(v) => onNarrow('kind', v)} />
      <FacetList title="Schema" facets={result.facets.schemas} onPick={(v) => onNarrow('schema', v)} />
      <FacetList title="Table" facets={result.facets.tables} onPick={(v) => onNarrow('in', v)} />
      <FacetList title="Data type" facets={result.facets.families} onPick={(v) => onNarrow('type', v)} />
    </>
  );
}

function AdvancedPanel({ id, state, onChange }: { id: string; state: AdvancedState; onChange: (patch: Partial<AdvancedState>) => void }) {
  const toggleKind = (kind: SearchKind) =>
    onChange({ kinds: state.kinds.includes(kind) ? state.kinds.filter((k) => k !== kind) : [...state.kinds, kind] });
  return (
    <form id={id} className="bifrost-search__advanced" aria-label="Advanced search" onSubmit={(e) => e.preventDefault()}>
      <fieldset className="dba-dt-families">
        <legend>Kinds (none: all)</legend>
        {SEARCH_KINDS.map((kind) => (
          <label key={kind} className="dba-dt-chip">
            <input type="checkbox" checked={state.kinds.includes(kind)} onChange={() => toggleKind(kind)} />
            {KIND_LABELS[kind][1]}
          </label>
        ))}
      </fieldset>
      <div className="dba-dt-controls">
        <label className="dba-dt-field">
          <span>Schema</span>
          <input className="dba-dt-input" value={state.schema} maxLength={256} onChange={(e) => onChange({ schema: e.target.value })} />
        </label>
        <label className="dba-dt-field">
          <span>In table</span>
          <input className="dba-dt-input" value={state.table} maxLength={513} placeholder="orders or sales.orders" onChange={(e) => onChange({ table: e.target.value })} />
        </label>
        <label className="dba-dt-field">
          <span>Data type</span>
          <select className="dba-dt-input" value={DATA_FAMILIES.includes(state.family as never) || state.family === '' ? state.family : '__custom'}
            onChange={(e) => onChange({ family: e.target.value === '__custom' ? state.family : e.target.value })}>
            <option value="">Any</option>
            {DATA_FAMILIES.map((f) => <option key={f} value={f}>{f}</option>)}
            {!DATA_FAMILIES.includes(state.family as never) && state.family !== '' && <option value="__custom">{state.family}</option>}
          </select>
        </label>
        <label className="dba-dt-field">
          <span>Match names</span>
          <select className="dba-dt-input" value={state.match} onChange={(e) => onChange({ match: e.target.value as MatchMode })}>
            {MATCH_MODES.map((m) => <option key={m} value={m}>{MATCH_LABELS[m]}</option>)}
          </select>
        </label>
        <label className="dba-dt-check">
          <input type="checkbox" checked={state.content} onChange={(e) => onChange({ content: e.target.checked })} />
          Search row data
        </label>
        <label className="dba-dt-check">
          <input type="checkbox" checked={state.hidden} onChange={(e) => onChange({ hidden: e.target.checked })} />
          Include what the API hides
        </label>
      </div>
    </form>
  );
}
