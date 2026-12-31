import { useEffect, useMemo, useState } from 'react';
import type { GraphQLFetcher, SavedObject, SavedObjectsClient } from '@standardbeagle/edit-db';
import { ReportRunner } from './report-runner';
import { usePaneReturn } from '../PaneDeck';
import { useDialogs } from '../lib/dialogs';
import { useDraftGuard } from '../lib/draft-guard';
import { chooseSaveSlot } from '../lib/saved-names';
import { openReport, reportStore, REPORT_TYPE, saveReport } from './report-store';
import type { ReportDefinition } from './report-definition';
import { isBinaryColumn, PANE_SCHEMA_QUERY, toPaneTables, type PaneTable } from '../lib/pane-schema';
import './reports.css';

/** What the report editor edits: the parts of a ReportDefinition it offers. */
interface ReportDraft {
  name: string;
  table: string;
  columns: string[];
  groupBy: string;
  countTotals: boolean;
}

const emptyDraft = (): ReportDraft => ({ name: 'Untitled report', table: '', columns: [], groupBy: '', countTotals: true });

/** The definition a draft saves as. Exported for tests. */
export function draftToDefinition(draft: ReportDraft): ReportDefinition {
  const count = draft.countTotals ? [{ op: 'count' as const }] : undefined;
  return {
    source: { kind: 'table', table: draft.table },
    columns: draft.columns.map((column) => ({ column })),
    ...(draft.groupBy ? { groupBands: [{ column: draft.groupBy, sortDir: 'asc' as const, ...(count ? { totals: count } : {}) }] } : {}),
    ...(count ? { grandTotals: count } : {}),
    pageHeader: { title: draft.name, timestamp: true, pageNumber: true },
  };
}

function definitionToDraft(name: string, definition: ReportDefinition): ReportDraft {
  return {
    name,
    table: definition.source.table,
    columns: definition.columns.map((column) => column.column),
    groupBy: definition.groupBands?.[0]?.column ?? '',
    countTotals: (definition.grandTotals ?? []).some((total) => total.op === 'count'),
  };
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
  const [error, setError] = useState<string | null>(null);
  const { confirm, dialogs } = useDialogs();
  // The editor's draft against the one it opened with: New report and picking a
  // saved report ask first instead of dropping an edited draft (A-20's sibling).
  const guard = useDraftGuard<ReportDraft | null>(draft, null, 'report design', confirm, 'The report');
  const editDraft = (next: ReportDraft | null) => { setDraft(next); guard.settle(next); };
  const fail = (reason: unknown) => setError(reason instanceof Error ? reason.message : String(reason));
  const listReports = () => { void store.list(REPORT_TYPE).then(setReports).catch(fail); };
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
  const table = useMemo(() => tables.find((t) => t.graphQlName === draft?.table), [tables, draft?.table]);
  // A binary column prints as base64 (140 KB of it for one PNG) and groups by its bytes: it is not offered (H-49).
  const readableColumns = useMemo(() => (table?.columns ?? []).filter((column) => !isBinaryColumn(column)), [table]);
  // The run prints the report table's column labels and linked-row labels.
  const reportTable = useMemo(() => tables.find((t) => t.graphQlName === definition?.source.table), [tables, definition?.source.table]);
  const presentation = useMemo(() => ({ table: reportTable }), [reportTable]);
  const canSave = !!draft && !!draft.table && draft.columns.length > 0 && draft.name.trim() !== '';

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
            <label>Table <select aria-label="Report table" value={draft.table} onChange={(e) => setDraft({ ...draft, table: e.target.value, columns: [], groupBy: '' })}>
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
          <ReportRunner definition={definition} fetcher={fetcher} presentation={presentation} />
        </>
      ) : <p className="bifrost-pane-empty">Select a saved report to run it, or make one with New report.</p>}
    </div>
  </div>;
}
