import { useEffect, useId, useState } from 'react';
import { humanizeTableName, tableLabel } from '@bifrostql/react';
import { unmatchedRowPhrase } from '@standardbeagle/edit-db';
import type { BuilderSchema } from '../../lib/builder-bridge';
import { dbaFindDuplicates, dbaFindOrphans, dbaProfileColumns } from '../dba-bridge';
import { useDbaNavigation, type DbaGridFilter, type DbaTableFocus } from '../dba-navigation';
import { DbaRequestStatus, DbaUnavailableCard } from '../DbaUnavailableCard';
import { DbaValueText, dbaValueString } from '../datatools/DbaValueText';
import { TablePicker, useBuilderSchema, type PickedTable } from '../datatools/TablePicker';
import type { DbaColumnProfile, DbaValue } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { Heatmap } from '../viz/Heatmap';
import { plural } from '../../lib/plural';

type Finder = 'orphans' | 'duplicates' | 'profile';
const FINDERS: readonly [Finder, string][] = [['orphans', 'Orphans'], ['duplicates', 'Duplicates'], ['profile', 'Profile']];



/**
 * Types an engine cannot GROUP BY (SQL Server xml/ntext/image and spatial, Postgres json): the
 * duplicates chooser offers them disabled, saying why, rather than letting the scan fail.
 */
