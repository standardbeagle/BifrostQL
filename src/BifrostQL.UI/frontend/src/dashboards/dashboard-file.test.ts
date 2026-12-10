import { describe, expect, it, vi } from "vitest";
import type { SavedObject } from "@standardbeagle/edit-db";
import css from "./dashboard-print.css?raw";
import { buildDashboardFile, freeName, importDashboardFile, parseDashboardFile } from "./dashboard-file";
import type { DashboardDefinition } from "./dashboard-model";

const chart = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, dimension: { column: "region" }, measures: [{ op: "count" }], chartType: "kpi", target: 10 };
const saved: SavedObject[] = [
  { id: "chart-1", type: "query", name: "Revenue KPI", version: 3, definition: chart },
  { id: "other", type: "query", name: "Unrelated", version: 1, definition: chart },
];
const dashboard: DashboardDefinition = { kind: "bifrost.dashboard", version: 1, grid: { cols: 12 }, tiles: [
  { id: "t1", kind: "chart", ref: "chart-1", title: "Revenue", layout: { x: 0, y: 0, w: 3, h: 4 } },
  { id: "t2", kind: "count", title: "Orders", config: { table: "orders", label: "Orders" }, layout: { x: 3, y: 0, w: 3, h: 4 } },
] };

describe("dashboard file", () => {
  it("holds the dashboard and only the saved objects its tiles bind", () => {
    const file = buildDashboardFile("Sales overview", dashboard, saved);
    expect(file.objects.map((object) => object.id)).toEqual(["chart-1"]);
    expect(file.dashboard).toEqual({ name: "Sales overview", definition: dashboard });
  });

  it("imports under new ids, re-pointing the tiles, without touching what is saved", async () => {
    const text = JSON.stringify(buildDashboardFile("Sales overview", dashboard, saved));
    const ids = ["new-chart", "new-dashboard"];
    const put = vi.fn(async (object: SavedObject) => ({ ...object, version: 1 }));
    const existing: SavedObject[] = [...saved, { id: "d", type: "dashboard", name: "Sales overview", version: 1, definition: dashboard }];
    const imported = await importDashboardFile(parseDashboardFile(text), { put } as never, existing, () => ids.shift()!);
    expect(put.mock.calls.map(([object]) => [object.id, object.type, object.name, object.version])).toEqual([
      ["new-chart", "query", "Revenue KPI (imported)", 0],
      ["new-dashboard", "dashboard", "Sales overview (imported)", 0],
    ]);
    expect((imported.definition as DashboardDefinition).tiles.map((tile) => tile.ref)).toEqual(["new-chart", undefined]);
    expect(put.mock.calls[0][0].definition).toEqual(chart);
  });

  it("refuses a tampered file: a name that is not a GraphQL name, anywhere", () => {
    const file = buildDashboardFile("Sales", dashboard, saved);
    const injectedChart = { ...file, objects: [{ ...file.objects[0], definition: { ...chart, source: { kind: "table", table: "orders){ secrets" } } }] };
    expect(() => parseDashboardFile(JSON.stringify(injectedChart))).toThrow(/"Revenue KPI" in this file is not a valid chart or query/);
    const injectedTile = { ...file, dashboard: { ...file.dashboard, definition: { ...dashboard, tiles: [dashboard.tiles[0], { ...dashboard.tiles[1], config: { table: "orders" }, title: "Orders" }, { id: "t3", kind: "table", title: "Rows", config: { table: "orders", columns: ["id", "x){"] }, layout: { x: 0, y: 4, w: 6, h: 4 } }] } } };
    expect(() => parseDashboardFile(JSON.stringify(injectedTile))).toThrow(/The tile "Rows" in this file is not valid/);
    const dangling = { ...file, objects: [] };
    expect(() => parseDashboardFile(JSON.stringify(dangling))).toThrow(/does not include/);
    expect(() => parseDashboardFile("{nope")).toThrow(/not JSON/);
    expect(() => parseDashboardFile(JSON.stringify({ ...file, version: 2 }))).toThrow(/newer version/);
  });

  it("round-trips a dashboard with a slicer, and refuses a slicer naming something that is not a GraphQL name", () => {
    const slicer = { id: "t3", kind: "slicer" as const, title: "Region", config: { target: { table: "orders", column: "region" }, control: "dropdown" as const, default: { op: "_eq" as const, values: ["West"] } }, layout: { x: 6, y: 0, w: 3, h: 2 } };
    const withSlicer: DashboardDefinition = { ...dashboard, version: 2, tiles: [...dashboard.tiles, slicer], interactions: { crossFilter: true } };
    const file = buildDashboardFile("Sales", withSlicer, saved);
    expect(parseDashboardFile(JSON.stringify(file)).dashboard.definition).toEqual(withSlicer);
    const injected = { ...file, dashboard: { ...file.dashboard, definition: { ...withSlicer, tiles: [...dashboard.tiles, { ...slicer, config: { ...slicer.config, target: { table: "orders", column: "region){ x" } } }] } } };
    expect(() => parseDashboardFile(JSON.stringify(injected))).toThrow(/is not valid/);
  });

  it("refuses to export a tile bound to a deleted object", () => {
    expect(() => buildDashboardFile("Sales", dashboard, saved.slice(1))).toThrow(/no longer exist/);
  });

  it("picks a free name", () => {
    expect(freeName("Q2 review", new Set(["q2 review", "q2 review (imported)"]))).toBe("Q2 review (imported 2)");
  });
});

describe("dashboard print stylesheet", () => {
  const print = css.slice(css.indexOf("@media print"));
  it("prints on one landscape page size, with the controls hidden and the tiles kept whole", () => {
    expect(print).toMatch(/@page bifrost-dashboard \{ size: A4 landscape;/);
    expect(print).toMatch(/\.bifrost-dashboard-pane \{ page: bifrost-dashboard;/);
    expect(print).toMatch(/\.bifrost-dashboard-tile__controls,[\s\S]*display: none !important/);
    expect(print).toMatch(/\.bifrost-dashboard-tile \{ break-inside: avoid;/);
  });
});
