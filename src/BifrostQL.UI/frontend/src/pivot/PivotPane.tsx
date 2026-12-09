import { useEffect, useMemo, useState } from "react";
import { downloadTextFile, exportAllRows, filenameFor, mimeFor, type GraphQLFetcher, type SavedObject, type SavedObjectsClient } from "@standardbeagle/edit-db";
import { parseQueryDefinition, type SavedQueryDefinition } from "../designer/saved-query";
import { toFilter } from "../designer/designer-state";
import { resolveDesignerSource } from "../lib/visual-filter";
import { foreignKeyTitle, foreignLabelOf, PANE_SCHEMA_QUERY, paneColumnLabel, resolveForeignLabels, toPaneTables, type PaneTable } from "../lib/pane-schema";
import { buildPivotQuery, displayPivotColumn, NULL_PIVOT_LABEL, parsePivotPayload, type PivotAggregate, type PivotDefinition, type PivotPayload, type ResolvedSavedQueryPivotSource } from "./pivot-model";
import { openPivot, PIVOT_SAVED_OBJECT_TYPE, pivotStore, savePivot } from "./pivot-store";
import { formatCellForDisplay, formatMeasureForDisplay } from "@bifrostql/react";
import { usePaneReturn } from "../PaneDeck";
import { useDialogs } from "../lib/dialogs";
import { chooseSaveSlot } from "../lib/saved-names";
import { aggregateOpName } from "../lib/aggregate-label";

/** A pivot's measured column type: a sum over money reads as its cells do (`2,755.80`). */
type MeasureColumn = { dbType?: string | null; scale?: number | null };
type Table = PaneTable;
const empty = (table = ""): PivotDefinition => ({ kind: "bifrost.pivot", version: 1, source: { kind: "table", table }, rowKeys: [], pivotColumn: "", valueColumn: "", aggregate: "count" });

/** Resolve a saved visual query into the exact table/filter context accepted by
 * the server pivot field. Multi-table saved queries remain unsupported instead
 * of producing a deceptively different pivot. */
export function resolveSavedQueryPivotSource(saved: SavedQueryDefinition, tables: readonly Table[]): ResolvedSavedQueryPivotSource {
  if (saved.state.tables.length !== 1 || saved.state.joins.length !== 0) throw new Error("Pivoting a saved query requires one backing table and no joins.");
  const { table, filter, filterType } = resolveDesignerSource(saved.state.tables[0], saved.state.filter ?? toFilter(saved.state), tables);
  return { table, filter, filterType };
}

/**
 * The pivot's linked-row labels: every row key and the pivot column that is a
 * foreign key with a label, looked up by the keys the matrix holds. Labels
 * that cannot be read leave the keys showing.
 */
export async function labelPivotPayload(fetcher: GraphQLFetcher, payload: PivotPayload, table: Pick<PaneTable, "foreignLabels" | "columns"> | undefined): Promise<PivotPayload> {
  const columns = [...payload.rowKeys, payload.pivotColumn].filter(Boolean);
  if (!columns.some((column) => table?.foreignLabels[column]?.lookup)) return payload;
  const pivotType = table?.columns.find((column) => column.graphQlName === payload.pivotColumn)?.dbType ?? "";
  const labels = await resolveForeignLabels(fetcher, table, columns, (column) => column === payload.pivotColumn && !payload.rowKeys.includes(column)
    ? payload.columns.filter((value) => value !== NULL_PIVOT_LABEL && value !== "").map((value) => pivotHeaderKey(value, pivotType))
    : payload.rows.map((row) => row[column]));
  return { ...payload, labels };
}

const SMALL_INTEGER = /^(tinyint|smallint|mediumint|int|integer|int2|int4|serial|smallserial)$/i;
/**
 * A pivot column header back as the key it was: the server sends each header
 * as text, and an Int key column refuses "7" in a filter. BigInt and every
 * other type accept the text.
 */
function pivotHeaderKey(header: string, dbType: string): unknown {
  return SMALL_INTEGER.test(dbType.trim()) && /^-?\d+$/.test(header) ? Number(header) : header;
}

/** The text a pivot row-key cell shows: the linked row's label for a foreign key, else the formatted value. */
function rowKeyText(result: PivotPayload, key: string, value: unknown): string {
  return foreignLabelOf(result.labels, key, value) ?? formatCellForDisplay(value);
}

/** Export the displayed server matrix through edit-db's shared 3.3 serializer. */
export async function buildPivotCsv(result: PivotPayload, label: (column: string) => string = (column) => column): Promise<string> {
  const headers = [...result.rowKeys.map(label), ...result.columns.map((column) => displayPivotColumn(column, result.labels, result.pivotColumn))];
  const exported = await exportAllRows({
    headers, format: "csv",
    fetchPage: async (offset, limit) => ({
      total: result.rows.length,
      rows: result.rows.slice(offset, offset + limit).map((row) => [...result.rowKeys.map((key) => foreignLabelOf(result.labels, key, row[key]) ?? row[key]), ...result.columns.map((column) => row.cells[column])]),
    }),
  });
  return exported.content;
}

