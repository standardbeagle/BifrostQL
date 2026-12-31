import type { DashboardLayout, DashboardTile, DashboardTileKind } from "./dashboard-model";

/**
 * Where tiles lie on the grid. One rule for a drag, a resize, a removal and an
 * opened dashboard: no tile covers another, a tile in the way goes down, then
 * the tiles below a gap move up into it.
 */

/** The smallest a tile shrinks to: enough for its title, controls and content. */
export const MIN_TILE_SIZE: Record<DashboardTileKind, { w: number; h: number }> = {
  chart: { w: 3, h: 4 },
  table: { w: 3, h: 3 },
  count: { w: 2, h: 2 },
  slicer: { w: 2, h: 2 },
};

/** One column and row smaller, to the kind's minimum; a side already below it is left alone. */
export function shrunk(kind: DashboardTileKind, layout: DashboardLayout): DashboardLayout {
  const min = MIN_TILE_SIZE[kind];
  return { ...layout, w: Math.max(layout.w - 1, Math.min(layout.w, min.w)), h: Math.max(layout.h - 1, Math.min(layout.h, min.h)) };
}

const overlaps = (a: DashboardLayout, b: DashboardLayout) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;

/** Whole numbers, inside the grid's columns. */
function inGrid({ x, y, w, h }: DashboardLayout, cols: number): DashboardLayout {
  const width = Math.min(Math.max(Math.round(w), 1), cols);
  return { x: Math.min(Math.max(Math.round(x), 0), cols - width), y: Math.max(Math.round(y), 0), w: width, h: Math.max(Math.round(h), 1) };
}

/** `layout`, moved down until it covers none of `placed`. */
function below(layout: DashboardLayout, placed: readonly DashboardLayout[]): DashboardLayout {
  for (let next = layout; ;) {
    const inTheWay = placed.find((other) => overlaps(next, other));
    if (!inTheWay) return next;
    next = { ...next, y: inTheWay.y + inTheWay.h };
  }
}

type Placed = { index: number; layout: DashboardLayout };
const readingOrder = (a: Placed, b: Placed) => a.layout.y - b.layout.y || a.layout.x - b.layout.x || a.index - b.index;

/** Push down, then close the gaps. `first` keeps its place and the others make room. */
function settle(items: Placed[], first?: Placed): Placed[] {
  const placed: Placed[] = first ? [first] : [];
  for (const item of [...items].sort(readingOrder)) placed.push({ ...item, layout: below(item.layout, placed.map((other) => other.layout)) });
  placed.sort(readingOrder);
  // Up to the nearest tile above in its columns. By edges, not row by row: a saved y can be anything.
  for (const item of placed) {
    const { x, y, w } = item.layout;
    const floor = placed.reduce((top, { layout }) => layout.x < x + w && x < layout.x + layout.w && layout.y + layout.h <= y ? Math.max(top, layout.y + layout.h) : top, 0);
    item.layout = { ...item.layout, y: floor };
  }
  return placed;
}

/**
 * The tiles, none covering another, in their given order. `change` is the tile
 * being dragged or resized and where it was put: the others close up without
 * it, then make room for it there, so a tile dragged onto the one below it
 * changes places with it.
 */
export function arrangeTiles(tiles: readonly DashboardTile[], cols: number, change?: { id: string; layout: DashboardLayout }): DashboardTile[] {
  const items = tiles.map((tile, index) => ({ index, layout: inGrid(tile.layout, cols) }));
  const changed = change ? tiles.findIndex((tile) => tile.id === change.id) : -1;
  let placed = settle(items.filter((item) => item.index !== changed));
  if (change && changed >= 0) placed = settle(placed, { index: changed, layout: inGrid(change.layout, cols) });
  const layouts = new Map(placed.map((item) => [item.index, item.layout]));
  return tiles.map((tile, index) => {
    const layout = layouts.get(index)!;
    const same = layout.x === tile.layout.x && layout.y === tile.layout.y && layout.w === tile.layout.w && layout.h === tile.layout.h;
    return same ? tile : { ...tile, layout };
  });
}

/** The first place, row by row, where a new tile of this size covers none of `tiles`. */
export function freePlace(tiles: readonly DashboardTile[], size: { w: number; h: number }, cols: number): DashboardLayout {
  const taken = tiles.map((tile) => tile.layout);
  const w = Math.min(size.w, cols);
  // A free place starts at the top or under a tile.
  for (const y of [0, ...taken.map((other) => other.y + other.h)].sort((a, b) => a - b)) {
    for (let x = 0; x + w <= cols; x++) {
      const layout = { x, y, w, h: size.h };
      if (!taken.some((other) => overlaps(layout, other))) return layout;
    }
  }
  return { x: 0, y: 0, w, h: size.h };
}
