import { describe, expect, it } from "vitest";
import { buildChartAggregateQuery, ALL_AGGREGATE_CAPABILITIES, mapChartData, type ChartDefinitionV2 } from "./chart-model";
import { canDrillDown, currentLevel, dateLevelsBelow, drilledDefinition, drillLevels, drillThroughFilters, pointFilter, pointForDrill } from "./drill-model";

const byQuarter: ChartDefinitionV2 = {
  kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" },
  dimension: { column: "ordered_at", grain: "quarter" }, hierarchy: [{ column: "ordered_at", grain: "month" }, { column: "ordered_at", grain: "day" }],
  measures: [{ op: "count" }], chartType: "bar",
};

/** A quarter the server bucketed, as the chart maps it, then the point a click names. */
function quarterPoint(start: string) {
  const data = mapChartData([{ ordered_at: start, _count: 4 }], byQuarter);
  if (data.kind !== "cartesian") throw new Error("expected a cartesian chart");
  return data.points[0];
}

describe("drill-down levels", () => {
  it("drills a quarter of a date-time column to its months over the whole quarter", () => {
    const point = quarterPoint("2025-04-01T00:00:00");
    expect(point.category).toBe("Q2 2025");
    const step = { label: point.category, filter: pointFilter(byQuarter.dimension!, point) };
    expect(step.filter).toEqual({ column: "ordered_at", operator: "_between", value: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] });
    const drilled = drilledDefinition(byQuarter, [step]);
    expect(drilled.dimension).toEqual({ column: "ordered_at", grain: "month" });
    expect(drilled.source.filter).toEqual({ ordered_at: { _between: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] } });
    const { query, variables } = buildChartAggregateQuery(drilled, { capabilities: ALL_AGGREGATE_CAPABILITIES });
    expect(query).toContain("query ChartAggregate($filter: TableFilterordersInput)");
    expect(query).toContain("groupByGrain: [{ column: ordered_at, grain: month }]");
    expect(variables).toEqual({ filter: { ordered_at: { _between: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] } } });
  });

  it("drills a quarter of a date column by days, with no time of day", () => {
    const point = quarterPoint("2025-04-01");
    expect(pointFilter(byQuarter.dimension!, point)).toEqual({ column: "ordered_at", operator: "_between", value: ["2025-04-01", "2025-06-30"] });
  });

  it("goes back up to the level above, dropping that step's filter", () => {
    const q2 = { label: "Q2 2025", filter: pointFilter(byQuarter.dimension!, quarterPoint("2025-04-01T00:00:00")) };
    const may = { label: "May 2025", filter: { column: "ordered_at", operator: "_between", value: ["2025-05-01T00:00:00", "2025-05-31T23:59:59.999"] } };
    expect(drilledDefinition(byQuarter, [q2, may]).dimension).toEqual({ column: "ordered_at", grain: "day" });
    expect(drilledDefinition(byQuarter, [q2, may]).source.filter).toEqual({ and: [{ ordered_at: { _between: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] } }, { ordered_at: { _between: ["2025-05-01T00:00:00", "2025-05-31T23:59:59.999"] } }] });
    const up = drilledDefinition(byQuarter, [q2]);
    expect(up.dimension).toEqual({ column: "ordered_at", grain: "month" });
    expect(drilledDefinition(byQuarter, []).dimension).toEqual({ column: "ordered_at", grain: "quarter" });
    expect(drilledDefinition(byQuarter, []).source.filter).toBeUndefined();
  });

  it("keeps the chart's own filter and ANDs each step onto it", () => {
    const filtered = { ...byQuarter, source: { kind: "table" as const, table: "orders", filter: { status: { _eq: "shipped" } }, filterType: "TableFilterordersInput" } };
    const drilled = drilledDefinition(filtered, [{ label: "Q2 2025", filter: { column: "ordered_at", operator: "_between", value: ["2025-04-01", "2025-06-30"] } }]);
    expect(drilled.source.filter).toEqual({ and: [{ status: { _eq: "shipped" } }, { ordered_at: { _between: ["2025-04-01", "2025-06-30"] } }] });
  });

  it("expands every parent to the next level with no filter", () => {
    const drilled = drilledDefinition(byQuarter, [{ label: "", filter: null }]);
    expect(drilled.dimension).toEqual({ column: "ordered_at", grain: "month" });
    expect(drilled.source.filter).toBeUndefined();
  });

  it("stops at the last level", () => {
    expect(drillLevels(byQuarter)).toHaveLength(3);
    expect(canDrillDown(byQuarter, [])).toBe(true);
    expect(canDrillDown(byQuarter, [{ label: "", filter: null }, { label: "", filter: null }])).toBe(false);
    expect(currentLevel(byQuarter, [{ label: "", filter: null }, { label: "", filter: null }, { label: "", filter: null }])).toEqual({ column: "ordered_at", grain: "day" });
    expect(drillLevels({ ...byQuarter, chartType: "sankey", series: { column: "status" } })).toHaveLength(1);
  });

  it("drills a category to the value behind its label, in the column's scalar", () => {
    const category = { column: "category_id" };
    expect(pointFilter(category, { category: "Books", key: "7" }, { paramType: "Int" })).toEqual({ column: "category_id", operator: "_eq", value: 7 });
    expect(pointFilter(category, { category: "Books", key: "9007199254740993" }, { paramType: "BigInt" })).toEqual({ column: "category_id", operator: "_eq", value: "9007199254740993" });
    expect(pointFilter(category, { category: "(null)", key: null })).toEqual({ column: "category_id", operator: "_null", value: true });
    // A text "(null)" (no key: its label is its value) is that text, not NULL.
    expect(pointFilter({ column: "label" }, { category: "(null)" })).toEqual({ column: "label", operator: "_eq", value: "(null)" });
  });

  it("finds the drawn point a visual's click names", () => {
    const data = mapChartData([{ ordered_at: "2025-01-01T00:00:00", _count: 2 }, { ordered_at: "2025-04-01T00:00:00", _count: 4 }], byQuarter);
    expect(pointForDrill(data, { column: "ordered_at", operator: "_between", value: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] })?.category).toBe("Q2 2025");
    expect(pointForDrill({ kind: "cartesian", points: [{ category: "Ada", key: "7", values: {} }] }, { column: "c", operator: "_eq", value: "7" })?.category).toBe("Ada");
  });

  it("names the calendar levels below a grain", () => {
    expect(dateLevelsBelow({ column: "d", grain: "year" }).map((level) => level.grain)).toEqual(["quarter", "month", "day"]);
    expect(dateLevelsBelow({ column: "d", grain: "month" }).map((level) => level.grain)).toEqual(["day"]);
    expect(dateLevelsBelow({ column: "d" })).toEqual([]);
  });

  it("shows rows under every step, a finer period replacing its parent", () => {
    const path = [{ label: "Books", filter: { column: "category", operator: "_eq", value: "Books" } }, { label: "2025", filter: { column: "ordered_at", operator: "_between", value: ["2025-01-01", "2025-12-31"] } }];
    expect(drillThroughFilters(path, [{ column: "ordered_at", operator: "_between", value: ["2025-05-01", "2025-05-31"] }])).toEqual([
      { column: "category", operator: "_eq", value: "Books" },
      { column: "ordered_at", operator: "_between", value: ["2025-05-01", "2025-05-31"] },
    ]);
  });
});
