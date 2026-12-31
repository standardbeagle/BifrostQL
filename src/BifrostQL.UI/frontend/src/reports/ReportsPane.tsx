import { useEffect, useMemo, useState } from 'react';
import type { GraphQLFetcher, SavedObject, SavedObjectsClient } from '@standardbeagle/edit-db';
import { ReportRunner } from './report-runner';
import { usePaneReturn } from '../PaneDeck';
import { useDialogs } from '../lib/dialogs';
import { useDraftGuard } from '../lib/draft-guard';
import { chooseSaveSlot } from '../lib/saved-names';
import { openReport, reportStore, REPORT_TYPE, saveReport } from './report-store';
import { reportDefinitionProblem, reportTotalLabel, type ReportDefinition, type ReportGroupBand, type ReportTotal } from './report-definition';
import { isBinaryColumn, PANE_SCHEMA_QUERY, toPaneTables, paneColumnLabel, type PaneTable } from '../lib/pane-schema';
import { parseQueryDefinition } from '../designer/saved-query';
import { SAVED_QUERY_TYPE } from '../designer/saved-query-store';
import { resolveSavedQueryPivotSource } from '../pivot/PivotPane';
import './reports.css';

/** What the report editor edits: the parts of a ReportDefinition it offers. */
interface ReportDraft {
  name: string;
  table: string;
  columns: string[];
  groupBy: string;
  countTotals: boolean;
  /** The saved report being edited: what the editor has no control for comes from here. */
  base?: { name: string; definition: ReportDefinition };
}

const emptyDraft = (): ReportDraft => ({ name: 'Untitled report', table: '', columns: [], groupBy: '', countTotals: true });

const countsRows = (definition: ReportDefinition) => (definition.grandTotals ?? []).some((total) => total.op === 'count');
const columnTotals = (totals: ReportTotal[] | undefined) => (totals ?? []).filter((total) => total.op !== 'count');

/** `totals` with a row count added or removed; every other total stays. */
function withRowCount(totals: ReportTotal[] | undefined, counted: boolean): ReportTotal[] | undefined {
  const next: ReportTotal[] = !counted ? columnTotals(totals)
    : totals?.some((total) => total.op === 'count') ? totals
    : [...(totals ?? []), { op: 'count' }];
  return next.length ? next : undefined;
}

/**
 * The group bands a draft saves. The editor offers the first band's column;
 * that band keeps its direction and totals, and the bands under it stay.
 */
function draftBands(draft: ReportDraft, kept: ReportDefinition | undefined): ReportGroupBand[] | undefined {
  if (!draft.groupBy) return undefined;
  const [first, ...rest] = kept?.groupBands ?? [];
  if (!first) return [{ column: draft.groupBy, sortDir: 'asc', ...(draft.countTotals ? { totals: [{ op: 'count' }] } : {}) }];
  return [{ ...first, column: draft.groupBy }, ...rest.filter((band) => band.column !== draft.groupBy)];
}

/**
 * The definition a draft saves as: the saved definition with the editor's
 * choices applied. A change of table keeps only what does not name a column or
 * row of the old one; {@link removedByDraft} says what that drops. Exported for
 * tests.
 */
export function draftToDefinition(draft: ReportDraft): ReportDefinition {
  const base = draft.base?.definition;
  // The parts that fit the draft's table.
  const kept = base && base.source.table === draft.table ? base : undefined;
  const recount = !kept || countsRows(kept) !== draft.countTotals;
  let groupBands = draftBands(draft, kept);
  let grandTotals = kept?.grandTotals;
  if (recount) {
    grandTotals = withRowCount(grandTotals, draft.countTotals);
    groupBands = groupBands?.map(({ totals, ...band }) => {
      const next = withRowCount(totals, draft.countTotals);
      return next ? { ...band, totals: next } : band;
    });
  }
  const header = base?.pageHeader;
  const definition: ReportDefinition = {
    ...base,
    source: kept ? kept.source : { kind: 'table', table: draft.table },
    columns: draft.columns.map((column) => kept?.columns.find((item) => item.column === column) ?? { column }),
    groupBands,
    grandTotals,
    pageHeader: !base ? { title: draft.name, timestamp: true, pageNumber: true }
      // A title that was the report's name follows a rename.
      : header?.title === draft.base!.name ? { ...header, title: draft.name } : header,
  };
  if (!groupBands) delete definition.groupBands;
  if (!grandTotals) delete definition.grandTotals;
  if (!definition.pageHeader) delete definition.pageHeader;
  return definition;
}

