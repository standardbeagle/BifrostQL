import { useEffect, useMemo, useState, type ReactElement } from "react";
import { exportAllRows, filenameFor, mimeFor, type GraphQLFetcher, type SavedObject, type SavedObjectsClient } from "@standardbeagle/edit-db";
import { saveTextFile } from "../lib/save-file";
import type { ChartDrillFilter } from "../charts/chart-model";
import { buildPivotTotalsQuery, cellColors, dataBar, keyOf, matrixScale, NEGATIVE_BAR, parsePivotTotals, totalsMayBeCut, type MatrixFormat, type PivotTotals } from "./matrix-format";
import { ceilingNote } from "../lib/row-ceiling";
import { parseQueryDefinition, type SavedQueryDefinition } from "../designer/saved-query";
import { toFilter } from "../designer/designer-state";
import { resolveDesignerSource } from "../lib/visual-filter";
import { foreignKeyTitle, foreignLabelOf, isNumericColumn, PANE_SCHEMA_QUERY, paneColumnLabel, resolveForeignLabels, toPaneTables, type PaneTable } from "../lib/pane-schema";
import { buildPivotQuery, displayPivotColumn, parsePivotPayload, pivotColumnKey, type PivotAggregate, type PivotDefinition, type PivotPayload, type ResolvedSavedQueryPivotSource } from "./pivot-model";
import { openPivot, PIVOT_SAVED_OBJECT_TYPE, pivotStore, savePivot } from "./pivot-store";
import { formatCellForDisplay, formatMeasureForDisplay } from "@bifrostql/react";
import { usePaneReturn } from "../PaneDeck";
import { useDialogs } from "../lib/dialogs";
import { useDraftGuard } from "../lib/draft-guard";
import { useDesignStatus } from "../lib/design-status";
import { DefinitionFilters } from "../dashboards/DefinitionFilters";
import { chooseSaveSlot } from "../lib/saved-names";
import { aggregateOpName } from "../lib/aggregate-label";
import { groupKeyFilter, groupKeyId, groupKeyLabel, groupKeyOf, groupKeySpoken } from "../lib/group-key";
import "./pivot.css";

/** A pivot's measured column type: a sum over money reads as its cells do (`2,755.80`). */
type MeasureColumn = { dbType?: string | null; scale?: number | null };

const MONEY = /^(small)?money\b/i;
/**
 * How the matrix formats its cells for `aggregate` over `field`. A count is a
 * plain number. A sum, min or max reads as the column's cells do. An average of
 * money is money at two places: SQL Server averages `money` to its four stored
 * places, and the cell read `1,234.5667` beside a grid of `1,234.57` amounts.
 */
export function pivotMeasureFormat(aggregate: PivotAggregate, field: MeasureColumn | null | undefined): MeasureColumn | null {
  if (aggregate === "count" || !field) return null;
  if (aggregate === "avg" && MONEY.test((field.dbType ?? "").trim())) return { dbType: "decimal", scale: 2 };
  return field;
}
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
    ? payload.columns.filter((value) => pivotColumnKey(payload, value) !== null && value !== "").map((value) => pivotHeaderKey(value, pivotType))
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

/**
 * The text a pivot row-key cell shows: the linked row's label for a foreign
 * key, else lib/group-key's label over the formatted value. NULL and "" both
 * formatted to "", two nameless rows (A-09); they read "(null)" and "(empty)",
 * and a text that reads like either is quoted.
 */
function rowKeyText(result: PivotPayload, key: string, value: unknown): string {
  return foreignLabelOf(result.labels, key, value) ?? groupKeyLabel(value, formatCellForDisplay);
}

/** A pivot row key in an accessible name: as {@link rowKeyText}, but NULL and "" said in words. */
function rowKeySpoken(result: PivotPayload, key: string, value: unknown): string {
  return foreignLabelOf(result.labels, key, value) ?? groupKeySpoken(value, formatCellForDisplay);
}

