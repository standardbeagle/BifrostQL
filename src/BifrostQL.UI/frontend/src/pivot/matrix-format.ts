import { cutAtCeiling } from "../lib/row-ceiling";
import { DIVERGING_COLORS, divergingColor, inkFor, sequentialColor } from "../charts/palette";
import { groupKeyId } from "../lib/group-key";
import { type PivotAggregate, type PivotDefinition, type PivotPayload } from "./pivot-model";

/**
 * The pivot matrix's formatting and totals.
 *
 * Formatting is a colour scale over the body cells (sequential from the
 * smallest to the largest value; diverging around 0 when the values straddle
 * it) or a data bar under each value. The number stays in every cell, so
 * colour is never the only carrier.
 *
 * Totals are never sums of the cells shown: an average of averages is not the
 * average, and a matrix cut at the row ceiling holds only some rows. Each
 * total is its own server aggregate over the pivot's filter, asked in one
 * document: per row, per column, per first-level row group (the subtotals)
 * and overall.
 */

export type MatrixFormat = "none" | "scale" | "bars";
export const MATRIX_FORMATS: readonly MatrixFormat[] = ["none", "scale", "bars"];

export interface MatrixScale { min: number; max: number; diverging: boolean }

/** The scale over the body cells' numbers; null when there are none. */
export function matrixScale(result: Pick<PivotPayload, "rows" | "columns">): MatrixScale | null {
  const values: number[] = [];
  for (const row of result.rows) for (const column of result.columns) {
    const value = row.cells[column];
    if (value != null && value !== "" && Number.isFinite(Number(value))) values.push(Number(value));
  }
  if (values.length === 0) return null;
  const min = Math.min(...values);
  const max = Math.max(...values);
  return { min, max, diverging: min < 0 && max > 0 };
}

/** A cell's fill and text colour on the scale, or nothing for an empty cell. */
export function cellColors(value: unknown, scale: MatrixScale | null): { background: string; color: string } | null {
  if (!scale || value == null || value === "" || !Number.isFinite(Number(value))) return null;
  const n = Number(value);
  const background = scale.diverging ? divergingColor(n, scale.min, scale.max) : sequentialColor(n, scale.min, scale.max);
  return { background, color: inkFor(background) };
}

/**
 * A data bar's length as a percentage of the cell: its share of the largest
 * magnitude on the scale. Negative values draw the same length in the
 * negative colour.
 */
export function dataBar(value: unknown, scale: MatrixScale | null): { width: number; negative: boolean } | null {
  if (!scale || value == null || value === "" || !Number.isFinite(Number(value))) return null;
  const n = Number(value);
  const reach = Math.max(Math.abs(scale.min), Math.abs(scale.max));
  if (!(reach > 0)) return { width: 0, negative: false };
  return { width: Math.round((Math.abs(n) / reach) * 100), negative: n < 0 };
}
export const NEGATIVE_BAR = DIVERGING_COLORS[DIVERGING_COLORS.length - 2];

const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
function assertName(value: unknown, kind: string): asserts value is string {
  if (typeof value !== "string" || !GRAPHQL_NAME.test(value)) throw new Error(`Invalid GraphQL ${kind}.`);
}

const SELECTION: Record<PivotAggregate, string> = { count: "_count", sum: "_sum", avg: "_avg", min: "_min", max: "_max" };
function measureSelection(aggregate: PivotAggregate, column: string): string {
  return aggregate === "count" ? "_count" : `${SELECTION[aggregate]} { ${column} }`;
}

/** The pivot's filter type: the source's own, else the table's schema-generated one. */
const filterTypeOf = (definition: PivotDefinition) => definition.source.filterType ?? `TableFilter${definition.source.table}Input`;

/**
 * The totals document for a pivot as shown. The pivot counts a column's
 * non-null values (COUNT(value)); `_count` counts rows, so a count's totals
 * add `value: { _null: false }` to the filter to count the same thing.
 * `shown` sizes each window to what the matrix shows: every window is
 * ordered by its group keys, as the pivot's rows are, so the shown rows and
 * first-level groups come first and are whole; the columns (at most the
 * pivot's column cap) all fit.
 */
