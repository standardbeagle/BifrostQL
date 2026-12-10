// @vitest-environment jsdom
import { describe, expect, it, vi } from "vitest";
import { ALL_AGGREGATE_CAPABILITIES, buildChartAggregateQuery, type ChartDefinitionV2 } from "./chart-model";
import { buildChartTotalsQuery, chartProblem, mapChartRows, readTotals, withTotals } from "./chart-run";
import { runChart } from "./ChartPane";

const base: ChartDefinitionV2 = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, dimension: { column: "region" }, measures: [{ op: "count" }], chartType: "bar" };

describe("chart run: series, totals and what each visual needs", () => {
  it("folds a stacked chart's rows into one point per category with a value per series", () => {
    const def: ChartDefinitionV2 = { ...base, chartType: "bar-stacked", series: { column: "status" } };
    const rows = [
      { region: "West", status: "open", _count: 2 }, { region: "West", status: "shipped", _count: 5 },
      { region: "East", status: "shipped", _count: 4 }, { region: "East", status: null, _count: 1 },
    ];
    const data = mapChartRows(rows, def);
    if (data.kind !== "cartesian") throw new Error("cartesian expected");
    expect(data.series).toEqual([{ key: "s0", label: "open", value: "open" }, { key: "s1", label: "shipped", value: "shipped" }, { key: "s2", label: "(null)", value: "(null)" }]);
    expect(data.points.map((point) => [point.category, point.values])).toEqual([["West", { s0: 2, s1: 5 }], ["East", { s1: 4, s2: 1 }]]);
  });

  it("names a stacked chart's series by its foreign key's label", () => {
    const def: ChartDefinitionV2 = { ...base, chartType: "bar-stacked", series: { column: "customer_id" } };
    const data = mapChartRows([{ region: "West", customer_id: 7, _count: 1 }], def, { customer_id: new Map([["7", "Ada Lovelace"]]) });
    expect(data.kind === "cartesian" && data.series).toEqual([{ key: "s0", label: "Ada Lovelace", value: "7" }]);
  });

  it("refuses a stacked chart past the group cap rather than drawing part of it", () => {
    const def: ChartDefinitionV2 = { ...base, chartType: "bar-stacked", series: { column: "status" } };
    const rows = Array.from({ length: 101 }, (_, index) => ({ region: `r${index}`, status: "a", _count: 1 }));
    expect(() => mapChartRows(rows, def)).toThrow(/at most 100 category and series pairs/);
  });

  it("asks for the grand totals in the chart's own document, over the same filter", () => {
    const def: ChartDefinitionV2 = { ...base, source: { kind: "table", table: "orders", filter: { region: { _eq: "West" } }, filterType: "TableFilterordersInput" }, measures: [{ op: "sum", column: "total", derived: { kind: "percent-of-total" } }] };
    const { query } = buildChartAggregateQuery(def, { capabilities: ALL_AGGREGATE_CAPABILITIES });
    expect(withTotals(query, def)).toBe(`${query.slice(0, -1)}_chartTotals: ordersAggregate(filter: $filter) { _sum { total } } }`);
    expect(readTotals({ _chartTotals: [{ _sum: { total: "1250.5" } }] }, def)).toEqual({ "sum:total": 1250.5 });
  });

  it("runs a KPI card with no dimension as one aggregate with no groupBy", async () => {
    const def: ChartDefinitionV2 = { ...base, dimension: undefined, chartType: "kpi", measures: [{ op: "countDistinct", column: "customer_id" }] };
    expect(chartProblem(def)).toBeNull();
    expect(buildChartTotalsQuery(def, ALL_AGGREGATE_CAPABILITIES).query).toBe("query ChartTotals { _chartTotals: ordersAggregate { _countDistinct { customer_id } } }");
    const query = vi.fn(async (text: string) => text.includes("ChartServerFeatures") ? { dateGrain: { enumValues: [{ name: "month" }] } } : { _chartTotals: [{ _countDistinct: { customer_id: 42 } }] });
    const data = await runChart({ query } as never, def, undefined);
    expect(data).toEqual({ kind: "cartesian", points: [], totals: { "countDistinct:customer_id": 42 } });
  });

  it("refuses a measure name that is not a GraphQL name in the totals", () => {
    expect(() => buildChartTotalsQuery({ ...base, chartType: "gauge", dimension: undefined, measures: [{ op: "sum", column: "x){" }] }, ALL_AGGREGATE_CAPABILITIES)).toThrow(/Invalid GraphQL chart measure/);
  });

  it("says what each visual still needs", () => {
    expect(chartProblem({ ...base, chartType: "scatter" })).toMatch(/second measure/);
    expect(chartProblem({ ...base, chartType: "scatter", measures: [{ op: "count" }, { op: "sum", column: "total" }] })).toBeNull();
    expect(chartProblem({ ...base, chartType: "bar-stacked" })).toMatch(/Split by/);
    expect(chartProblem({ ...base, chartType: "bar-stacked", series: { column: "region" } })).toMatch(/other than the dimension/);
    expect(chartProblem({ ...base, chartType: "bar", dimension: undefined })).toMatch(/Choose a dimension/);
  });
});
