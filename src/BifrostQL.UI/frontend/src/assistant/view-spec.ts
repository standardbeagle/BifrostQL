/**
 * The Assistant's view specs (the SSE `view` event's `spec`), checked before
 * anything renders. The server built each spec from names it validated
 * against the model the chat runs on; the client validates again, with the
 * builders it already trusts (`parseChartDefinition`, `parsePivotDefinition`,
 * `parseDashboardDefinition`), because the spec crossed the wire and a spec
 * that fails here must never reach a query. A refusal renders "This view could
 * not be shown", never the spec.
 *
 * Specs name tables and columns by their GraphQL names and carry filters as
 * GraphQL filter JSON (`{ column: { _op: value } }`, `and`/`or` arrays). The
 * filter travels as the `$filter` variable of its `TableFilter<table>Input`
 * type; no spec value is ever written into GraphQL text.
 */
import type { ChatView } from "@bifrostql/react/chat";
import type { SortOption } from "@bifrostql/react";
import { parseChartDefinition, type ChartDefinitionV2 } from "../charts/chart-model";
import { parsePivotDefinition, type PivotDefinition } from "../pivot/pivot-model";
import { parseDashboardDefinition, type DashboardDefinition, type DashboardTile } from "../dashboards/dashboard-model";
import { tableFilterTypeName } from "../lib/visual-filter";

/** A grid view (`show_grid`, a dashboard's table tile): one page of a table at a time. */
export interface GridSpec {
  table: string;
  columns: string[];
  filter?: Record<string, unknown>;
  filterType?: string;
  sort?: SortOption[];
  pageSize: number;
}

export type ShownView =
  | { kind: "grid"; spec: GridSpec }
  | { kind: "chart"; spec: ChartDefinitionV2 }
  | { kind: "pivot"; spec: PivotDefinition }
  | { kind: "dashboard"; spec: DashboardDefinition };

/** The page size a grid view asks for when its spec names none; the server's own default. */
export const GRID_PAGE_SIZE = 25;
const MAX_PAGE_SIZE = 100;
/** `build_dashboard` lays tiles out on 12 columns (`ViewChatConnector.DashboardColumns`). */
export const DASHBOARD_COLUMNS = 12;

const NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
const SORT = /^([_A-Za-z][_0-9A-Za-z]*?)_(asc|desc)$/;
const isName = (value: unknown): value is string => typeof value === "string" && NAME.test(value);
const isObject = (value: unknown): value is Record<string, unknown> => !!value && typeof value === "object" && !Array.isArray(value);

/**
 * A GraphQL filter JSON object: every key a GraphQL name (a column, an
 * operator such as `_eq`, or `and`/`or`), every `and`/`or` an array of
 * filters. Values are left alone: they travel as variables.
 */
function isFilter(value: unknown, depth = 0): value is Record<string, unknown> {
  if (!isObject(value) || depth > 16) return false;
  return Object.entries(value).every(([key, inner]) => {
    if (!isName(key)) return false;
    if (key === "and" || key === "or") return Array.isArray(inner) && inner.every((item) => isFilter(item, depth + 1));
    // A column's operators, or a link's own filter: an object either way.
    return key.startsWith("_") || isFilter(inner, depth + 1);
  });
}

/** `filter` + `filterType` as a spec carries them: both or neither, the type the table's own. */
function filterPair(table: string, filter: unknown, filterType: unknown): { filter?: Record<string, unknown>; filterType?: string } | null {
  if (filter === undefined || filter === null) return filterType === undefined || isName(filterType) ? {} : null;
  if (!isFilter(filter)) return null;
  const type = filterType ?? tableFilterTypeName(table);
  if (type !== tableFilterTypeName(table)) return null;
  return { filter, filterType: type };
}

/** A grid spec, or null when any part of it is not what `show_grid` produces. */
export function parseGridSpec(value: unknown): GridSpec | null {
  if (!isObject(value) || !isName(value.table)) return null;
  const { table } = value;
  if (!Array.isArray(value.columns) || value.columns.length === 0 || !value.columns.every(isName)) return null;
  const pair = filterPair(table, value.filter, value.filterType);
  if (!pair) return null;
  let sort: SortOption[] | undefined;
  if (value.sort !== undefined) {
    if (!Array.isArray(value.sort)) return null;
    sort = [];
    for (const entry of value.sort) {
      const match = typeof entry === "string" ? SORT.exec(entry) : null;
      if (!match) return null;
      sort.push({ field: match[1], direction: match[2] as "asc" | "desc" });
    }
  }
  const pageSize = value.pageSize ?? GRID_PAGE_SIZE;
  if (!Number.isInteger(pageSize) || (pageSize as number) < 1 || (pageSize as number) > MAX_PAGE_SIZE) return null;
  return { table, columns: [...value.columns], ...pair, ...(sort ? { sort } : {}), pageSize: pageSize as number };
}

