import { useEffect, useId, useState } from 'react';
import { dbaViewDiff } from '../dba-bridge';
import { useDbaNavigation, type DbaTableFocus } from '../dba-navigation';
import { DbaRequestStatus, DbaUnavailableCard } from '../DbaUnavailableCard';
import { DbaValueText } from '../datatools/DbaValueText';
import { TablePicker, useBuilderSchema, type PickedTable } from '../datatools/TablePicker';
import { DEFAULT_PROFILES, fetchProfiles } from '../../profiles/api-profiles';
import type { ApiProfile } from '../../profiles/types';
import type { DbaValue, DbaViewDiff, DbaViewDiffRow } from '../types';
import { useDbaRequest } from '../useDbaRequest';

export type ViewDiffMode = 'raw' | 'api' | 'diff';
export const VIEW_DIFF_PAGE = 100;

export const ROW_REASON_TEXT: Record<string, string> = {
  'soft-deleted': 'Soft-deleted',
  'tenant-filter': 'Outside the tenant',
  'policy-filter': 'Outside the read policy',
  unknown: 'Not served (reason unknown)',
};

export const COLUMN_REASON_TEXT: Record<string, string> = {
  hidden: 'Hidden in API',
  renamed: 'Renamed in API',
  label: 'Labelled in API',
};

/** The rows a mode shows: raw shows every raw row, API only served rows, Diff only rows that differ. */
export function rowsFor(diff: DbaViewDiff, mode: ViewDiffMode): DbaViewDiffRow[] {
  if (mode === 'raw') return diff.rows;
  if (mode === 'api') return diff.rows.filter((r) => r.inApi);
  return diff.rows.filter((r) => !r.inApi || r.diffCells.length > 0);
}

const cellText = (v: DbaValue | undefined) => (v === null || v === undefined ? 'NULL' : String(v));

/**
 * One table as the database holds it beside the API's view of it (spec G2). Raw shows every
 * row and column; API shows what the API serves; Diff shows only what differs. A row the API
 * leaves out carries its reason; a column it hides is striped. "Show queries" opens both
 * sides' SQL and GraphQL side by side.
 */