/** Export the displayed server matrix through edit-db's shared 3.3 serializer. */
export async function buildPivotCsv(result: PivotPayload, label: (column: string) => string = (column) => column, totals?: PivotTotals | null): Promise<string> {
  const headers = [...result.rowKeys.map(label), ...result.columns.map((column) => displayPivotColumn(result, column)), ...(totals ? ["Total"] : [])];
  // With totals, the server's grand totals close the file: a Total column per row and a Total row.
  const rows = result.rows.map((row) => [...result.rowKeys.map((key) => foreignLabelOf(result.labels, key, row[key]) ?? row[key]), ...result.columns.map((column) => row.cells[column]), ...(totals ? [totals.rows.get(keyOf(row, result.rowKeys)) ?? null] : [])]);
  if (totals) rows.push([...result.rowKeys.map((_, index) => index === 0 ? "Total" : ""), ...result.columns.map((column) => totals.columns.get(groupKeyId(pivotColumnKey(result, column))) ?? null), totals.grand]);
  const exported = await exportAllRows({
    headers, format: "csv", csv: { bom: true },
    fetchPage: async (offset, limit) => ({ total: rows.length, rows: rows.slice(offset, offset + limit) }),
  });
  return exported.content;
}

/**
 * The grid filters one matrix cell stands for: each row key and the pivot
 * column, by value (never by label). SQL NULL is `_null`; the empty string and
 * a text "(null)" are `_eq` that text.
 */
export function pivotCellFilters(result: PivotPayload, row: Record<string, unknown>, column: string): ChartDrillFilter[] {
  return [...result.rowKeys.map((key) => groupKeyFilter(key, groupKeyOf(row[key]))), groupKeyFilter(result.pivotColumn, pivotColumnKey(result, column))];
}

