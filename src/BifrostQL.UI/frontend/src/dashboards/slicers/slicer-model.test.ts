import { describe, expect, it } from "vitest";
import { buildSlicerValuesQuery, datePresetRange, dateRangeValues, dayOf, slicerFilter, withSlicerValue } from "./slicer-model";
import { parseDashboardDefinition, storedDashboardDefinition, type DashboardDefinition } from "../dashboard-model";

describe("slicer values", () => {
  it("asks the server for the distinct values, one past the cap, most frequent first", () => {
    const { query, variables } = buildSlicerValuesQuery({ target: { table: "orders", column: "status" } }, { orderByCount: true });
    expect(query).toBe("query SlicerValues { ordersAggregate(limit: 101, groupBy: [status], orderBy: [{ measure: count, direction: desc }]) { status _count } }");
    expect(variables).toEqual({});
  });

  it("lists them under the other filters and the search text, as variables", () => {
    const { query, variables } = buildSlicerValuesQuery({ target: { table: "orders", column: "status" } }, { filter: { customer: { region: { _eq: "West" } } }, search: "ship" });
    expect(query).toBe("query SlicerValues($filter: TableFilterordersInput) { ordersAggregate(limit: 101, filter: $filter, groupBy: [status]) { status _count } }");
    expect(variables).toEqual({ filter: { and: [{ customer: { region: { _eq: "West" } } }, { status: { _contains: "ship" } }] } });
  });

  it("refuses a name that is not a GraphQL name", () => {
    expect(() => buildSlicerValuesQuery({ target: { table: "orders", column: "x){" } }, {})).toThrow(/Invalid GraphQL column/);
  });
});

describe("date ranges", () => {
  const today = new Date(2026, 4, 14); // 14 May 2026, local
  it("computes each preset from the local day", () => {
    expect(datePresetRange("last-30-days", today)).toEqual(["2026-04-15", "2026-05-14"]);
    expect(datePresetRange("quarter-to-date", today)).toEqual(["2026-04-01", "2026-05-14"]);
    expect(datePresetRange("year-to-date", today)).toEqual(["2026-01-01", "2026-05-14"]);
    expect(datePresetRange("last-year", today)).toEqual(["2025-01-01", "2025-12-31"]);
  });

  it("covers whole days on a date-time column and plain days on a date column; an open end reaches out", () => {
    expect(dateRangeValues({ dbType: "datetime" }, "2025-04-01", "2025-06-30")).toEqual(["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"]);
    expect(dateRangeValues({ dbType: "date" }, "2025-04-01", "2025-06-30")).toEqual(["2025-04-01", "2025-06-30"]);
    expect(dateRangeValues({ dbType: "datetime" }, "", "2025-06-30")).toEqual(["0001-01-01T00:00:00", "2025-06-30T23:59:59.999"]);
    expect(dayOf("0001-01-01T00:00:00")).toBe("");
    expect(dayOf("2025-06-30T23:59:59.999")).toBe("2025-06-30");
  });
});

describe("slicer tiles in a saved dashboard", () => {
  const slicer = { id: "s", kind: "slicer" as const, title: "Status", layout: { x: 0, y: 0, w: 3, h: 3 }, config: { target: { table: "orders", column: "status" }, control: "dropdown" as const, default: { op: "_eq" as const, values: ["shipped"], labels: ["Shipped"] } } };
  const definition: DashboardDefinition = { kind: "bifrost.dashboard", version: 1, grid: { cols: 12 }, tiles: [slicer] };

  it("is saved as version 2 and read back with its value", () => {
    const stored = storedDashboardDefinition(definition);
    expect(stored.version).toBe(2);
    expect(parseDashboardDefinition(stored)?.tiles[0]).toEqual(slicer);
    expect(slicerFilter(slicer)).toEqual({ target: { table: "orders", column: "status" }, op: "_eq", values: ["shipped"], labels: ["Shipped"], origin: "s" });
    expect(slicerFilter({ ...slicer, config: withSlicerValue(slicer.config, null) })).toBeNull();
  });

  it("stays version 1 with no slicer and no interactions", () => {
    expect(storedDashboardDefinition({ ...definition, tiles: [] }).version).toBe(1);
  });

  it("refuses a slicer in version 1, an injected name, a bad op or a one-ended range", () => {
    expect(parseDashboardDefinition(definition)).toBeNull();
    const v2 = (config: unknown) => parseDashboardDefinition({ ...definition, version: 2, tiles: [{ ...slicer, config }] });
    expect(v2({ ...slicer.config, target: { table: "orders", column: "x){" } })).toBeNull();
    expect(v2({ ...slicer.config, default: { op: "_like", values: ["a"] } })).toBeNull();
    expect(v2({ ...slicer.config, default: { op: "_between", values: ["2025-01-01"] } })).toBeNull();
    expect(v2({ ...slicer.config, control: "slider" })).toBeNull();
    expect(v2(slicer.config)).not.toBeNull();
  });
});