export function PivotPane({ fetcher, initialDefinition, store = pivotStore }: { fetcher: GraphQLFetcher; initialDefinition?: PivotDefinition | null; store?: SavedObjectsClient }) {
  const [definition, setDefinition] = useState<PivotDefinition>(() => initialDefinition ?? empty());
  const [tables, setTables] = useState<Table[]>([]);
  const [saved, setSaved] = useState<SavedObject[]>([]);
  const [name, setName] = useState("Untitled pivot");
  const [activePivot, setActivePivot] = useState<SavedObject | null>(null);
  const [result, setResult] = useState<PivotPayload | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Bumped by Refresh: the pivot re-runs over data changed elsewhere.
  const [reloadToken, setReloadToken] = useState(0);
  const [status, setStatus] = useState<string | null>(null);
  const { confirm, dialogs } = useDialogs();
  const savedQueries = useMemo(() => saved.flatMap((object) => {
    const parsed = parseQueryDefinition(object.definition);
    return object.type === PIVOT_SAVED_OBJECT_TYPE && parsed ? [{ object, definition: parsed }] : [];
  }), [saved]);
  const resolved = useMemo(() => {
    if (definition.source.kind !== "saved-query") return { definition, error: null as string | null };
    const query = savedQueries.find(({ object }) => object.id === definition.source.savedQueryRef);
    if (!query) return { definition: null, error: "Choose a saved query source." };
    try {
      const source = resolveSavedQueryPivotSource(query.definition, tables);
      return { definition: { ...definition, source: { ...definition.source, ...source } }, error: null as string | null };
    } catch (reason) { return { definition: null, error: reason instanceof Error ? reason.message : String(reason) }; }
  }, [definition, savedQueries, tables]);
  const active = resolved.definition;
  const selected = tables.find((table) => table.graphQlName === active?.source.table);
  const fields: Table["columns"] = selected?.columns ?? [];
  const ready = !!active && active.rowKeys.length > 0 && !!active.pivotColumn && !!active.valueColumn;

  useEffect(() => { void fetcher.query<{ _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY).then((data) => setTables(toPaneTables(data._dbSchema ?? []))).catch((reason) => setError(String(reason))); }, [fetcher]);
  const listSaved = () => { void store.list(PIVOT_SAVED_OBJECT_TYPE).then(setSaved).catch((reason) => setError(String(reason))); };
  useEffect(listSaved, [store]);
  // Kept mounted across pane switches: pick up queries the builder saved meanwhile.
  usePaneReturn(listSaved);
  useEffect(() => { if (initialDefinition) { setDefinition(initialDefinition); setActivePivot(null); } }, [initialDefinition]);
  useEffect(() => {
    if (!ready || !active) return;
    let live = true;
    const timer = window.setTimeout(() => {
      try {
        const { query, variables } = buildPivotQuery(active);
        setError(null);
        // Labelled before it is shown, so the matrix never flashes customer ids.
        void fetcher.query<Record<string, unknown>>(query, variables).then((data) => labelPivotPayload(fetcher, parsePivotPayload(data[`${active.source.table}Pivot`]), selected)).then((payload) => {
          if (live) setResult(payload);
        }).catch((reason) => { if (live) setError(reason instanceof Error ? reason.message : String(reason)); });
      } catch (reason) { if (live) setError(reason instanceof Error ? reason.message : String(reason)); }
    }, 250);
    return () => { live = false; window.clearTimeout(timer); };
  }, [fetcher, active, ready, reloadToken, selected]);

  const update = (patch: Partial<PivotDefinition>) => setDefinition((current) => ({ ...current, ...patch }));
  const chooseTable = (table: string) => update({ source: { kind: "table", table }, rowKeys: [], pivotColumn: "", valueColumn: "" });
  const addRow = (field: string) => { if (field && field !== definition.pivotColumn) update({ rowKeys: [...definition.rowKeys.filter((key) => key !== field), field] }); };
  const removeRow = (field: string) => update({ rowKeys: definition.rowKeys.filter((key) => key !== field) });
  // Re-saving a loaded pivot updates it (same id + version) instead of minting a duplicate.
  // A saved-query source picks no table in the Table select: its backing table
  // comes from resolving the saved query. Persist that table with the ref (the
  // filter stays the saved query's, resolved again on open) so the stored
  // definition validates and reopens.
  const persistable = (): PivotDefinition => {
    if (definition.source.kind !== "saved-query") return definition;
    if (!active) throw new Error(resolved.error ?? "Choose a saved query source.");
    return { ...definition, source: { kind: "saved-query", table: active.source.table, savedQueryRef: definition.source.savedQueryRef } };
  };
  const save = async () => { setStatus(null); try { const pivotName = name || "Untitled pivot"; const choice = await chooseSaveSlot({ objects: saved.filter((item) => openPivot(item) !== null), name: pivotName, active: activePivot, noun: "saved pivot", confirm }); if ("cancelled" in choice) return; if ("refused" in choice) { setError(choice.refused); return; } const object = await savePivot(store, { ...choice.slot, name: pivotName, definition: persistable() }); setActivePivot(object); setSaved((items) => [...items.filter((item) => item.id !== object.id), object]); setStatus(`Saved "${object.name}".`); } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); } };
  // Saved pivots had no delete (UI-035).
  const remove = async () => {
    if (!activePivot) return;
    if (!(await confirm({ title: "Delete pivot?", description: `Delete the saved pivot "${activePivot.name}"? This cannot be undone.`, confirmLabel: "Delete", destructive: true }))) return;
    try {
      await store.remove(PIVOT_SAVED_OBJECT_TYPE, activePivot.id);
      setSaved((items) => items.filter((item) => item.id !== activePivot.id));
      setStatus(`Deleted "${activePivot.name}".`);
      setActivePivot(null);
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
  };
  const load = (id: string) => { const object = saved.find((item) => item.id === id); const parsed = object && openPivot(object); if (parsed) { setDefinition(parsed); setName(object.name); setActivePivot(object); setStatus(null); } };
  const exportMatrix = async () => { if (!result) return; try { downloadTextFile(await buildPivotCsv(result, (column) => paneColumnLabel(selected, column)), filenameFor("pivot", "csv"), mimeFor("csv")); } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); } };
  const sourceKind = definition.source.kind;
  const visibleError = error ?? resolved.error;
  return <section className="bifrost-pivot-pane bifrost-controls" aria-label="Pivot panel">
    {dialogs}
    <header><h2>Pivot</h2><label>Table <select aria-label="Pivot table" value={active?.source.table ?? definition.source.table} onChange={(event) => chooseTable(event.target.value)}><option value="">Choose a table</option>{tables.map((table) => <option key={table.graphQlName} value={table.graphQlName}>{table.label}</option>)}</select></label>
      <label>Source <select aria-label="Pivot source kind" value={sourceKind} onChange={(event) => update({ source: { ...definition.source, kind: event.target.value as "table" | "saved-query" } })}><option value="table">Table</option><option value="saved-query">Saved query</option></select></label>
      {sourceKind === "saved-query" && <label>Saved query <select aria-label="Pivot saved query" value={definition.source.savedQueryRef ?? ""} onChange={(event) => update({ source: { ...definition.source, savedQueryRef: event.target.value } })}><option value="">Choose a saved query</option>{savedQueries.map(({ object }) => <option value={object.id} key={object.id}>{object.name}</option>)}</select></label>}
      <button type="button" aria-label="Refresh pivot data" title="Re-run the pivot over the current data" onClick={() => setReloadToken((token) => token + 1)}>Refresh</button></header>
    <p className="bifrost-pivot-field-list" role="group" aria-label="Pivot fields">Choose fields in Rows, Columns and Values below, or drag one of these onto them: {fields.map((field) => <button key={field.graphQlName} type="button" draggable onDragStart={(event) => event.dataTransfer.setData("text/plain", field.graphQlName)}>{field.label}</button>)}</p>
    <div className="bifrost-pivot-wells"><RowsWell fields={fields} values={definition.rowKeys} onAdd={addRow} onRemove={removeRow} /><FieldWell label="Columns" fields={fields} value={definition.pivotColumn} onChange={(pivotColumn) => update({ pivotColumn, rowKeys: definition.rowKeys.filter((key) => key !== pivotColumn) })} /><ValueWell fields={fields} value={definition.valueColumn} aggregate={definition.aggregate} onColumn={(valueColumn) => update({ valueColumn })} onAggregate={(aggregate) => update({ aggregate })} /></div>
    <div className="bifrost-pivot-save"><label>Pivot name <input aria-label="Pivot name" value={name} onChange={(event) => setName(event.target.value)} /></label><button type="button" onClick={() => void save()}>Save pivot</button>{activePivot && <button type="button" onClick={() => void remove()}>Delete pivot</button>}<label>Open saved pivot <select aria-label="Open saved pivot" value="" onChange={(event) => load(event.target.value)}><option value="">Open a saved pivot</option>{saved.filter((item) => openPivot(item) !== null).map((item) => <option key={item.id} value={item.id}>{item.name}</option>)}</select></label>{result && <button type="button" onClick={() => void exportMatrix()}>Export CSV</button>}</div>
    {status && <p role="status">{status}</p>}
    {/* Shown as the server words it: its too-many-columns message already says
        to add a filter or pick a lower-cardinality column, and appending the
        same advice printed it twice (UI-043). */}
    {visibleError && <p role="alert">{visibleError}</p>}
    {!visibleError && !ready && <p>Choose rows, a pivot column, and a value to preview a server pivot.</p>}
    {result && <PivotGrid result={result} label={(column) => paneColumnLabel(selected, column)} measure={definition.aggregate === "count" ? null : fields.find((field) => field.graphQlName === definition.valueColumn) ?? null} />}
  </section>;
}

