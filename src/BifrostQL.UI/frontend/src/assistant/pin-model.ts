import type { SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { randomUuid } from "@bifrostql/react";
import { blankDashboard, type DashboardDefinition, type DashboardTile } from "../dashboards/dashboard-model";
import { openDashboard, saveDashboard } from "../dashboards/dashboard-store";
import { sameSavedName } from "../lib/saved-names";
import { DASHBOARD_COLUMNS, tableTileOf, type ShownView } from "./view-spec";

/**
 * The tiles a pinned view adds to a dashboard: a chart is one chart tile with
 * the view's own definition, a grid one table tile, a dashboard all its
 * tiles. A pivot has no dashboard tile kind, so it cannot be pinned (null).
 * Tiles go below whatever the dashboard already holds and get fresh ids.
 */
export function pinnedTiles(view: ShownView, title: string, below: number, newId: () => string = randomUuid): DashboardTile[] | null {
  switch (view.kind) {
    case "chart":
      return [{ id: newId(), kind: "chart", title, config: view.spec, layout: { x: 0, y: below, w: 6, h: 6 } }];
    case "grid":
      return [{ id: newId(), kind: "table", title, config: tableTileOf(view.spec), layout: { x: 0, y: below, w: DASHBOARD_COLUMNS, h: 6 } }];
    case "dashboard":
      return view.spec.tiles.map((tile) => ({ ...tile, id: newId(), layout: { ...tile.layout, y: tile.layout.y + below } }));
    default:
      return null;
  }
}

/** The first free row under a dashboard's tiles. */
const bottomOf = (definition: DashboardDefinition) => definition.tiles.reduce((max, tile) => Math.max(max, tile.layout.y + tile.layout.h), 0);

/**
 * Saves a pin: the view's tiles appended to the saved dashboard named
 * `dashboard` (names compare as the Dashboards pane compares them), or a new
 * dashboard of that name. The save goes through the same store and
 * validation as a dashboard saved in the Dashboards pane, under the user's
 * own identity; nothing is written before the user's click.
 */
export async function savePin(store: SavedObjectsClient, dashboard: string, view: ShownView, title: string, newId: () => string = randomUuid): Promise<SavedObject> {
  const objects = await store.list("dashboard");
  const existing = objects.find((object) => openDashboard(object) !== null && sameSavedName(object.name, dashboard));
  const definition = existing ? openDashboard(existing)! : blankDashboard();
  const tiles = pinnedTiles(view, title, bottomOf(definition), newId);
  if (!tiles) throw new Error("A pivot cannot be pinned to a dashboard. Open it in the Pivot pane instead.");
  const slot = existing ? { id: existing.id, version: existing.version } : { id: newId(), version: 0 };
  return saveDashboard(store, { ...slot, name: existing?.name ?? dashboard, definition: { ...definition, tiles: [...definition.tiles, ...tiles] } });
}
