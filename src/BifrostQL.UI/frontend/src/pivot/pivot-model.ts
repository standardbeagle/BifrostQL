import type { ForeignLabelMaps } from "../lib/pane-schema";
import { groupKeyLabel, NULL_GROUP_LABEL, type GroupKey } from "../lib/group-key";

export type PivotAggregate = "count" | "sum" | "avg" | "min" | "max";

export interface PivotSource {
  kind: "table" | "saved-query";
  /** A schema-derived table GraphQL name. Saved queries retain their backing table. */
  table: string;
  savedQueryRef?: string;
  filter?: Record<string, unknown>;
  filterType?: string;
}

export interface PivotDefinition {
  kind: "bifrost.pivot";
  version: 1;
  source: PivotSource;
  rowKeys: string[];
  pivotColumn: string;
  valueColumn: string;
  aggregate: PivotAggregate;
  /** Cell formatting: a colour scale or data bars over the body cells. Absent is none. */
  format?: "scale" | "bars";
  /** Row, column, subtotal and grand totals, each a server aggregate. Absent is shown; false hides them. */
  totals?: boolean;
}

export interface PivotPayload {
  pivotColumn: string;
  rowKeys: string[];
  columns: string[];
  /**
   * The entry of `columns` that stands for SQL NULL (the server's `nullColumn`,
   * its label "_null_"), or null when no pivot value is NULL. Every other entry
   * is the value's own text, "" and "(null)" included. Read a header through
   * {@link pivotColumnKey}.
   */
  nullColumn?: string | null;
  rows: Array<Record<string, unknown> & { cells: Record<string, unknown> }>;
  /** True when the server stopped at its row ceiling and more rows exist. */
  truncated: boolean;
  /**
   * Linked-row labels for the row keys and the pivot column that are foreign
   * keys, by column, read after the pivot (pane-schema's resolveForeignLabels):
   * the matrix names a customer as the grid does, not by its id.
   */
  labels?: ForeignLabelMaps;
}

/** A resolved saved visual query that can be represented by the table-pivot API.
 * Pivot deliberately refuses joins: the server pivot surface accepts one table
 * plus its table filter, and silently dropping a join would change the result. */
export interface ResolvedSavedQueryPivotSource {
  table: string;
  filter?: Record<string, unknown>;
  filterType?: string;
}

/** What the NULL pivot row or column reads as: lib/group-key's one label. */
export const NULL_PIVOT_LABEL = NULL_GROUP_LABEL;
/** The label the server gives a NULL pivot value in `columns` and `cells` (PivotQueryConfig's default). */
export const SERVER_NULL_PIVOT_LABEL = "_null_";
const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
const aggregateValues: readonly PivotAggregate[] = ["count", "sum", "avg", "min", "max"];

function assertName(value: unknown, label: string): asserts value is string {
  if (typeof value !== "string" || !GRAPHQL_NAME.test(value)) throw new Error(`Invalid GraphQL ${label}.`);
}

/** Saved objects are untrusted JSON; only schema-derived identifiers may reach a document. */
export function parsePivotDefinition(value: unknown): PivotDefinition | null {
  if (!value || typeof value !== "object" || Array.isArray(value)) return null;
  const candidate = value as Partial<PivotDefinition>;
  if (candidate.kind !== "bifrost.pivot" || candidate.version !== 1 || !candidate.source ||
    !["table", "saved-query"].includes(candidate.source.kind ?? "") ||
    !Array.isArray(candidate.rowKeys) || !candidate.rowKeys.every((key) => typeof key === "string") ||
    typeof candidate.pivotColumn !== "string" || typeof candidate.valueColumn !== "string" ||
    !aggregateValues.includes(candidate.aggregate as PivotAggregate) ||
    (candidate.format !== undefined && candidate.format !== "scale" && candidate.format !== "bars") ||
    (candidate.totals !== undefined && typeof candidate.totals !== "boolean")) return null;
  try {
    assertName(candidate.source.table, "pivot table");
    candidate.rowKeys.forEach((key) => assertName(key, "pivot row key"));
    assertName(candidate.pivotColumn, "pivot column");
    assertName(candidate.valueColumn, "pivot value column");
    if (candidate.source.filterType) assertName(candidate.source.filterType, "pivot filter type");
  } catch { return null; }
  return candidate as PivotDefinition;
}

/** Builds a table pivot call only. The database, not this client, cross-tabs values. */
export function buildPivotQuery(value: PivotDefinition): { query: string; variables: Record<string, unknown> } {
  const definition = parsePivotDefinition(value);
  if (!definition || definition.rowKeys.length === 0 || !definition.pivotColumn || !definition.valueColumn)
    throw new Error("Choose at least one row, a pivot column, and a value column.");
  if (definition.rowKeys.includes(definition.pivotColumn)) throw new Error("A pivot column cannot also be a row field.");
  const { source } = definition;
  if (source.filter && !source.filterType) throw new Error("Pivot filter is missing its schema-derived type.");
  const args = [
    `rowKeys: [${definition.rowKeys.join(", ")}]`,
    `pivotColumn: ${definition.pivotColumn}`,
    `valueColumn: ${definition.valueColumn}`,
    `aggregate: ${definition.aggregate}`,
    source.filter ? "filter: $filter" : "",
  ].filter(Boolean).join(", ");
  return {
    query: `query Pivot${source.filter ? `($filter: ${source.filterType})` : ""} { ${source.table}Pivot(${args}) }`,
    variables: source.filter ? { filter: source.filter } : {},
  };
}

export function parsePivotPayload(value: unknown): PivotPayload {
  const candidate = value as Partial<PivotPayload> | null;
  if (!candidate || !Array.isArray(candidate.rowKeys) || !Array.isArray(candidate.columns) || !Array.isArray(candidate.rows))
    throw new Error("The server returned an invalid pivot result.");
  // The server names its NULL column in `nullColumn`. A server from before that
  // field sent only the "_null_" label, which then is the NULL column.
  const columns = candidate.columns.map((column) => column === null ? SERVER_NULL_PIVOT_LABEL : String(column));
  const nullColumn = "nullColumn" in candidate
    ? (typeof candidate.nullColumn === "string" ? candidate.nullColumn : null)
    : candidate.columns.some((column) => column === null || column === SERVER_NULL_PIVOT_LABEL) ? SERVER_NULL_PIVOT_LABEL : null;
  return {
    pivotColumn: typeof candidate.pivotColumn === "string" ? candidate.pivotColumn : "",
    rowKeys: candidate.rowKeys.filter((key): key is string => typeof key === "string"),
    columns,
    nullColumn,
    rows: candidate.rows.filter((row): row is PivotPayload["rows"][number] => !!row && typeof row === "object" && !Array.isArray(row) && !!(row as { cells?: unknown }).cells && typeof (row as { cells: unknown }).cells === "object"),
    truncated: candidate.truncated === true,
  };
}

/** The value a pivot column header stands for: null for the NULL column, else the header's own text. */
export function pivotColumnKey(result: Pick<PivotPayload, "nullColumn">, header: string): GroupKey {
  return header === result.nullColumn ? null : header;
}

/**
 * A pivot column header as the matrix and its CSV head it: the linked row's
 * label for a foreign key, else lib/group-key's label (NULL "(null)", ""
 * "(empty)", a marker-like text quoted).
 */
export function displayPivotColumn(result: Pick<PivotPayload, "nullColumn" | "labels" | "pivotColumn">, header: string): string {
  const key = pivotColumnKey(result, header);
  return (key === null ? undefined : result.labels?.[result.pivotColumn]?.get(key)) ?? groupKeyLabel(key);
}