/** A chart spec: a `bifrost.chart` v2 definition whose filter, if any, is its table's. */
function parseChartSpec(value: unknown): ChartDefinitionV2 | null {
  const chart = parseChartDefinition(value);
  if (!chart || chart.version !== 2 || chart.source.kind !== "table") return null;
  const pair = filterPair(chart.source.table, chart.source.filter, chart.source.filterType);
  return pair ? chart : null;
}

function parsePivotSpec(value: unknown): PivotDefinition | null {
  const pivot = parsePivotDefinition(value);
  if (!pivot || pivot.source.kind !== "table") return null;
  return filterPair(pivot.source.table, pivot.source.filter, pivot.source.filterType) ? pivot : null;
}

const layoutOf = (value: unknown) => {
  if (!isObject(value)) return null;
  const { x, y, w, h } = value;
  const parts = [x, y, w, h];
  if (!parts.every((part) => Number.isInteger(part) && (part as number) >= 0)) return null;
  if ((w as number) < 1 || (h as number) < 1 || (x as number) + (w as number) > DASHBOARD_COLUMNS) return null;
  return { x: x as number, y: y as number, w: w as number, h: h as number };
};

/**
 * A `build_dashboard` spec (`{ title, tiles: [{ id, kind, title, spec, layout }] }`)
 * as the Dashboards pane's own definition: a chart tile keeps its chart
 * definition, a table tile becomes a table tile of the grid's columns and
 * filter. Null when any tile fails its kind's check.
 */
export function dashboardFromSpec(value: unknown): DashboardDefinition | null {
  if (!isObject(value) || !Array.isArray(value.tiles) || value.tiles.length === 0) return null;
  const tiles: DashboardTile[] = [];
  const ids = new Set<string>();
  for (const raw of value.tiles) {
    if (!isObject(raw) || typeof raw.id !== "string" || !raw.id || ids.has(raw.id) || typeof raw.title !== "string") return null;
    ids.add(raw.id);
    const layout = layoutOf(raw.layout);
    if (!layout) return null;
    if (raw.kind === "chart") {
      const chart = parseChartSpec(raw.spec);
      if (!chart) return null;
      tiles.push({ id: raw.id, kind: "chart", title: raw.title, config: chart, layout });
    } else if (raw.kind === "table") {
      const grid = parseGridSpec(raw.spec);
      if (!grid) return null;
      tiles.push({ id: raw.id, kind: "table", title: raw.title, config: tableTileOf(grid), layout });
    } else return null;
  }
  return parseDashboardDefinition({ kind: "bifrost.dashboard", version: 1, tiles, grid: { cols: DASHBOARD_COLUMNS } });
}

/** A grid spec as a dashboard table tile: its columns, its filter, one page of rows. */
export function tableTileOf(grid: GridSpec) {
  return { table: grid.table, columns: grid.columns, limit: grid.pageSize, ...(grid.filter ? { filter: grid.filter, filterType: grid.filterType } : {}) };
}

/** The view, checked; null when it cannot be shown (a tampered or unknown spec). */
export function shownView(view: Pick<ChatView, "kind" | "spec">): ShownView | null {
  switch (view.kind) {
    case "grid": { const spec = parseGridSpec(view.spec); return spec ? { kind: "grid", spec } : null; }
    case "chart": { const spec = parseChartSpec(view.spec); return spec ? { kind: "chart", spec } : null; }
    case "pivot": { const spec = parsePivotSpec(view.spec); return spec ? { kind: "pivot", spec } : null; }
    case "dashboard": { const spec = dashboardFromSpec(view.spec); return spec ? { kind: "dashboard", spec } : null; }
    default: return null;
  }
}

/**
 * A filter in GraphQL filter JSON as `@bifrostql/react`'s client filter, the
 * form `BifrostTable` takes: `and`/`or` become `_and`/`_or`, a column's
 * operators pass through. The client form reads a combinator object as only
 * its combinators, so columns beside an `and`/`or` are ANDed in explicitly.
 */
export function clientFilterOf(filter: Record<string, unknown>): Record<string, unknown> {
  const columns: Record<string, unknown> = {};
  const parts: Record<string, unknown>[] = [];
  for (const [key, value] of Object.entries(filter)) {
    if (key === "and") parts.push(...(value as Record<string, unknown>[]).map(clientFilterOf));
    else if (key === "or") parts.push({ _or: (value as Record<string, unknown>[]).map(clientFilterOf) });
    else columns[key] = value;
  }
  if (parts.length === 0) return columns;
  if (Object.keys(columns).length > 0) parts.unshift(columns);
  return parts.length === 1 ? parts[0] : { _and: parts };
}
