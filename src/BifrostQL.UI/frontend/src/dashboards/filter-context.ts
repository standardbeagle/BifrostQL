import { andFilters } from "../charts/drill-model";
import { paneColumnLabel, type PaneTable } from "../lib/pane-schema";
import { groupKeyLabel, NULL_GROUP_LABEL } from "../lib/group-key";
import { filterPath, throughPath } from "./fk-paths";

/**
 * A dashboard's filter context: what the slicers hold and what a click on a
 * visual selected. Every tile re-queries under it, filtered on its own table
 * or through a many-to-one link to the filtered one; a tile no link reaches
 * is left unfiltered and says so.
 */

/** The column a filter is on, by GraphQL names. */
export interface FilterTarget { table: string; column: string }
export type FilterOp = "_eq" | "_in" | "_between" | "_contains" | "_null";
/** What a filter holds, apart from where it came from. */
export interface FilterValue { op: FilterOp; values: unknown[] }
export interface ActiveFilter extends FilterValue {
  target: FilterTarget;
  /** The tile that set it: a slicer, or the visual clicked. */
  origin: string;
  /** What each value reads as ("Ada Lovelace" for 7, "Q2 2025" for a period). */
  labels: string[];
}

export const FILTER_OPS: readonly FilterOp[] = ["_eq", "_in", "_between", "_contains", "_null"];

/** The value a filter op takes: one value, a list, a [from, to] pair, or `true` for null. */
function opValue({ op, values }: FilterValue): unknown {
  if (op === "_in") return values;
  if (op === "_between") return values.slice(0, 2);
  if (op === "_null") return true;
  return values[0];
}

/** `{ column: { op: value } }`. */
export const columnFilter = (filter: Pick<ActiveFilter, "target" | "op" | "values">) => ({ [filter.target.column]: { [filter.op]: opValue(filter) } });

const sameValue = (a: unknown, b: unknown) => a === b || (a !== null && b !== null && String(a) === String(b));

/**
 * A click on a visual: select that value, replacing the tile's selection.
 * Clicking the only selected value again clears it. With `additive`
 * (Ctrl/Cmd-click) the value is added to the tile's selection on that
 * column as `_in`, or taken out of it when already there.
 */
export function toggleSelection(filters: readonly ActiveFilter[], next: ActiveFilter, additive: boolean): ActiveFilter[] {
  const others = filters.filter((filter) => filter.origin !== next.origin);
  const own = filters.find((filter) => filter.origin === next.origin && filter.target.table === next.target.table && filter.target.column === next.target.column);
  const value = next.values[0];
  const listed = own && (own.op === "_eq" || own.op === "_in") && next.op === "_eq";
  if (!additive || !listed || !own) {
    const same = own && own.op === next.op && own.values.length === next.values.length && own.values.every((item, i) => sameValue(item, next.values[i]));
    return same ? others : [...others, next];
  }
  const at = own.values.findIndex((item) => sameValue(item, value));
  const values = at >= 0 ? own.values.filter((_, i) => i !== at) : [...own.values, value];
  const labels = at >= 0 ? own.labels.filter((_, i) => i !== at) : [...own.labels, next.labels[0] ?? String(value)];
  if (values.length === 0) return others;
  return [...others, { ...own, op: values.length === 1 ? "_eq" : "_in", values, labels }];
}

/** Whether `filters` select `value` on `target` from `origin` (a selected bar, a pressed data-table toggle). */
export function isSelected(filters: readonly ActiveFilter[], origin: string, column: string, value: unknown): boolean {
  return filters.some((filter) => filter.origin === origin && filter.target.column === column && (filter.op === "_eq" || filter.op === "_in") && filter.values.some((item) => sameValue(item, value)));
}

/**
 * The filter context as it applies to a tile on `table`: the filter to AND
 * onto the tile's own, and the filters no link reaches (shown on the tile as
 * "Not affected by"). A tile is never filtered by its own selection: the
 * visual clicked keeps showing every value, the way Power BI's does.
 */
export function filtersForTable(table: string, filters: readonly ActiveFilter[], schema: readonly Pick<PaneTable, "graphQlName" | "links">[], self?: string): { filter?: Record<string, unknown>; unaffected: ActiveFilter[] } {
  const applied: Record<string, unknown>[] = [];
  const unaffected: ActiveFilter[] = [];
  for (const filter of filters) {
    if (filter.origin === self) continue;
    const path = filterPath(schema, table, filter.target.table);
    if (path === null) unaffected.push(filter);
    else applied.push(throughPath(path, columnFilter(filter)));
  }
  return { filter: andFilters(...applied), unaffected };
}

/** A filter as a chip reads it: "Status: shipped", "Status: shipped or pending", "Ordered At: 2025-01-01 to 2025-03-31". */
export function describeFilter(filter: ActiveFilter, schema?: readonly PaneTable[]): string {
  const table = schema?.find((item) => item.graphQlName === filter.target.table);
  const name = paneColumnLabel(table, filter.target.column);
  const shown = filter.labels.length ? filter.labels : filter.values.map((value) => groupKeyLabel(value));
  if (filter.op === "_null") return `${name}: ${NULL_GROUP_LABEL}`;
  if (filter.op === "_between") return `${name}: ${shown[0]} to ${shown[1]}`;
  if (filter.op === "_contains") return `${name} contains "${shown[0]}"`;
  return `${name}: ${shown.join(" or ")}`;
}

/** A stable text form of the filters a tile runs under, for its request key. */
export const filterKey = (filter: Record<string, unknown> | undefined) => filter ? JSON.stringify(filter) : "";
