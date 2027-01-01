import type { ChartDefinition } from "../charts/chart-model";
import { arrangeTiles } from "./dashboard-layout";
import { FILTER_OPS, type FilterTarget, type FilterValue } from "./filter-context";

export type DashboardTileKind = "chart" | "count" | "table" | "slicer";

export interface DashboardLayout { x: number; y: number; w: number; h: number; }
export interface CountTileConfig { table: string; label?: string; filter?: Record<string, unknown>; filterType?: string; }
export interface TableTileConfig { table: string; columns: string[]; limit?: number; filter?: Record<string, unknown>; filterType?: string; }
export const SLICER_CONTROLS = ["date-range", "dropdown", "search"] as const;
export type SlicerControl = typeof SLICER_CONTROLS[number];
/**
 * A slicer: a control that filters every tile it reaches. `default` is what
 * it holds when the dashboard opens (saved with the dashboard); a click
 * selection on a visual is never saved.
 */
export interface SlicerTileConfig { target: FilterTarget; control: SlicerControl; default?: FilterValue & { labels?: string[] } }
export type DashboardTileConfig = ChartDefinition | CountTileConfig | TableTileConfig | SlicerTileConfig;

export interface DashboardTile {
  id: string;
  kind: DashboardTileKind;
  ref?: string;
  config?: DashboardTileConfig;
  layout: DashboardLayout;
  title: string;
  refreshSeconds?: number;
}

/**
 * Version 2 adds slicer tiles and `interactions`. A dashboard with neither is
 * saved as version 1, so a build that reads only version 1 still opens it.
 */
export interface DashboardDefinition {
  kind: "bifrost.dashboard";
  version: 1 | 2;
  tiles: DashboardTile[];
  grid: { cols: number };
  /** A click on a visual filters the other tiles (default), or opens its rows. */
  interactions?: { crossFilter: boolean };
}

const name = /^[_A-Za-z][_0-9A-Za-z]*$/;
const positive = (value: unknown): value is number => typeof value === "number" && Number.isFinite(value) && value > 0;
const scalar = (value: unknown) => value === null || ["string", "number", "boolean"].includes(typeof value);

function validSlicer(config: unknown): config is SlicerTileConfig {
  if (!config || typeof config !== "object") return false;
  const slicer = config as Partial<SlicerTileConfig>;
  if (!slicer.target || !name.test(String(slicer.target.table)) || !name.test(String(slicer.target.column))) return false;
  if (!SLICER_CONTROLS.includes(slicer.control as SlicerControl)) return false;
  const value = slicer.default;
  if (value === undefined) return true;
  if (!value || !FILTER_OPS.includes(value.op) || !Array.isArray(value.values) || !value.values.every(scalar)) return false;
  if (value.labels !== undefined && !(Array.isArray(value.labels) && value.labels.every((label) => typeof label === "string"))) return false;
  return value.op !== "_between" || value.values.length === 2;
}

/** Validate the persisted, untrusted dashboard JSON before it is ever rendered. */
export function parseDashboardDefinition(value: unknown): DashboardDefinition | null {
  if (!value || typeof value !== "object" || Array.isArray(value)) return null;
  const candidate = value as Partial<DashboardDefinition>;
  if (candidate.kind !== "bifrost.dashboard" || (candidate.version !== 1 && candidate.version !== 2) || !Array.isArray(candidate.tiles) || !candidate.grid || !positive(candidate.grid.cols)) return null;
  const kinds = candidate.version === 2 ? ["chart", "count", "table", "slicer"] : ["chart", "count", "table"];
  if (candidate.interactions !== undefined && (candidate.version !== 2 || typeof candidate.interactions !== "object" || typeof candidate.interactions?.crossFilter !== "boolean")) return null;
  const tiles: DashboardTile[] = [];
  for (const raw of candidate.tiles) {
    if (!raw || typeof raw !== "object") return null;
    const tile = raw as Partial<DashboardTile>;
    if (typeof tile.id !== "string" || !tile.id || !kinds.includes(tile.kind ?? "") || typeof tile.title !== "string" ||
      (!tile.ref && !tile.config) || !tile.layout || ![tile.layout.x, tile.layout.y, tile.layout.w, tile.layout.h].every((part) => typeof part === "number" && Number.isFinite(part)) ||
      tile.layout.w <= 0 || tile.layout.h <= 0 || (tile.refreshSeconds !== undefined && !positive(tile.refreshSeconds))) return null;
    if (tile.kind === "slicer" && (tile.ref !== undefined || !validSlicer(tile.config))) return null;
    tiles.push(tile as DashboardTile);
  }
  // A dashboard saved with tiles on top of one another opens with each in sight.
  return { ...(candidate as DashboardDefinition), tiles: arrangeTiles(tiles, candidate.grid.cols) };
}

/** The definition as it is saved: version 1 while it uses nothing version 2 added. */
export function storedDashboardDefinition(definition: DashboardDefinition): DashboardDefinition {
  const v2 = definition.interactions !== undefined || definition.tiles.some((tile) => tile.kind === "slicer");
  return { ...definition, version: v2 ? 2 : 1 };
}

export function blankDashboard(): DashboardDefinition {
  return { kind: "bifrost.dashboard", version: 1, tiles: [], grid: { cols: 12 } };
}

/** Schema-derived identifiers only; dashboard data never interpolates free text. */
export function assertDashboardName(value: string, description: string): void {
  if (!name.test(value)) throw new Error(`Invalid GraphQL ${description}.`);
}