/** What saving would take out of the saved report beyond what the editor shows as unchecked. */
function removedByDraft(draft: ReportDraft, savedTable: PaneTable | undefined): string[] {
  const base = draft.base?.definition;
  if (!base || !draft.table) return [];
  const bands = base.groupBands ?? [];
  const sameTable = base.source.table === draft.table;
  if (sameTable && draft.groupBy) return [];
  const label = (total: ReportTotal) => reportTotalLabel(total, (column) => paneColumnLabel(savedTable, column));
  const subtotals = columnTotals(bands.flatMap((band) => band.totals ?? [])).map((total) => `the ${label(total)} group subtotal`);
  const removed = sameTable ? subtotals : [
    ...(base.source.filter ? ['the filter'] : []),
    ...(base.source.kind === 'saved-query' ? ['the link to its saved query'] : []),
    ...[...columnTotals(base.grandTotals), ...columnTotals(bands.flatMap((band) => band.totals ?? []))].map(label),
  ];
  if (bands.length > 1) removed.push('the further group levels');
  return [...new Set(removed)];
}

function definitionToDraft(name: string, definition: ReportDefinition): ReportDraft {
  return {
    name,
    table: definition.source.table,
    columns: definition.columns.map((column) => column.column),
    groupBy: definition.groupBands?.[0]?.column ?? '',
    countTotals: countsRows(definition),
    base: { name, definition },
  };
}

/**
 * The definition a report runs as. A saved-query source is read from its saved
 * query, under the pivot's rule (one table, no joins); one that can't be read
 * gives the reason and no definition, so its table is never shown unfiltered.
 * Null while the saved queries or the schema are still loading.
 */
function runnableReport(definition: ReportDefinition, queries: readonly SavedObject[] | null, tables: readonly PaneTable[]): { definition: ReportDefinition } | { problem: string } | null {
  if (definition.source.kind !== 'saved-query') return { definition };
  if (!queries || tables.length === 0) return null;
  const { id, kind: _kind, ...source } = definition.source;
  const saved = queries.find((query) => query.id === id);
  if (!saved) return { problem: 'Its saved query no longer exists.' };
  const query = parseQueryDefinition(saved.definition);
  if (!query) return { problem: `Its saved query "${saved.name}" is not one this version can read.` };
  if (query.state.tables.length !== 1 || query.state.joins.length !== 0) return { problem: `A report can run a saved query only when it reads one table with no joins, and "${saved.name}" does not.` };
  try {
    const { table, filter, filterType } = resolveSavedQueryPivotSource(query, tables);
    if (table !== source.table) return { problem: `Its saved query "${saved.name}" reads ${table}, not ${source.table}.` };
    // The saved query's filter replaces the report's copy of it; a query without one leaves the report's own.
    return { definition: { ...definition, source: { ...source, kind: 'table', ...(filter ? { filter, filterType } : {}) } } };
  } catch (reason) { return { problem: reason instanceof Error ? reason.message : String(reason) }; }
}

/**
 * Saved reports: list, run, and author. Before UI-031 the pane only listed and
 * ran saved reports, and nothing in the UI called saveReport, so a user could
 * never make the first one. The editor covers the common report: one table,
 * chosen columns, an optional group band, row counts per group and in total.
 * Reports live in the server's saved-object store (`/_saved-objects`).
 */