function RowsWell({ fields, values, onAdd, onRemove }: { fields: Table["columns"]; values: string[]; onAdd: (field: string) => void; onRemove: (field: string) => void }) {
  return <fieldset aria-label="Pivot rows" onDragOver={(event) => event.preventDefault()} onDrop={(event) => { event.preventDefault(); onAdd(event.dataTransfer.getData("text/plain")); }}><legend>Rows</legend><select aria-label="Add pivot row" value="" onChange={(event) => onAdd(event.target.value)}><option value="">Add a column</option>{fields.filter((field) => !values.includes(field.graphQlName)).map((field) => <option key={field.graphQlName} value={field.graphQlName}>{field.label}</option>)}</select><ul>{values.map((field) => <li key={field}>{paneColumnLabel({ columns: [...fields] }, field)} <button type="button" aria-label={`Remove pivot row ${field}`} onClick={() => onRemove(field)}>Remove</button></li>)}</ul></fieldset>;
}

function FieldWell({ label, fields, value, onChange }: { label: string; fields: Table["columns"]; value: string; onChange: (field: string) => void }) {
  return <label onDragOver={(event) => event.preventDefault()} onDrop={(event) => { event.preventDefault(); onChange(event.dataTransfer.getData("text/plain")); }}><span>{label}</span><select aria-label={`Pivot ${label.toLowerCase()}`} value={value} onChange={(event) => onChange(event.target.value)}><option value="">Choose a column</option>{fields.map((field) => <option key={field.graphQlName} value={field.graphQlName}>{field.label}</option>)}</select></label>;
}