export function PivotPane({ fetcher, initialDefinition, initialName, onInitialDefinitionConsumed, store = pivotStore, onDrill }: { fetcher: GraphQLFetcher; initialDefinition?: PivotDefinition | null; /** The name an opened definition comes with (an Assistant card's title). */ initialName?: string | null; /** Called once an opened definition is on screen, so the host can clear it. */ onInitialDefinitionConsumed?: () => void; store?: SavedObjectsClient; onDrill?: (table: string, filters: ChartDrillFilter[]) => void }) {
  const [definition, setDefinition] = useState<PivotDefinition>(() => initialDefinition ?? empty());
  const [tables, setTables] = useState<Table[]>([]);
  const [saved, setSaved] = useState<SavedObject[]>([]);
  const [name, setName] = useState(() => initialDefinition && initialName ? initialName : "Untitled pivot");
  const [activePivot, setActivePivot] = useState<SavedObject | null>(null);
  const [result, setResult] = useState<PivotPayload | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Bumped by Refresh: the pivot re-runs over data changed elsewhere.
  const [reloadToken, setReloadToken] = useState(0);
  // Formatting and totals change how the matrix is drawn, not the pivot query, so they live apart from it.
  const [format, setFormat] = useState<MatrixFormat>(initialDefinition?.format ?? "none");
  const [showTotals, setShowTotals] = useState(initialDefinition?.totals !== false);
  const [status, setStatus] = useDesignStatus<string>({ definition, format, showTotals, name });
  // The definition the shown matrix was queried with, so its totals ask the same question.
  const [queried, setQueried] = useState<PivotDefinition | null>(null);
  const [totals, setTotals] = useState<PivotTotals | null>(null);
  const [totalsError, setTotalsError] = useState<string | null>(null);
  const { confirm, dialogs } = useDialogs();
  // Open saved pivot and a pivot handed in by another pane replace the one being built: they ask first when it is unsaved (A-20's sibling).
  const [initialDesign] = useState(() => ({ definition, format, showTotals, name }));
  const draft = useDraftGuard({ definition, format, showTotals, name }, initialDesign, "pivot design", confirm, "The pivot");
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

  useEffect(() => { void fetcher.query<{ _maxQueryRows?: number; _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY).then((data) => setTables(toPaneTables(data._dbSchema ?? [], data._maxQueryRows))).catch((reason) => setError(String(reason))); }, [fetcher]);
  const listSaved = () => { void store.list(PIVOT_SAVED_OBJECT_TYPE).then(setSaved).catch((reason) => setError(String(reason))); };
  useEffect(listSaved, [store]);
  // Puts a pivot on screen as the design on record: an opened saved pivot, or one handed in.
  function show(next: PivotDefinition, nextName: string, object: SavedObject | null) {
    const nextFormat: MatrixFormat = next.format ?? "none";
    const nextTotals = next.totals !== false;
    setDefinition(next); setFormat(nextFormat); setShowTotals(nextTotals); setName(nextName); setActivePivot(object); setStatus(null);
    draft.settle({ definition: next, format: nextFormat, showTotals: nextTotals, name: nextName });
  }
  // The pane stays mounted across switches: a definition handed in later (Assistant "Open in Pivot") replaces the one on screen.
  useEffect(() => {
    if (!initialDefinition) return;
    const next = initialDefinition;
    const nextName = initialName || "Untitled pivot";
    onInitialDefinitionConsumed?.();
    void draft.replaceDraft(() => show(next, nextName, null), { action: `open "${nextName}"`, confirmLabel: "Discard and open" });
  }, [initialDefinition]);
  // Kept mounted across pane switches: pick up queries the builder saved meanwhile.
  usePaneReturn(listSaved);
  useEffect(() => {
    if (!ready || !active) return;
    let live = true;
    const timer = window.setTimeout(() => {
      try {
        const { query, variables } = buildPivotQuery(active);
        setError(null);
        // Labelled before it is shown, so the matrix never flashes customer ids.
        void fetcher.query<Record<string, unknown>>(query, variables).then((data) => labelPivotPayload(fetcher, parsePivotPayload(data[`${active.source.table}Pivot`]), selected)).then((payload) => {
          if (live) { setResult(payload); setQueried(active); }
        }).catch((reason) => { if (live) setError(reason instanceof Error ? reason.message : String(reason)); });
      } catch (reason) { if (live) setError(reason instanceof Error ? reason.message : String(reason)); }
    }, 250);
    return () => { live = false; window.clearTimeout(timer); };
  }, [fetcher, active, ready, reloadToken, selected]);

  useEffect(() => {
    setTotals(null); setTotalsError(null);
    if (!showTotals || !result || !queried) return;
    // The totals are `<table>Aggregate` measures, which take numbers only: a min or max of text has none.
    const valueField = selected?.columns.find((column) => column.graphQlName === queried.valueColumn);
    if (queried.aggregate !== "count" && valueField?.paramType && !isNumericColumn(valueField)) { setTotalsError(`${valueField.label} is not a number, and totals add numbers.`); setTotals(null); return; }
    let live = true;
    try {
      const groups = queried.rowKeys.length > 1 ? new Set(result.rows.map((row) => keyOf(row, queried.rowKeys.slice(0, 1)))).size : 0;
      const shown = { rows: result.rows.length, columns: result.columns.length, groups };
      const { query, variables } = buildPivotTotalsQuery(queried, shown);
      const ceiling = selected?.maxQueryRows;
      void fetcher.query<Record<string, unknown>>(query, variables).then((data) => { if (live) setTotals({ ...parsePivotTotals(data, queried), ...(totalsMayBeCut(data, shown, ceiling) ? { incomplete: `Some totals may be missing: ${ceilingNote(ceiling!)}.` } : {}) }); })
        .catch((reason) => { if (live) setTotalsError(reason instanceof Error ? reason.message : String(reason)); });
    } catch (reason) { setTotalsError(reason instanceof Error ? reason.message : String(reason)); }
    return () => { live = false; };
  }, [fetcher, result, queried, showTotals, selected]);

  const update = (patch: Partial<PivotDefinition>) => setDefinition((current) => ({ ...current, ...patch }));
  const chooseTable = (table: string) => update({ source: { kind: "table", table }, rowKeys: [], pivotColumn: "", valueColumn: "" });
  const addRow = (field: string) => {
    if (!field) return;
    // The list leaves the Columns field out; a dropped one is refused out loud.
    if (field === definition.pivotColumn) setStatus(`${paneColumnLabel(selected, field)} is the Columns field, so it can't also be a row.`);
    else update({ rowKeys: [...definition.rowKeys.filter((key) => key !== field), field] });
  };
  const removeRow = (field: string) => update({ rowKeys: definition.rowKeys.filter((key) => key !== field) });
  // Re-saving a loaded pivot updates it (same id + version) instead of minting a duplicate.
  // A saved-query source picks no table in the Table select: its backing table
  // comes from resolving the saved query. Persist that table with the ref (the
  // filter stays the saved query's, resolved again on open) so the stored
  // definition validates and reopens.
  const persistable = (): PivotDefinition => {
    const shown = { ...definition, format: format === "none" ? undefined : format, totals: showTotals ? undefined : false };
    if (shown.format === undefined) delete shown.format;
    if (shown.totals === undefined) delete shown.totals;
    if (definition.source.kind !== "saved-query") return shown;
    if (!active) throw new Error(resolved.error ?? "Choose a saved query source.");
    return { ...shown, source: { kind: "saved-query", table: active.source.table, savedQueryRef: definition.source.savedQueryRef } };
  };
  const save = async () => { setStatus(null); try { const pivotName = name || "Untitled pivot"; const choice = await chooseSaveSlot({ objects: saved.filter((item) => openPivot(item) !== null), name: pivotName, active: activePivot, noun: "saved pivot", confirm }); if ("cancelled" in choice) return; if ("refused" in choice) { setError(choice.refused); return; } const object = await savePivot(store, { ...choice.slot, name: pivotName, definition: persistable() }); setActivePivot(object); setName(pivotName); draft.settle({ definition, format, showTotals, name: pivotName }); setSaved((items) => [...items.filter((item) => item.id !== object.id), object]); setStatus(`Saved "${object.name}".`); } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); } };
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
  const load = (id: string) => { const object = saved.find((item) => item.id === id); const parsed = object && openPivot(object); if (object && parsed) void draft.replaceDraft(() => show(parsed, object.name, object), { action: `open "${object.name}"`, confirmLabel: "Discard and open" }); };
  const exportMatrix = async () => { if (!result) return; try { await saveTextFile(filenameFor(name || "pivot", "csv"), await buildPivotCsv(result, (column) => paneColumnLabel(selected, column), showTotals ? totals : null), mimeFor("csv")); } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); } };
  const drillTable = queried?.source.table;
  const drill = onDrill && drillTable ? (filters: ChartDrillFilter[]) => onDrill(drillTable, filters) : undefined;
  const sourceKind = definition.source.kind;
  const visibleError = error ?? resolved.error;
  return <section className="bifrost-pivot-pane bifrost-controls" aria-label="Pivot panel">
    {dialogs}
    <header><h2>Pivot</h2><label>Table <select aria-label="Pivot table" value={active?.source.table ?? definition.source.table} onChange={(event) => chooseTable(event.target.value)}><option value="">Choose a table</option>{tables.map((table) => <option key={table.graphQlName} value={table.graphQlName}>{table.label}</option>)}</select></label>
      <label>Source <select aria-label="Pivot source kind" value={sourceKind} onChange={(event) => update({ source: { ...definition.source, kind: event.target.value as "table" | "saved-query" } })}><option value="table">Table</option><option value="saved-query">Saved query</option></select></label>
      {sourceKind === "saved-query" && <label>Saved query <select aria-label="Pivot saved query" value={definition.source.savedQueryRef ?? ""} onChange={(event) => update({ source: { ...definition.source, savedQueryRef: event.target.value } })}><option value="">Choose a saved query</option>{savedQueries.map(({ object }) => <option value={object.id} key={object.id}>{object.name}</option>)}</select></label>}
      <button type="button" aria-label="Refresh pivot data" title="Re-run the pivot over the current data" onClick={() => setReloadToken((token) => token + 1)}>Refresh</button></header>
    <p className="bifrost-pivot-field-list" role="group" aria-label="Pivot fields">Choose fields in Rows, Columns and Values below, or drag one of these onto them: {fields.map((field) => <button key={field.graphQlName} type="button" draggable onDragStart={(event) => event.dataTransfer.setData("text/plain", field.graphQlName)}>{field.label}</button>)}</p>
    <div className="bifrost-pivot-wells"><RowsWell fields={fields} columnsField={definition.pivotColumn} values={definition.rowKeys} onAdd={addRow} onRemove={removeRow} /><FieldWell label="Columns" fields={fields} value={definition.pivotColumn} onChange={(pivotColumn) => update({ pivotColumn, rowKeys: definition.rowKeys.filter((key) => key !== pivotColumn) })} /><ValueWell fields={fields} value={definition.valueColumn} aggregate={definition.aggregate} onColumn={(valueColumn) => update({ valueColumn })} onAggregate={(aggregate) => update(pivotValueAllowed(aggregate, fields.find((field) => field.graphQlName === definition.valueColumn)) ? { aggregate } : { aggregate, valueColumn: "" })} /></div>
    <div className="bifrost-pivot-save"><label>Pivot name <input aria-label="Pivot name" value={name} onChange={(event) => setName(event.target.value)} /></label><button type="button" onClick={() => void save()}>Save pivot</button>{activePivot && <button type="button" onClick={() => void remove()}>Delete pivot</button>}<label>Open saved pivot <select aria-label="Open saved pivot" value="" onChange={(event) => load(event.target.value)}><option value="">Open a saved pivot</option>{saved.filter((item) => openPivot(item) !== null).map((item) => <option key={item.id} value={item.id}>{item.name}</option>)}</select></label>{result && <button type="button" onClick={() => void exportMatrix()}>Export CSV</button>}</div>
    <div className="bifrost-pivot-format"><label>Cell formatting <select aria-label="Pivot cell formatting" value={format} onChange={(event) => setFormat(event.target.value as MatrixFormat)}><option value="none">None</option><option value="scale">Colour scale</option><option value="bars">Data bars</option></select></label><label className="bifrost-pivot-format__check"><input type="checkbox" checked={showTotals} onChange={(event) => setShowTotals(event.target.checked)} /> Show totals</label></div>
    {/* A table source's own filter (an Assistant card's); a saved query's is the query's. */}
    {definition.source.kind === "table" && <DefinitionFilters label="Pivot filters" filter={definition.source.filter} table={selected} onChange={(filter) => update({ source: { kind: "table", table: definition.source.table, ...(filter ? { filter, filterType: definition.source.filterType } : {}) } })} />}
    {status && <p role="status">{status}</p>}
    {/* Shown as the server words it: its too-many-columns message already says
        to add a filter or pick a lower-cardinality column, and appending the
        same advice printed it twice (UI-043). */}
    {visibleError && <p role="alert">{visibleError}</p>}
    {!visibleError && !ready && <p>Choose rows, a pivot column, and a value to preview a server pivot.</p>}
    {showTotals && totalsError && <p role="status" className="bifrost-pane-hint">Totals could not be computed: {totalsError}</p>}
    {showTotals && totals?.incomplete && <p role="status" className="bifrost-pane-hint">{totals.incomplete}</p>}
    {result && <PivotGrid result={result} label={(column) => paneColumnLabel(selected, column)} measure={pivotMeasureFormat(definition.aggregate, fields.find((field) => field.graphQlName === definition.valueColumn))} format={format} totals={showTotals ? totals : null} onDrill={drill} />}
  </section>;
}