export function ViewDiffView({ focus }: { focus?: DbaTableFocus | null }) {
  const nav = useDbaNavigation();
  const { schema } = useBuilderSchema();
  const [table, setTable] = useState<PickedTable | null>(focus ? { schema: focus.schema, table: focus.table } : null);
  // '' is the endpoint's default model; otherwise a server profile name from /api/profiles.
  const [profile, setProfile] = useState('');
  const [profiles, setProfiles] = useState<ApiProfile[]>(DEFAULT_PROFILES);
  const [mode, setMode] = useState<ViewDiffMode>('diff');
  const [offset, setOffset] = useState(0);
  const [showQueries, setShowQueries] = useState(false);
  const drawerId = useId();
  const profileId = useId();

  useEffect(() => {
    let live = true;
    void fetchProfiles().then((r) => { if (live) setProfiles(r.profiles); });
    return () => { live = false; };
  }, []);

  useEffect(() => {
    if (!focus) return;
    setTable({ schema: focus.schema, table: focus.table });
    setOffset(0);
  }, [focus?.nonce]); // eslint-disable-line react-hooks/exhaustive-deps -- a request is its nonce

  const request = useDbaRequest(
    (signal) => dbaViewDiff(
      { schema: table!.schema, table: table!.table, profile: profile || undefined, limit: VIEW_DIFF_PAGE, offset },
      { signal },
    ),
    [table?.schema, table?.table, profile, offset],
    { enabled: table !== null },
  );

  const section = request.data;
  const diff = section?.data ?? null;
  const graphQlTable = schema?.tables.find((t) => t.schema === table?.schema && t.name === table?.table)?.graphQlName;
  const shownColumns = diff ? (mode === 'api' ? diff.columns.filter((c) => c.api) : diff.columns) : [];
  const rows = diff ? rowsFor(diff, mode) : [];
  const missing = diff ? diff.rows.filter((r) => !r.inApi).length : 0;
  const differing = diff ? diff.rows.filter((r) => r.inApi && r.diffCells.length > 0).length : 0;

  return (
    <div className="dba-view dba-dt-view">
      <div className="dba-dt-controls">
        <TablePicker schema={schema} value={table} onChange={(t) => { setTable(t); setOffset(0); }} />
        <span className="dba-dt-field">
          <label htmlFor={profileId}>API profile</label>
          <select id={profileId} className="dba-dt-input" value={profile}
            onChange={(e) => { setProfile(e.target.value); setOffset(0); }}>
            {profiles.map((p) => <option key={p.id} value={p.serverProfile ?? ''}>{p.label}</option>)}
          </select>
        </span>
        {graphQlTable && nav.openTable && (
          <button type="button" className="dba-dt-button" onClick={() => nav.openTable!(graphQlTable)}>Open in Data pane</button>
        )}
      </div>

      {table === null && <p role="note" className="dba-dt-hint">Choose a table to compare its raw rows with what the API serves.</p>}
      <DbaRequestStatus loading={request.loading} error={request.error} onRetry={request.reload} />
      {section?.unavailable && <DbaUnavailableCard reason={section.unavailable} title="View diff" />}

      {diff && (
        <>
          <div role="group" aria-label="Show" className="dba-dt-segmented">
            {([['raw', 'Raw'], ['api', 'API'], ['diff', 'Diff']] as const).map(([value, label]) => (
              <button key={value} type="button" aria-pressed={mode === value}
                className="dba-dt-button" data-active={mode === value} onClick={() => setMode(value)}>
                {label}
              </button>
            ))}
          </div>

          <p role="status" className="dba-dt-count">
            {diff.rows.length} raw rows; {missing} not served by the API; {differing} served differently.
            {diff.profile !== 'default' && ` Profile: ${diff.profile}.`}
          </p>

          {diff.apiRefusal && <p role="note" className="dba-dt-refusal">{diff.apiRefusal}</p>}

          {diff.appliedRules.length > 0 && (
            <section aria-label="Rules the API applies" className="dba-dt-rules">
              <h4 className="dba-dt-subtitle">Rules the API applies</h4>
              <ul>
                {diff.appliedRules.map((rule, i) => (
                  <li key={`${rule.key}-${i}`}><code>{rule.key}: {rule.value}</code> {rule.effect}</li>
                ))}
              </ul>
            </section>
          )}

          <div className="dba-dt-table-wrap" tabIndex={0} role="region" aria-label={`${diff.table.schema}.${diff.table.name} rows`}>
            <table className="dba-dt-table">
              <thead>
                <tr>
                  {mode !== 'api' && <th scope="col">In API</th>}
                  {shownColumns.map((c) => (
                    <th key={c.name} scope="col" data-hidden-in-api={c.reason === 'hidden' || undefined}
                      className={c.reason === 'hidden' ? 'dba-dt-striped' : undefined}>
                      <span>{mode === 'api' && c.api ? (c.api.label ?? c.api.graphQlName) : c.name}</span>
                      {c.reason && mode !== 'api' && (
                        <span className="dba-dt-badge" data-reason={c.reason}>
                          {COLUMN_REASON_TEXT[c.reason]}{c.reason === 'renamed' && c.api ? `: ${c.api.graphQlName}` : ''}
                          {c.reason === 'label' && c.api?.label ? `: ${c.api.label}` : ''}
                        </span>
                      )}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {rows.length === 0 && (
                  <tr><td colSpan={shownColumns.length + 1}>{mode === 'diff' ? 'The API serves these rows unchanged.' : 'No rows.'}</td></tr>
                )}
                {rows.map((row) => (
                  <tr key={row.key} data-in-api={row.inApi} className={row.inApi ? undefined : 'dba-dt-row-missing'}>
                    {mode !== 'api' && (
                      <td>
                        {row.inApi
                          ? (row.diffCells.length > 0 ? <span className="dba-dt-badge dba-dt-badge--warn">Differs</span> : 'Yes')
                          : <span className="dba-dt-badge dba-dt-badge--warn" data-reason={row.reason ?? undefined}>
                              {row.reason ? ROW_REASON_TEXT[row.reason] : 'Not served'}
                            </span>}
                      </td>
                    )}
                    {shownColumns.map((c) => {
                      const changed = row.diffCells.includes(c.name);
                      const value = mode === 'api' ? row.api?.[c.name] : row.raw[c.name];
                      return (
                        <td key={c.name}
                          className={[c.reason === 'hidden' ? 'dba-dt-striped' : '', changed ? 'dba-dt-changed' : ''].join(' ').trim() || undefined}
                          title={changed ? `API: ${cellText(row.api?.[c.name])}` : undefined}>
                          <DbaValueText value={value} />
                          {changed && mode !== 'api' && <span className="dba-dt-sr"> (API shows {cellText(row.api?.[c.name])})</span>}
                        </td>
                      );
                    })}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>

          <div className="dba-dt-pager">
            <button type="button" className="dba-dt-button" disabled={offset === 0}
              onClick={() => setOffset(Math.max(0, offset - VIEW_DIFF_PAGE))}>Previous</button>
            <span>Rows {offset + 1}–{offset + diff.rows.length}</span>
            <button type="button" className="dba-dt-button" disabled={!diff.truncated}
              onClick={() => setOffset(offset + VIEW_DIFF_PAGE)}>Next</button>
            <button type="button" className="dba-dt-button" aria-expanded={showQueries} aria-controls={drawerId}
              onClick={() => setShowQueries(!showQueries)}>{showQueries ? 'Hide queries' : 'Show queries'}</button>
          </div>

          {showQueries && (
            <section id={drawerId} className="dba-dt-drawer" aria-label="Generated queries">
              <div>
                <h4 className="dba-dt-subtitle">Raw: SQL</h4>
                <pre tabIndex={0} aria-label="Raw SQL"><code>{diff.sql.raw}</code></pre>
              </div>
              <div>
                <h4 className="dba-dt-subtitle">API: SQL</h4>
                <pre tabIndex={0} aria-label="API SQL"><code>{diff.sql.api || '(the API ran no query)'}</code></pre>
                <h4 className="dba-dt-subtitle">API: GraphQL</h4>
                <pre tabIndex={0} aria-label="API GraphQL"><code>{diff.graphQl.api || '(none)'}</code></pre>
              </div>
            </section>
          )}
        </>
      )}
    </div>
  );
}