function ValueWell({ fields, value, aggregate, onColumn, onAggregate }: { fields: Table["columns"]; value: string; aggregate: PivotAggregate; onColumn: (value: string) => void; onAggregate: (value: PivotAggregate) => void }) {
  return <fieldset className="bifrost-field-group" onDragOver={(event) => event.preventDefault()} onDrop={(event) => { event.preventDefault(); onColumn(event.dataTransfer.getData("text/plain")); }}><legend>Values</legend><select aria-label="Pivot value column" value={value} onChange={(event) => onColumn(event.target.value)}><option value="">Choose a column</option>{fields.map((field) => <option key={field.graphQlName} value={field.graphQlName}>{field.label}</option>)}</select><select aria-label="Pivot aggregate" value={aggregate} onChange={(event) => onAggregate(event.target.value as PivotAggregate)}>{(["count", "sum", "avg", "min", "max"] as const).map((op) => <option key={op} value={op}>{aggregateOpName(op)}</option>)}</select></fieldset>;
}

export function PivotGrid({ result, measure = null, label = (column) => column }: { result: PivotPayload; measure?: MeasureColumn | null; label?: (column: string) => string }) {
  return <div className="bifrost-pivot-grid">{result.truncated && <p className="bifrost-pivot-truncated" role="status">Showing the first {result.rows.length} rows: the server's row limit was reached and more rows exist. Narrow the source filter to see the rest.</p>}<table><thead><tr><th colSpan={result.rowKeys.length}>Row keys</th><th colSpan={result.columns.length}>{label(result.pivotColumn)}</th></tr><tr>{result.rowKeys.map((key) => <th key={key}>{label(key)}</th>)}{result.columns.map((column) => <th key={column} title={foreignKeyTitle(result.labels, result.pivotColumn, column)}>{displayPivotColumn(column, result.labels, result.pivotColumn)}</th>)}</tr></thead><tbody>{result.rows.map((row, index) => <tr key={index}>{result.rowKeys.map((key) => <td key={key} title={foreignKeyTitle(result.labels, key, row[key])}>{rowKeyText(result, key, row[key])}</td>)}{result.columns.map((column) => <td key={column}>{row.cells[column] == null ? "" : formatMeasureForDisplay(row.cells[column], measure) ?? String(row.cells[column])}</td>)}</tr>)}</tbody></table></div>;
}