function RowsWell({ fields, columnsField, values, onAdd, onRemove }: { fields: Table["columns"]; columnsField: string; values: string[]; onAdd: (field: string) => void; onRemove: (field: string) => void }) {
  return <fieldset aria-label="Pivot rows" onDragOver={(event) => event.preventDefault()} onDrop={(event) => { event.preventDefault(); onAdd(event.dataTransfer.getData("text/plain")); }}><legend>Rows</legend><select aria-label="Add pivot row" value="" onChange={(event) => onAdd(event.target.value)}><option value="">Add a column</option>{fields.filter((field) => field.graphQlName !== columnsField && !values.includes(field.graphQlName)).map((field) => <option key={field.graphQlName} value={field.graphQlName}>{field.label}</option>)}</select><ul>{values.map((field) => <li key={field}>{paneColumnLabel({ columns: [...fields] }, field)} <button type="button" aria-label={`Remove pivot row ${field}`} onClick={() => onRemove(field)}>Remove</button></li>)}</ul></fieldset>;
}

function FieldWell({ label, fields, value, onChange }: { label: string; fields: Table["columns"]; value: string; onChange: (field: string) => void }) {
  return <label onDragOver={(event) => event.preventDefault()} onDrop={(event) => { event.preventDefault(); onChange(event.dataTransfer.getData("text/plain")); }}><span>{label}</span><select aria-label={`Pivot ${label.toLowerCase()}`} value={value} onChange={(event) => onChange(event.target.value)}><option value="">Choose a column</option>{fields.map((field) => <option key={field.graphQlName} value={field.graphQlName}>{field.label}</option>)}</select></label>;
}