const NOT_GROUPABLE = new Set(['xml', 'ntext', 'image', 'geography', 'geometry', 'json']);
export const isGroupable = (type: string) => !NOT_GROUPABLE.has(type.trim().toLowerCase().replace(/\(.*$/, ''));

function graphQlTableOf(schema: BuilderSchema | null, s: string, t: string) {
  return schema?.tables.find((x) => x.schema === s && x.name === t) ?? null;
}

function graphQlColumnOf(schema: BuilderSchema | null, qualified: string | undefined, column: string) {
  if (!qualified) return null;
  return schema?.columns.find((c) => c.table === qualified && c.name === column)?.graphQlName ?? null;
}

/**
 * The orphan line, in the words of the grid's own FK marker ("17 (no matching Products row)"):
 * composite values joined with " · ", as the grid joins them. Unlike the grid, a 0 is not muted
 * to "(none)": this view reports broken links.
 */
export function orphanText(values: DbaValue[], parentLabel: string): string {
  return `${values.map(dbaValueString).join(' · ')} (${unmatchedRowPhrase(parentLabel)})`;
}

/**
 * The grid filter that opens exactly the child rows holding one orphan value: an `_eq` on
 * every child column of the link (a composite link is matched on all of them, never the first
 * alone). Null when a column has no GraphQL field.
 */
export function orphanRowsFilter(childGraphQlColumns: (string | null)[], values: DbaValue[]): DbaGridFilter[] | null {
  if (childGraphQlColumns.length !== values.length || childGraphQlColumns.some((c) => c === null)) return null;
  return childGraphQlColumns.map((column, i) => ({ column: column!, operator: '_eq', value: values[i] }));
}

/** The 20 histogram bins as a text sparkline, for a compact cell and a screen reader. */
export function sparkline(bins: number[]): string {
  const blocks = '▁▂▃▄▅▆▇█';
  const max = Math.max(0, ...bins);
  if (max === 0) return '';
  return bins.map((b) => blocks[Math.min(blocks.length - 1, Math.floor((b / max) * (blocks.length - 1)))]).join('');
}

function OrphansPanel({ schema, table }: { schema: BuilderSchema | null; table: PickedTable | null }) {
  const nav = useDbaNavigation();
  const [include, setInclude] = useState<'both' | 'constraints' | 'inferred'>('both');
  const [includeEnforced, setIncludeEnforced] = useState(false);
  const [run, setRun] = useState(0);
  const scopeSchema = table?.schema ?? schema?.tables[0]?.schema ?? null;
  const request = useDbaRequest(
    (signal) => dbaFindOrphans({ schema: scopeSchema!, table: table?.table, include, includeEnforced, limit: 50 }, { signal }),
    [scopeSchema, table?.table, include, includeEnforced, run],
    { enabled: run > 0 && scopeSchema !== null },
  );
  const result = request.data?.data ?? null;

  return (
    <div className="dba-dt-finder">
      <div className="dba-dt-controls">
        <label className="dba-dt-field">
          <span>Links</span>
          <select className="dba-dt-input" value={include} onChange={(e) => setInclude(e.target.value as typeof include)}>
            <option value="both">Declared and inferred</option>
            <option value="constraints">Declared keys only</option>
            <option value="inferred">Inferred by name only</option>
          </select>
        </label>
        <label className="dba-dt-check">
          <input type="checkbox" checked={includeEnforced} onChange={(e) => setIncludeEnforced(e.target.checked)} />
          Also check keys the database enforces
        </label>
        <button type="button" className="dba-dt-button" disabled={scopeSchema === null} onClick={() => setRun((r) => r + 1)}>
          {table ? `Find orphans in ${table.table}` : 'Find orphans in every table'}
        </button>
      </div>
      <DbaRequestStatus loading={request.loading} error={request.error} onRetry={request.reload} />
      {request.data?.unavailable && <DbaUnavailableCard reason={request.data.unavailable} title="Orphans" />}
      {result && (
        <>
          <p role="status" className="dba-dt-count">
            {orphanLinksText(result.links.filter((l) => l.orphanRows > 0).length, result.linksChecked)}
          </p>
          <ul className="dba-dt-cards">
            {result.links.map((link) => {
              const child = graphQlTableOf(schema, link.child.schema, link.child.name);
              const parent = graphQlTableOf(schema, link.parent.schema, link.parent.name);
              const parentLabel = parent && schema ? tableLabel(parent, schema.tables) : humanizeTableName(link.parent.name);
              const childColumns = link.childColumns.map((c) => graphQlColumnOf(schema, child?.qualified, c));
              return (
                <li key={`${link.child.schema}.${link.child.name}(${link.childColumns.join(',')})->${link.parent.name}`} className="dba-dt-card"
                  data-link-source={link.source}>
                  <h4 className="dba-dt-subtitle">
                    {link.child.name}.{link.childColumns.join(', ')} → {link.parent.name}.{link.parentColumns.join(', ')}
                    <span className="dba-dt-badge">{link.source === 'constraint' ? 'declared key' : 'inferred by name'}</span>
                  </h4>
                  {link.skipped ? (
                    <p role="note">{link.skipped}</p>
                  ) : link.orphanRows === 0 ? (
                    <p>No orphans.</p>
                  ) : (
                    <>
                      <p>{plural(link.orphanRows, 'row')} {link.orphanRows === 1 ? 'holds' : 'hold'} {plural(link.distinctValues, 'value')} with no matching {parentLabel} row.</p>
                      <ul className="dba-dt-orphans">
                        {link.orphanValues.map((v) => {
                          const filter = orphanRowsFilter(childColumns, v.values);
                          return (
                            <li key={v.values.map(dbaValueString).join('\u0000')}>
                              <span>{orphanText(v.values, parentLabel)}</span>
                              <span className="dba-dt-muted"> in {plural(v.count, 'row')}</span>
                              {filter && child && nav.openTable && (
                                <button type="button" className="dba-dt-button dba-dt-button--small"
                                  aria-label={`Open rows: the ${plural(v.count, `${link.child.name} row`)} holding ${v.values.map(dbaValueString).join(' · ')}`}
                                  onClick={() => nav.openTable!(child.graphQlName, filter)}>Open rows</button>
                              )}
                            </li>
                          );
                        })}
                      </ul>
                      {link.truncated && <p className="dba-dt-muted">Showing the most common values only.</p>}
                    </>
                  )}
                </li>
              );
            })}
          </ul>
        </>
      )}
    </div>
  );
}

function ColumnChooser({ schema, table, value, onChange, legend, groupableOnly = false }: {
  schema: BuilderSchema | null; table: PickedTable; value: string[]; onChange: (next: string[]) => void; legend: string; groupableOnly?: boolean;
}) {
  const qualified = graphQlTableOf(schema, table.schema, table.table)?.qualified;
  const columns = schema?.columns.filter((c) => c.table === qualified) ?? [];
  return (
    <fieldset className="dba-dt-families">
      <legend>{legend}</legend>
      {columns.length === 0 && <span className="dba-dt-muted">No columns.</span>}
      {columns.map((c) => {
        const refused = groupableOnly && !isGroupable(c.type);
        return (
          <label key={c.name} className="dba-dt-chip" title={refused ? `${c.type} values cannot be compared or grouped` : undefined}>
            <input type="checkbox" checked={value.includes(c.name)} disabled={refused}
              onChange={() => onChange(value.includes(c.name) ? value.filter((x) => x !== c.name) : [...value, c.name])} />
            {c.name}
            {refused && <span className="dba-dt-muted"> ({c.type}: cannot be compared)</span>}
          </label>
        );
      })}
    </fieldset>
  );
}

function DuplicatesPanel({ schema, table }: { schema: BuilderSchema | null; table: PickedTable | null }) {
  const [columns, setColumns] = useState<string[]>([]);
  const [nullsEqual, setNullsEqual] = useState(false);
  const [run, setRun] = useState(0);
  const request = useDbaRequest(
    (signal) => dbaFindDuplicates({ schema: table!.schema, table: table!.table, columns, nullsEqual, limit: 50 }, { signal }),
    [table?.schema, table?.table, columns.join('\u0000'), nullsEqual, run],
    { enabled: run > 0 && table !== null && columns.length > 0 },
  );
  const result = request.data?.data ?? null;
  if (!table) return <p className="dba-dt-hint">Choose a table, then the columns that should be unique.</p>;
  return (
    <div className="dba-dt-finder">
      <ColumnChooser schema={schema} table={table} value={columns} onChange={setColumns} legend="Columns that should be unique together (up to 8)" groupableOnly />
      <div className="dba-dt-controls">
        <label className="dba-dt-check">
          <input type="checkbox" checked={nullsEqual} onChange={(e) => setNullsEqual(e.target.checked)} />
          Treat empty (NULL) values as equal
        </label>
        <button type="button" className="dba-dt-button" disabled={columns.length === 0 || columns.length > 8}
          onClick={() => setRun((r) => r + 1)}>Find duplicates</button>
      </div>
      <DbaRequestStatus loading={request.loading} error={request.error} onRetry={request.reload} />
      {request.data?.unavailable && <DbaUnavailableCard reason={request.data.unavailable} title="Duplicates" />}
      {result && (
        <>
          <p role="status" className="dba-dt-count">
            {result.totalGroups === 0 ? 'No duplicates.' : `${plural(result.totalGroups, 'duplicated value')} across ${plural(result.totalRows, 'row')}.`}
          </p>
          {result.groups.length > 0 && (
            <table className="dba-dt-table">
              <thead>
                <tr>
                  {result.columns.map((c) => <th key={c} scope="col">{c}</th>)}
                  <th scope="col">Rows</th>
                  <th scope="col">Sample keys ({result.keyColumns.join(', ')})</th>
                </tr>
              </thead>
              <tbody>
                {result.groups.map((g) => (
                  <tr key={g.values.map(dbaValueString).join('\u0000')}>
                    {g.values.map((v, i) => <td key={result.columns[i]}><DbaValueText value={v} /></td>)}
                    <td>{g.count}</td>
                    <td>{g.sampleKeys.join('; ')}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          {result.truncated && <p className="dba-dt-muted">Showing the {result.groups.length} largest groups.</p>}
        </>
      )}
    </div>
  );
}

/** "Orphans in 1 of 3 links.", "Orphans in 0 of 1 link.": no verb to agree with a count. */
export function orphanLinksText(withOrphans: number, checked: number): string {
  return `Orphans in ${withOrphans.toLocaleString()} of ${plural(checked, 'link')}.`;
}

export function statLine(c: DbaColumnProfile): string {
  const parts: string[] = [];
  if (c.min !== null || c.max !== null) parts.push(`${dbaValueString(c.min)} … ${dbaValueString(c.max)}`);
  if (c.mean !== null) parts.push(`mean ${c.mean.toPrecision(4)}`);
  if (c.p50 !== null) parts.push(`median ${c.p50}`);
  if (c.outliers) parts.push(plural(c.outliers, 'outlier'));
  if (c.maxLength !== null) parts.push(`length ${c.minLength ?? 0}–${c.maxLength}`);
  if (c.blanks) parts.push(`${c.blanks.toLocaleString()} blank`);
  if (c.futureCount) parts.push(`${c.futureCount.toLocaleString()} in the future`);
  // The count is of placeholder dates: 1970-01-01 and anything earlier (0001-01-01, 1900-01-01).
  if (c.epochZeroCount) parts.push(`${c.epochZeroCount.toLocaleString()} on or before 1970-01-01`);
  return parts.join('; ');
}

/**
 * The null map: one strip of the shared heatmap, a cell per column shaded by its share of
 * NULLs (0 to 100 %), each cell read as "<column>: <n> NULL (<share>)".
 */
export function NullMap({ columns }: { columns: readonly DbaColumnProfile[] }) {
  return (
    <Heatmap
      title="Empty values per column"
      rows={[{ key: 'null', label: 'Empty' }]}
      columns={columns.map((c) => ({ key: c.column, label: c.column }))}
      cells={columns.map((c) => {
        const share = c.rows > 0 ? c.nulls / c.rows : 0;
        return { row: 'null', column: c.column, value: share, label: `${c.column}: ${c.nulls} NULL (${(share * 100).toFixed(1)}%)` };
      })}
      domain={[0, 1]}
      lowLabel="No NULLs"
      highLabel="All NULL"
      formatValue={(v) => `${(v * 100).toFixed(1)}%`}
      hideRowHeaders
    />
  );
}

function ProfilePanel({ table }: { table: PickedTable | null }) {
  const [sample, setSample] = useState<'auto' | 'full'>('auto');
  const [run, setRun] = useState(0);
  const request = useDbaRequest(
    (signal) => dbaProfileColumns({ schema: table!.schema, table: table!.table, sample }, { signal }),
    [table?.schema, table?.table, sample, run],
    { enabled: run > 0 && table !== null },
  );
  const result = request.data?.data ?? null;
  if (!table) return <p className="dba-dt-hint">Choose a table to profile its columns.</p>;
  return (
    <div className="dba-dt-finder">
      <div className="dba-dt-controls">
        <label className="dba-dt-field">
          <span>Rows</span>
          <select className="dba-dt-input" value={sample} onChange={(e) => setSample(e.target.value as 'auto' | 'full')}>
            <option value="auto">Sample large tables</option>
            <option value="full">Every row</option>
          </select>
        </label>
        <button type="button" className="dba-dt-button" onClick={() => setRun((r) => r + 1)}>Profile {table.table}</button>
        {request.loading && <button type="button" className="dba-dt-button" onClick={request.cancel}>Cancel</button>}
      </div>
      <DbaRequestStatus loading={request.loading} error={request.error} onRetry={request.reload} />
      {request.data?.unavailable && <DbaUnavailableCard reason={request.data.unavailable} title="Profile" />}
      {result && (
        <>
          <p role="status" className="dba-dt-count">
            {plural(result.rows, 'row')}{result.sampled ? ` (figures from a sample: ${result.sampleNote ?? 'sampled'})` : ''}.
          </p>
          <NullMap columns={result.columns} />
          <table className="dba-dt-table">
            <thead>
              <tr>
                <th scope="col">Column</th><th scope="col">Type</th><th scope="col">NULL</th><th scope="col">Distinct</th>
                <th scope="col">Values</th><th scope="col">Distribution</th><th scope="col">Most common</th>
              </tr>
            </thead>
            <tbody>
              {result.columns.map((c) => (
                <tr key={c.column} data-column={c.column}>
                  <th scope="row">{c.column}</th>
                  <td>{c.dataType} <span className="dba-dt-badge">{c.family}</span></td>
                  <td>{c.nulls}{c.rows > 0 ? ` (${((c.nulls / c.rows) * 100).toFixed(1)}%)` : ''}</td>
                  <td>{c.distinct === null ? '–' : `${c.distinctApprox ? '≈' : ''}${c.distinct}`}</td>
                  <td>{c.note ? <span role="note">{c.note}</span> : statLine(c)}</td>
                  <td>
                    {c.histogram.length > 0 && (
                      <span className="dba-dt-spark" role="img"
                        aria-label={`Histogram of ${c.column}: ${c.histogram.join(', ')}`}>{sparkline(c.histogram)}</span>
                    )}
                  </td>
                  <td>{c.topValues.slice(0, 3).map((t, i) => (
                    <span key={i}>{i > 0 && ', '}<DbaValueText value={t.value} /> ({t.count})</span>
                  ))}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </>
      )}
    </div>
  );
}

/**
 * Data issues (spec G4): orphans (child rows whose key has no parent, across declared and
 * name-inferred links, worded like the grid's own FK marker), duplicates on chosen columns, and
 * a per-column profile. Every finder runs on request, never on mount: on a big table each is a
 * real scan.
 */
export function DataIssuesView({ focus }: { focus?: DbaTableFocus | null }) {
  const { schema } = useBuilderSchema();
  const [table, setTable] = useState<PickedTable | null>(focus ? { schema: focus.schema, table: focus.table } : null);
  const [finder, setFinder] = useState<Finder>('orphans');
  const baseId = useId();
  const tableKey = table ? `${table.schema}\u0000${table.table}` : '';
  useEffect(() => {
    if (focus) setTable({ schema: focus.schema, table: focus.table });
  }, [focus?.nonce]); // eslint-disable-line react-hooks/exhaustive-deps -- a request is its nonce

  return (
    <div className="dba-view dba-dt-view">
      <div className="dba-dt-controls">
        <TablePicker schema={schema} value={table} onChange={setTable} />
      </div>
      <p role="note" className="dba-dt-hint">
        Each finder reads the table when you run it. Orphans checks every table in the schema when no table is chosen.
      </p>
      <div role="group" aria-label="Finder" className="dba-dt-segmented">
        {FINDERS.map(([value, label]) => (
          <button key={value} type="button" aria-pressed={finder === value} data-active={finder === value}
            className="dba-dt-button" aria-controls={`${baseId}-finder`} onClick={() => setFinder(value)}>{label}</button>
        ))}
      </div>
      <div id={`${baseId}-finder`}>
        {finder === 'orphans' && <OrphansPanel schema={schema} table={table} />}
        {/* Keyed by table: a new table starts with no columns chosen and no result (never the last table's). */}
        {finder === 'duplicates' && <DuplicatesPanel key={tableKey} schema={schema} table={table} />}
        {finder === 'profile' && <ProfilePanel key={tableKey} table={table} />}
      </div>
    </div>
  );
}
