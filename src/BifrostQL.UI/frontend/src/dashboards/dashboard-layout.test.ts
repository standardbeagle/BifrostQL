import { describe, expect, it } from "vitest";
import { arrangeTiles, freePlace, shrunk } from "./dashboard-layout";
import type { DashboardTile } from "./dashboard-model";

const tile = (id: string, x: number, y: number, w: number, h: number): DashboardTile => ({ id, kind: "count", title: id, config: { table: "orders" }, layout: { x, y, w, h } });
const at = (tiles: DashboardTile[]) => Object.fromEntries(tiles.map(({ id, layout }) => [id, [layout.x, layout.y, layout.w, layout.h]]));
const move = (tiles: DashboardTile[], id: string, x: number, y: number) => arrangeTiles(tiles, 12, { id, layout: { ...tiles.find((item) => item.id === id)!.layout, x, y } });

describe("arrangeTiles", () => {
  const column = [tile("a", 0, 0, 3, 4), tile("b", 0, 4, 3, 4), tile("c", 0, 8, 3, 4)];

  it("changes the places of a tile and the one it is dragged onto, up or down", () => {
    expect(at(move(column, "a", 0, 4))).toEqual({ a: [0, 4, 3, 4], b: [0, 0, 3, 4], c: [0, 8, 3, 4] });
    expect(at(move(column, "b", 0, 0))).toEqual({ a: [0, 4, 3, 4], b: [0, 0, 3, 4], c: [0, 8, 3, 4] });
  });

  it("closes the gap a removed tile leaves, and keeps the order of the list", () => {
    const after = arrangeTiles([column[0], column[2]], 12);
    expect(after.map((item) => item.id)).toEqual(["a", "c"]);
    expect(at(after).c).toEqual([0, 4, 3, 4]);
  });

  it("returns a tile that does not move as it was", () => {
    expect(arrangeTiles(column, 12).every((item, index) => item === column[index])).toBe(true);
  });

  it("arranges a saved layout with a huge row at once", () => {
    expect(at(arrangeTiles([tile("a", 0, 1e12, 3, 1e12), tile("b", 0, 1e15, 3, 2)], 12))).toEqual({ a: [0, 0, 3, 1e12], b: [0, 1e12, 3, 2] });
  });

  it("keeps a tile inside the columns", () => {
    expect(at(arrangeTiles([tile("a", 10, 0, 4, 2), tile("b", -1, 0, 20, 2)], 12))).toEqual({ b: [0, 0, 12, 2], a: [8, 2, 4, 2] });
  });
});

describe("freePlace", () => {
  it("takes the first gap wide enough, then the row below", () => {
    const taken = [tile("a", 0, 0, 3, 4), tile("b", 6, 0, 6, 4)];
    expect(freePlace(taken, { w: 3, h: 4 }, 12)).toEqual({ x: 3, y: 0, w: 3, h: 4 });
    expect(freePlace(taken, { w: 6, h: 4 }, 12)).toEqual({ x: 0, y: 4, w: 6, h: 4 });
  });
});

describe("shrunk", () => {
  it("never grows a tile already smaller than its kind's minimum", () => {
    expect(shrunk("chart", { x: 0, y: 0, w: 2, h: 6 })).toEqual({ x: 0, y: 0, w: 2, h: 5 });
  });
});