/**
 * Whether a pivot can apply `aggregate` to `field`: a sum or an average needs a
 * number (the server refuses text and dates); count, min and max take any
 * column. A column whose type the schema did not say is offered.
 */
export function pivotValueAllowed(aggregate: PivotAggregate, field: Pick<Table["columns"][number], "paramType"> | undefined): boolean {
  return (aggregate !== "sum" && aggregate !== "avg") || !field?.paramType || isNumericColumn(field);
}

function ValueWell({ fields, value, aggregate, onColumn, onAggregate }: { fields: Table["columns"]; value: string; aggregate: PivotAggregate; onColumn: (value: string) => void; onAggregate: (value: PivotAggregate) => void }) {
  const offered = fields.filter((field) => pivotValueAllowed(aggregate, field));
  // A dropped field is checked as a picked one is.
  const choose = (name: string) => { if (pivotValueAllowed(aggregate, fields.find((field) => field.graphQlName === name))) onColumn(name); };
  return <fieldset className="bifrost-field-group" onDragOver={(event) => event.preventDefault()} onDrop={(event) => { event.preventDefault(); choose(event.dataTransfer.getData("text/plain")); }}><legend>Values</legend><select aria-label="Pivot value column" value={value} onChange={(event) => choose(event.target.value)}><option value="">{offered.length ? "Choose a column" : "No numeric column"}</option>{offered.map((field) => <option key={field.graphQlName} value={field.graphQlName}>{field.label}</option>)}</select><select aria-label="Pivot aggregate" value={aggregate} onChange={(event) => onAggregate(event.target.value as PivotAggregate)}>{(["count", "sum", "avg", "min", "max"] as const).map((op) => <option key={op} value={op}>{aggregateOpName(op)}</option>)}</select></fieldset>;
}