export function ReportsPane({ fetcher, store = reportStore }: { fetcher: GraphQLFetcher; store?: SavedObjectsClient }) {
  const [reports, setReports] = useState<SavedObject[]>([]);
  const [selected, setSelected] = useState<SavedObject | null>(null);
  // Non-null while the editor is open: a new report, or the selected one.
  const [draft, setDraft] = useState<ReportDraft | null>(null);
  const [tables, setTables] = useState<PaneTable[]>([]);
  // The saved queries a report's source can name; null until they are read.
  const [queries, setQueries] = useState<SavedObject[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const { confirm, dialogs } = useDialogs();
  // The editor's draft against the one it opened with: New report and picking a
  // saved report ask first instead of dropping an edited draft (A-20's sibling).
  const guard = useDraftGuard<ReportDraft | null>(draft, null, 'report design', confirm, 'The report');
  const editDraft = (next: ReportDraft | null) => { setDraft(next); guard.settle(next); };
  const fail = (reason: unknown) => setError(reason instanceof Error ? reason.message : String(reason));
  const listReports = () => {
    void store.list(REPORT_TYPE).then(setReports).catch(fail);
    void store.list(SAVED_QUERY_TYPE).then(setQueries).catch(fail);
  };
  useEffect(listReports, [store]);
  // Kept mounted across pane switches: pick up reports saved elsewhere meanwhile.
  usePaneReturn(listReports);
  useEffect(() => {
    let live = true;
    fetcher.query<{ _maxQueryRows?: number; _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY)
      .then((result) => { if (live) setTables(toPaneTables(result._dbSchema ?? [], result._maxQueryRows)); })
      .catch((reason) => { if (live) fail(reason); });
    return () => { live = false; };
  }, [fetcher]);
  const definition = selected ? openReport(selected) : null;
  const run = useMemo(() => definition && runnableReport(definition, queries, tables), [definition, queries, tables]);
  const table = useMemo(() => tables.find((t) => t.graphQlName === draft?.table), [tables, draft?.table]);
  // A binary column prints as base64 (140 KB of it for one PNG) and groups by its bytes: it is not offered (H-49).
  const readableColumns = useMemo(() => (table?.columns ?? []).filter((column) => !isBinaryColumn(column)), [table]);
  // The run prints the report table's column labels and linked-row labels.
  const reportTable = useMemo(() => tables.find((t) => t.graphQlName === definition?.source.table), [tables, definition?.source.table]);
  const presentation = useMemo(() => ({ table: reportTable }), [reportTable]);
  const canSave = !!draft && !!draft.table && draft.columns.length > 0 && draft.name.trim() !== '';
  const removed = draft ? removedByDraft(draft, reportTable) : [];
  // Back on the saved report's own table, its columns and grouping come back with it.
  const chooseTable = (name: string) => {
    if (!draft) return;
    const base = draft.base?.definition;
    const restored = base && base.source.table === name ? definitionToDraft(name, base) : { columns: [], groupBy: '' };
    setDraft({ ...draft, table: name, columns: restored.columns, groupBy: restored.groupBy });
  };

  const save = async () => {
    if (!draft || !canSave) return;
    try {
      // Editing the selected report re-saves it (same id + version); New report cleared the selection.
      const editing = selected;
      const name = draft.name.trim();
      const choice = await chooseSaveSlot({ objects: reports, name, active: editing, noun: "report", confirm });
      if ("cancelled" in choice) return;
      if ("refused" in choice) { setError(choice.refused); return; }
      const object = await saveReport(store, { ...choice.slot, name, definition: draftToDefinition({ ...draft, name }) });
      setReports((current) => [...current.filter((item) => item.id !== object.id), object]);
      setSelected(object);
      editDraft(null);
      setError(null);
    } catch (reason) { fail(reason); }
  };
  const remove = async () => {
    if (!selected) return;
    if (!(await confirm({ title: 'Delete report?', description: `Delete the saved report "${selected.name}"? This cannot be undone.`, confirmLabel: 'Delete', destructive: true }))) return;
    try {
      await store.remove(REPORT_TYPE, selected.id);
      setReports((current) => current.filter((item) => item.id !== selected.id));
      setSelected(null);
      setError(null);
    } catch (reason) { fail(reason); }
  };
  const toggleColumn = (column: string) => setDraft((d) => d && ({ ...d, columns: d.columns.includes(column) ? d.columns.filter((c) => c !== column) : [...d.columns, column] }));

  return <div className="bifrost-reports-pane bifrost-split">
    {dialogs}
    <nav aria-label="Saved reports" className="bifrost-pane-sidebar bifrost-split__side">
      <h2>Reports</h2>
      <button type="button" className="bifrost-btn bifrost-btn--primary" onClick={() => void guard.replaceDraft(() => { setSelected(null); editDraft(emptyDraft()); }, { action: 'start a new report', confirmLabel: 'Discard and start new' })}>New report</button>
      {reports.length === 0 && <p className="bifrost-pane-empty">No saved reports yet.</p>}
      {reports.map((report) => <button type="button" key={report.id} className="bifrost-pane-sidebar__item" aria-pressed={selected?.id === report.id} onClick={() => void guard.replaceDraft(() => { setSelected(report); editDraft(null); }, { action: `open "${report.name}"`, confirmLabel: 'Discard and open' })}>{report.name}</button>)}
    </nav>
    <div className="bifrost-reports-pane__main bifrost-split__main">
      {error && <p role="alert" className="bifrost-pane-error">{error}</p>}
      {draft ? (
        <form className="bifrost-report-editor" aria-label="Report editor" onSubmit={(e) => { e.preventDefault(); void save(); }}>
          <div className="bifrost-pane-toolbar">
            <label>Report name <input value={draft.name} onChange={(e) => setDraft({ ...draft, name: e.target.value })} /></label>
            <label>Table <select aria-label="Report table" value={draft.table} onChange={(e) => chooseTable(e.target.value)}>
              <option value="">Choose a table</option>
              {tables.map((t) => <option key={t.graphQlName} value={t.graphQlName}>{t.label}</option>)}
            </select></label>
            <label>Group by <select aria-label="Report group by" value={draft.groupBy} disabled={!table} onChange={(e) => setDraft({ ...draft, groupBy: e.target.value })}>
              <option value="">No grouping</option>
              {readableColumns.map((c) => <option key={c.graphQlName} value={c.graphQlName}>{c.label}</option>)}
            </select></label>
            <label className="bifrost-check"><input type="checkbox" checked={draft.countTotals} onChange={(e) => setDraft({ ...draft, countTotals: e.target.checked })} /> Row counts</label>
          </div>
          {table && <fieldset className="bifrost-report-editor__columns"><legend>Columns</legend>
            {readableColumns.map((c) => <label key={c.graphQlName} className="bifrost-check"><input type="checkbox" checked={draft.columns.includes(c.graphQlName)} onChange={() => toggleColumn(c.graphQlName)} /> {c.label}</label>)}
          </fieldset>}
          {!canSave && <p className="bifrost-pane-hint">Name the report, choose a table and at least one column to save it.</p>}
          {removed.length > 0 && <p role="status" className="bifrost-pane-hint">Saving removes from this report: {removed.join(', ')}.</p>}
          <div className="bifrost-pane-toolbar">
            <button type="submit" className="bifrost-btn bifrost-btn--primary" disabled={!canSave}>Save report</button>
            <button type="button" className="bifrost-btn" onClick={() => editDraft(null)}>Cancel</button>
          </div>
        </form>
      ) : definition && selected ? (
        <>
          <div className="bifrost-pane-toolbar bifrost-report-actions">
            <button type="button" className="bifrost-btn" onClick={() => editDraft(definitionToDraft(selected.name, definition))}>Edit report</button>
            <button type="button" className="bifrost-btn bifrost-btn--danger" onClick={() => void remove()}>Delete report</button>
          </div>
          {!run ? <p className="bifrost-pane-empty">Reading the saved query…</p>
            : 'problem' in run ? <p role="alert" className="bifrost-pane-error">"{selected.name}" can't run. {run.problem}</p>
            : <ReportRunner definition={run.definition} fetcher={fetcher} presentation={presentation} />}
        </>
      ) : selected ? (
        <>
          <p role="alert" className="bifrost-pane-error">"{selected.name}" can't be opened: {reportDefinitionProblem(selected.definition)}</p>
          <div className="bifrost-pane-toolbar">
            <button type="button" className="bifrost-btn bifrost-btn--danger" onClick={() => void remove()}>Delete report</button>
          </div>
        </>
      ) : <p className="bifrost-pane-empty">Select a saved report to run it, or make one with New report.</p>}
    </div>
  </div>;
}
