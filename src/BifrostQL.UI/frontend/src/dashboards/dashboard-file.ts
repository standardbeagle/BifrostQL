import type { SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { randomUuid } from "@bifrostql/react";
import { parseChartDefinition } from "../charts/chart-model";
import { parseQueryDefinition } from "../designer/saved-query";
import { parseDashboardDefinition, type CountTileConfig, type DashboardDefinition, type TableTileConfig } from "./dashboard-model";
import { DASHBOARD_SAVED_OBJECT_TYPE } from "./dashboard-store";

/**
 * A dashboard as a file, the desktop's way to share one: the dashboard and
 * every saved chart or query its tiles are bound to. On import every
 * definition is validated again as untrusted JSON (a file is as untrusted as a
 * stored object), the saved objects get new ids and the tiles are re-pointed
 * at them, so an import never overwrites what is already saved.
 */

export const DASHBOARD_FILE_KIND = "bifrost.dashboard-file";
export const DASHBOARD_FILE_VERSION = 1;

export interface DashboardFileObject { id: string; type: "query"; name: string; definition: unknown }
export interface DashboardFile {
  kind: typeof DASHBOARD_FILE_KIND;
  version: typeof DASHBOARD_FILE_VERSION;
  dashboard: { name: string; definition: DashboardDefinition };
  /** The saved charts and queries the tiles bind to (tile.ref), by their ids in the exporting store. */
  objects: DashboardFileObject[];
}

/** The file for a dashboard: its definition plus the saved objects its tiles reference. */
export function buildDashboardFile(name: string, definition: DashboardDefinition, saved: readonly SavedObject[]): DashboardFile {
  const byId = new Map(saved.map((object) => [object.id, object]));
  const refs = [...new Set(definition.tiles.map((tile) => tile.ref).filter((ref): ref is string => !!ref))];
  const missing = refs.filter((ref) => !byId.get(ref));
  if (missing.length) throw new Error(`The dashboard binds ${missing.length === 1 ? "a saved object" : `${missing.length} saved objects`} that no longer exist. Rebind or clear those tiles before exporting.`);
  const objects = refs.map((ref) => { const object = byId.get(ref)!; return { id: object.id, type: "query" as const, name: object.name, definition: object.definition }; });
  return { kind: DASHBOARD_FILE_KIND, version: DASHBOARD_FILE_VERSION, dashboard: { name, definition }, objects };
}

const NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
const isName = (value: unknown) => typeof value === "string" && NAME.test(value);
const isRecord = (value: unknown): value is Record<string, unknown> => !!value && typeof value === "object" && !Array.isArray(value);

/** A built-in count or table tile's config: only schema-shaped names, which reach a query document. */
function validTileConfig(kind: string, config: unknown): boolean {
  if (kind === "chart") return parseChartDefinition(config) !== null;
  // A slicer's names and values were checked by parseDashboardDefinition, which refuses the file otherwise.
  if (kind === "slicer") return true;
  if (!isRecord(config) || !isName(config.table)) return false;
  if (config.filterType !== undefined && !isName(config.filterType)) return false;
  if (config.filter !== undefined && !isRecord(config.filter)) return false;
  if (kind === "table") {
    const table = config as Partial<TableTileConfig>;
    if (!Array.isArray(table.columns) || !table.columns.every(isName)) return false;
    if (table.limit !== undefined && !(Number.isInteger(table.limit) && table.limit > 0)) return false;
  } else if ((config as Partial<CountTileConfig>).label !== undefined && typeof (config as Partial<CountTileConfig>).label !== "string") return false;
  return true;
}

/**
 * A file's text as a checked DashboardFile, or an error naming what is wrong.
 * Every chart, query and tile config is parsed as stored objects are; a name
 * that is not a GraphQL name anywhere refuses the whole file.
 */
export function parseDashboardFile(text: string): DashboardFile {
  let value: unknown;
  try { value = JSON.parse(text); } catch { throw new Error("This file is not a dashboard export: it is not JSON."); }
  if (!isRecord(value) || value.kind !== DASHBOARD_FILE_KIND) throw new Error("This file is not a dashboard export.");
  if (value.version !== DASHBOARD_FILE_VERSION) throw new Error("This dashboard export was made by a newer version and cannot be read here.");
  const dashboard = value.dashboard;
  if (!isRecord(dashboard) || typeof dashboard.name !== "string") throw new Error("The dashboard in this file has no name.");
  const definition = parseDashboardDefinition(dashboard.definition);
  if (!definition) throw new Error("The dashboard in this file is not valid.");
  if (!Array.isArray(value.objects)) throw new Error("The saved charts in this file are missing.");
  const objects: DashboardFileObject[] = [];
  for (const raw of value.objects) {
    if (!isRecord(raw) || typeof raw.id !== "string" || !raw.id || raw.type !== "query" || typeof raw.name !== "string") throw new Error("A saved chart or query in this file is not valid.");
    if (parseChartDefinition(raw.definition) === null && parseQueryDefinition(raw.definition) === null) throw new Error(`"${raw.name}" in this file is not a valid chart or query.`);
    objects.push({ id: raw.id, type: "query", name: raw.name, definition: raw.definition });
  }
  const ids = new Set(objects.map((object) => object.id));
  for (const tile of definition.tiles) {
    if (tile.ref && !ids.has(tile.ref)) throw new Error(`The tile "${tile.title}" is bound to a saved object the file does not include.`);
    if (tile.config !== undefined && !validTileConfig(tile.kind, tile.config)) throw new Error(`The tile "${tile.title}" in this file is not valid.`);
    if (tile.ref && tile.kind === "chart" && parseChartDefinition(objects.find((object) => object.id === tile.ref)!.definition) === null) throw new Error(`The tile "${tile.title}" is bound to something that is not a chart.`);
  }
  return { kind: DASHBOARD_FILE_KIND, version: DASHBOARD_FILE_VERSION, dashboard: { name: dashboard.name, definition }, objects };
}

/** `name`, or `name (imported)`, `name (imported 2)`, … whichever no object of `taken` already has. */
export function freeName(name: string, taken: ReadonlySet<string>): string {
  const base = name.trim() || "Imported dashboard";
  if (!taken.has(base.toLowerCase())) return base;
  for (let n = 1; ; n++) {
    const candidate = n === 1 ? `${base} (imported)` : `${base} (imported ${n})`;
    if (!taken.has(candidate.toLowerCase())) return candidate;
  }
}

/**
 * Save a checked file into `store`: each object under a new id (and a free
 * name), then the dashboard with its tiles re-pointed at the new ids. Returns
 * the saved dashboard.
 */
export async function importDashboardFile(file: DashboardFile, store: SavedObjectsClient, existing: readonly SavedObject[], newId: () => string = randomUuid): Promise<SavedObject> {
  const takenQueries = new Set(existing.filter((object) => object.type === "query").map((object) => object.name.toLowerCase()));
  const remap = new Map<string, string>();
  for (const object of file.objects) {
    const id = newId();
    const name = freeName(object.name, takenQueries);
    takenQueries.add(name.toLowerCase());
    await store.put({ id, type: "query", name, definition: object.definition, version: 0 });
    remap.set(object.id, id);
  }
  const definition: DashboardDefinition = { ...file.dashboard.definition, tiles: file.dashboard.definition.tiles.map((tile) => tile.ref ? { ...tile, ref: remap.get(tile.ref)! } : tile) };
  const takenDashboards = new Set(existing.filter((object) => object.type === DASHBOARD_SAVED_OBJECT_TYPE).map((object) => object.name.toLowerCase()));
  return store.put({ id: newId(), type: DASHBOARD_SAVED_OBJECT_TYPE, name: freeName(file.dashboard.name, takenDashboards), definition, version: 0 });
}