/**
 * The matrix. With totals: a Total column (each row's server total), a Total
 * row (each column's and the grand total) and, with two or more row keys, a
 * subtotal row after each first-level group. With formatting: a colour scale
 * or data bars over the body cells. With `onDrill`, each body cell is a
 * button that opens the grid on the rows it counts.
 */
export function PivotGrid({ result, measure = null, label = (column) => column, format = "none", totals = null, onDrill }: { result: PivotPayload; measure?: MeasureColumn | null; label?: (column: string) => string; format?: MatrixFormat; totals?: PivotTotals | null; onDrill?: (filters: ChartDrillFilter[]) => void }) {
  const scale = format === "none" ? null : matrixScale(result);
  const show = (value: unknown) => value == null ? "" : formatMeasureForDisplay(value, measure) ?? String(value);
  const columnName = (column: string) => displayPivotColumn(result, column);
  const columnSpoken = (column: string) => { const key = pivotColumnKey(result, column); const name = columnName(column); return name === groupKeyLabel(key) ? groupKeySpoken(key) : name; };
  const columnTotal = (column: string) => totals?.columns.get(groupKeyId(pivotColumnKey(result, column)));
  const rowName = (row: Record<string, unknown>) => result.rowKeys.map((key) => rowKeySpoken(result, key, row[key])).join(", ");
  const bodyCell = (row: Record<string, unknown> & { cells: Record<string, unknown> }, column: string) => {
    const value = row.cells[column];
    const colors = format === "scale" ? cellColors(value, scale) : null;
    const bar = format === "bars" ? dataBar(value, scale) : null;
    const text = show(value);
    const content = <>{text}{bar && <span className="bifrost-pivot-bar" aria-hidden="true" style={{ width: `${bar.width}%`, background: bar.negative ? NEGATIVE_BAR : "var(--chart-seq-3)" }} />}</>;
    return <td key={column} className={`bifrost-pivot-cell${bar ? " bifrost-pivot-cell--bar" : ""}`} style={colors ? { background: colors.background, color: colors.color } : undefined}>
      {onDrill && text !== "" ? <button type="button" className="bifrost-pivot-cell__drill" style={colors ? { color: colors.color } : undefined} aria-label={`Show rows for ${rowName(row)}, ${columnSpoken(column)}: ${text}`} onClick={() => onDrill(pivotCellFilters(result, row, column))}>{content}</button> : content}
    </td>;
  };
  const firstKey = result.rowKeys[0];
  const groupOf = (row: Record<string, unknown>) => groupKeyId(row[firstKey]);
  const subtotals = totals?.groups && result.rowKeys.length > 1;
  const body: ReactElement[] = [];
  result.rows.forEach((row, index) => {
    body.push(<tr key={index}>{result.rowKeys.map((key) => <td key={key} title={foreignKeyTitle(result.labels, key, row[key])}>{rowKeyText(result, key, row[key])}</td>)}{result.columns.map((column) => bodyCell(row, column))}{totals && <td className="bifrost-pivot-total">{show(totals.rows.get(keyOf(row, result.rowKeys)))}</td>}</tr>);
    const next = result.rows[index + 1];
    if (subtotals && (!next || groupOf(next) !== groupOf(row))) {
      const group = totals.groups!.get(groupOf(row));
      body.push(<tr key={`subtotal-${index}`} className="bifrost-pivot-subtotal"><th scope="row" colSpan={result.rowKeys.length}>{rowKeyText(result, firstKey, row[firstKey])} subtotal</th>{result.columns.map((column) => <td key={column} className="bifrost-pivot-total">{show(group?.cells.get(groupKeyId(pivotColumnKey(result, column))))}</td>)}<td className="bifrost-pivot-total">{show(group?.total)}</td></tr>);
    }
  });
  return <div className="bifrost-pivot-grid">{result.truncated && <p className="bifrost-pivot-truncated" role="status">Showing the first {result.rows.length} rows: the server's row limit was reached and more rows exist. Narrow the source filter to see the rest.{totals ? " The totals cover every row, shown or not." : ""}</p>}<table><thead><tr><th colSpan={result.rowKeys.length}>Row keys</th><th colSpan={result.columns.length}>{label(result.pivotColumn)}</th>{totals && <th rowSpan={2} scope="col" className="bifrost-pivot-colhead">Total</th>}</tr><tr>{result.rowKeys.map((key) => <th key={key}>{label(key)}</th>)}{result.columns.map((column) => <th key={column} className="bifrost-pivot-colhead" scope="col" title={foreignKeyTitle(result.labels, result.pivotColumn, column)}>{columnName(column)}</th>)}</tr></thead><tbody>{body}</tbody>
    {totals && <tfoot><tr className="bifrost-pivot-grand"><th scope="row" colSpan={result.rowKeys.length}>Total</th>{result.columns.map((column) => <td key={column} className="bifrost-pivot-total">{show(columnTotal(column))}</td>)}<td className="bifrost-pivot-total">{show(totals.grand)}</td></tr></tfoot>}
  </table></div>;
}