export function buildPivotTotalsQuery(definition: PivotDefinition, shown: { rows: number; columns: number; groups: number }): { query: string; variables: Record<string, unknown> } {
  const { source, rowKeys, pivotColumn, valueColumn, aggregate } = definition;
  assertName(source.table, "pivot table");
  rowKeys.forEach((key) => assertName(key, "pivot row key"));
  assertName(pivotColumn, "pivot column");
  assertName(valueColumn, "pivot value column");
  const filterType = filterTypeOf(definition);
  assertName(filterType, "pivot filter type");
  if (source.filter && !source.filterType) throw new Error("Pivot filter is missing its schema-derived type.");
  const parts: Record<string, unknown>[] = [];
  if (source.filter) parts.push(source.filter);
  if (aggregate === "count") parts.push({ [valueColumn]: { _null: false } });
  const filter = parts.length === 0 ? undefined : parts.length === 1 ? parts[0] : { and: parts };
  const filterArg = filter ? ", filter: $filter" : "";
  const measure = measureSelection(aggregate, valueColumn);
  const table = `${source.table}Aggregate`;
  const fields = [
    `_rowTotals: ${table}(limit: ${Math.max(1, shown.rows)}${filterArg}, groupBy: [${rowKeys.join(", ")}]) { ${rowKeys.join(" ")} ${measure} }`,
    `_columnTotals: ${table}(limit: ${Math.max(1, shown.columns) + 1}${filterArg}, groupBy: [${pivotColumn}]) { ${pivotColumn} ${measure} }`,
    `_grandTotal: ${table}${filter ? "(filter: $filter)" : ""} { ${measure} }`,
  ];
  // Subtotals: one per value of the first row key, per column and overall.
  if (rowKeys.length > 1) {
    fields.push(`_groupCells: ${table}(limit: ${Math.max(1, shown.groups * shown.columns) + 1}${filterArg}, groupBy: [${rowKeys[0]}, ${pivotColumn}]) { ${rowKeys[0]} ${pivotColumn} ${measure} }`);
    fields.push(`_groupTotals: ${table}(limit: ${Math.max(1, shown.groups)}${filterArg}, groupBy: [${rowKeys[0]}]) { ${rowKeys[0]} ${measure} }`);
  }
  return { query: `query PivotTotals${filter ? `($filter: ${filterType})` : ""} { ${fields.join(" ")} }`, variables: filter ? { filter } : {} };
}

/**
 * Whether the server's row ceiling may have left totals out: a list shorter
 * than the matrix needs and as long as the ceiling, or the sparse per-group
 * cells cut there (buildPivotTotalsQuery's limits).
 */
export function totalsMayBeCut(data: Record<string, unknown>, shown: { rows: number; columns: number; groups: number }, ceiling: number | undefined): boolean {
  if (!ceiling) return false;
  const length = (alias: string) => (data[alias] as unknown[] | undefined)?.length ?? 0;
  const short = (alias: string, needed: number) => length(alias) < needed && length(alias) >= ceiling;
  return short("_rowTotals", shown.rows) || short("_columnTotals", shown.columns) || short("_groupTotals", shown.groups)
    || cutAtCeiling(length("_groupCells"), shown.groups * shown.columns + 1, ceiling);
}

export interface PivotTotals {
  /** Set when totals may be missing: the sentence that says so. */
  incomplete?: string;
  /** By row key (keyOf the row's key values). Every map here is keyed by lib/group-key's groupKeyId, so NULL, "" and "(null)" are three keys. */
  rows: Map<string, number | null>;
  /** By pivot column value (groupKeyId of pivotColumnKey(header)). */
  columns: Map<string, number | null>;
  grand: number | null;
  /** Subtotals by first-row-key value (groupKeyId): per column value, and the group's total. */
  groups?: Map<string, { cells: Map<string, number | null>; total: number | null }>;
}

const text = groupKeyId;
/**
 * A row's identity across the pivot and the totals: its row-key values by
 * lib/group-key's id. As text, a NULL key and the text "(null)" were one row.
 */
export const keyOf = (row: Record<string, unknown>, rowKeys: readonly string[]) => JSON.stringify(rowKeys.map((key) => text(row[key])));

function measureOf(row: Record<string, unknown>, aggregate: PivotAggregate, column: string): number | null {
  const raw = aggregate === "count" ? row._count : (row[SELECTION[aggregate]] as Record<string, unknown> | undefined)?.[column];
  return raw == null ? null : Number(raw);
}

/** The totals document's answer, keyed the way the matrix looks them up. */
export function parsePivotTotals(result: Record<string, unknown>, definition: PivotDefinition): PivotTotals {
  const { rowKeys, pivotColumn, valueColumn, aggregate } = definition;
  const list = (name: string) => (Array.isArray(result[name]) ? result[name] as Record<string, unknown>[] : []);
  const rows = new Map(list("_rowTotals").map((row) => [keyOf(row, rowKeys), measureOf(row, aggregate, valueColumn)]));
  const columns = new Map(list("_columnTotals").map((row) => [text(row[pivotColumn]), measureOf(row, aggregate, valueColumn)]));
  const grand = measureOf(list("_grandTotal")[0] ?? {}, aggregate, valueColumn);
  if (rowKeys.length < 2) return { rows, columns, grand };
  // Every window is ordered by its group keys, as the pivot's rows are, so
  // the groups the matrix shows come first and are whole.
  const cells = list("_groupCells");
  const groups = new Map<string, { cells: Map<string, number | null>; total: number | null }>();
  for (const row of list("_groupTotals")) groups.set(text(row[rowKeys[0]]), { cells: new Map(), total: measureOf(row, aggregate, valueColumn) });
  for (const row of cells) groups.get(text(row[rowKeys[0]]))?.cells.set(text(row[pivotColumn]), measureOf(row, aggregate, valueColumn));
  return { rows, columns, grand, groups };
}
