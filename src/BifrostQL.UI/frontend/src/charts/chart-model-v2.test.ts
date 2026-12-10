import { describe, expect, it, vi } from "vitest";
import { buildSchema, parse, validate } from "graphql";
import {
  aggregateCapabilitiesFor, AGGREGATE_CAPABILITIES_QUERY, ALL_AGGREGATE_CAPABILITIES, buildChartAggregateQuery, chartCapabilityProblem, chartDefinitionProblem, chartGroupFields,
  drillFilter, mapChartData, NO_AGGREGATE_CAPABILITIES, parseAggregateCapabilities, parseChartDefinition, storedChartDefinition,
  type ChartDefinitionV1, type ChartDefinitionV2,
} from "./chart-model";

// The aggregate SDL as TableSchemaGenerator emits it with date grains, measure
// ordering and distinct counts (site/.../graphql-sample-schema.md).
const schema = buildSchema(`
  type Query { ordersAggregate(limit: Int, offset: Int, filter: TableFilterordersInput, groupBy: [ordersEnum!], groupByGrain: [orders_groupByGrain!], orderBy: [orders_aggregateOrder!]): [orders_aggregate!]! }
  enum ordersEnum { placed_at amount region customer_id }
  enum orders_dateColumnEnum { placed_at }
  enum DateGrain { year quarter month week day hour }
  enum AggregateMeasure { count countDistinct sum avg min max }
  enum AggregateDirection { asc desc }
  input orders_groupByGrain { column: orders_dateColumnEnum!, grain: DateGrain! }
  input orders_aggregateOrder { measure: AggregateMeasure!, column: ordersEnum, direction: AggregateDirection! = asc }
  input TableFilterordersInput { status: StringFilter }
  input StringFilter { _eq: String }
  type orders_aggregate { placed_at: String, region: String, _count: Int!, _sum: orders_aggregateFields, _countDistinct: orders_countDistinctFields }
  type orders_aggregateFields { amount: Float }
  type orders_countDistinctFields { customer_id: Int, region: Int }
`);
const errors = (query: string) => validate(schema, parse(query)).map((error) => error.message);

const barV1: ChartDefinitionV1 = {
  kind: "bifrost.chart", version: 1, chartType: "bar", source: { kind: "table", table: "orders", filterType: "TableFilterordersInput", filter: { status: { _eq: "paid" } } },
  dimensions: ["region"], measures: [{ op: "sum", column: "amount" }], limit: 100,
};
const sankeyV1: ChartDefinitionV1 = {
  kind: "bifrost.chart", version: 1, chartType: "sankey", source: { kind: "table", table: "search_conversions" },
  dimensions: ["searched_category", "purchased_category"], measures: [{ op: "count" }], limit: 100,
};
const v2 = (patch: Partial<ChartDefinitionV2> = {}): ChartDefinitionV2 => ({
  kind: "bifrost.chart", version: 2, chartType: "bar", source: { kind: "table", table: "orders" },
  dimension: { column: "placed_at", grain: "quarter" }, measures: [{ op: "sum", column: "amount" }], ...patch,
});

describe("chart definition v2", () => {
  it("reads a saved v1 bar and sankey as v2, and builds the same query text v1 built", () => {
    expect(parseChartDefinition(barV1)).toEqual({ kind: "bifrost.chart", version: 2, chartType: "bar", source: barV1.source, dimension: { column: "region" }, measures: barV1.measures });
    expect(parseChartDefinition(sankeyV1)).toMatchObject({ dimension: { column: "searched_category" }, series: { column: "purchased_category" } });
    // The text main built before v2, byte for byte.
    expect(buildChartAggregateQuery(barV1).query).toBe("query ChartAggregate($filter: TableFilterordersInput) { ordersAggregate(limit: 101, filter: $filter, groupBy: [region]) { region _sum { amount } } }");
    expect(buildChartAggregateQuery(sankeyV1).query).toBe("query ChartAggregate { search_conversionsAggregate(limit: 101, groupBy: [searched_category, purchased_category]) { searched_category purchased_category _count } }");
    // The upgraded definition builds the identical text.
    expect(buildChartAggregateQuery(parseChartDefinition(barV1)!).query).toBe(buildChartAggregateQuery(barV1).query);
  });

  it("builds groupByGrain, orderBy and _countDistinct, and the document validates against the aggregate SDL", () => {
    const definition = v2({
      measures: [{ op: "sum", column: "amount" }, { op: "countDistinct", column: "customer_id" }],
      orderBy: { measure: 1, direction: "desc" }, topN: 5,
    });
    const { query } = buildChartAggregateQuery(definition, { capabilities: ALL_AGGREGATE_CAPABILITIES });
    expect(query).toBe("query ChartAggregate { ordersAggregate(limit: 6, groupByGrain: [{ column: placed_at, grain: quarter }], orderBy: [{ measure: countDistinct, column: customer_id, direction: desc }]) { placed_at _sum { amount } _countDistinct { customer_id } } }");
    expect(errors(query)).toEqual([]);
    // A count order has no column; a plain and a grained field group side by side.
    const counted = buildChartAggregateQuery(v2({ chartType: "bar-stacked", series: { column: "region" }, measures: [{ op: "count" }], orderBy: { measure: 0, direction: "asc" } }), { capabilities: ALL_AGGREGATE_CAPABILITIES }).query;
    expect(counted).toContain("groupBy: [region], groupByGrain: [{ column: placed_at, grain: quarter }], orderBy: [{ measure: count, direction: asc }]");
    expect(errors(counted)).toEqual([]);
  });

  it.each([
    ["a dimension", v2({ dimension: { column: "x){" } })],
    ["a series", v2({ chartType: "sankey", series: { column: "region) { evil" } })],
    ["a measure column", v2({ measures: [{ op: "countDistinct", column: "a b" }] })],
    ["a grain", v2({ dimension: { column: "placed_at", grain: "month){" as never } })],
    ["an order index", v2({ orderBy: { measure: 3, direction: "desc" } })],
    ["an order direction", v2({ orderBy: { measure: 0, direction: "desc) {" as never } })],
    ["a top N past the cap", v2({ orderBy: { measure: 0, direction: "desc" }, topN: 101 })],
  ])("refuses an injected or out-of-range %s", (_, definition) => {
    expect(parseChartDefinition(definition)).toBeNull();
    expect(() => buildChartAggregateQuery(definition, { capabilities: ALL_AGGREGATE_CAPABILITIES })).toThrow("Invalid chart definition");
  });

  it("refuses a capability the server lacks, naming it, and a v1 server gets v1 queries only", () => {
    expect(() => buildChartAggregateQuery(v2())).toThrow("This server can't group dates by quarter.");
    expect(() => buildChartAggregateQuery(v2({ dimension: { column: "region" }, orderBy: { measure: 0, direction: "desc" } }))).toThrow("can't order groups by a measure");
    expect(() => buildChartAggregateQuery(v2({ dimension: { column: "region" }, measures: [{ op: "countDistinct", column: "customer_id" }] }))).toThrow("can't count distinct values");
    // A server offering some grains refuses only the others.
    const monthsOnly = { ...ALL_AGGREGATE_CAPABILITIES, dateGrains: ["month"] as const };
    expect(chartCapabilityProblem(v2({ dimension: { column: "placed_at", grain: "month" } }), monthsOnly)).toBeNull();
    expect(chartCapabilityProblem(v2(), monthsOnly)).toBe("This server can't group dates by quarter.");
  });

  it("asks for a top N plus one group, draws N and reports the cut", () => {
    const definition = v2({ dimension: { column: "region" }, orderBy: { measure: 0, direction: "desc" }, topN: 2 });
    expect(chartDefinitionProblem({ ...definition, orderBy: undefined })).toBe("Choose the measure to rank the top groups by.");
    const rows = [{ region: "west", _sum: { amount: 90 } }, { region: "north", _sum: { amount: 40 } }, { region: "east", _sum: { amount: 10 } }];
    const data = mapChartData(rows, definition);
    expect(data).toEqual({ kind: "cartesian", truncated: true, points: [{ category: "west", values: { "sum:amount": 90 } }, { category: "north", values: { "sum:amount": 40 } }] });
    expect(mapChartData(rows.slice(0, 2), definition)).toMatchObject({ truncated: false });
  });

  it("names a server quarter and ISO week by its period and drills to all of it", () => {
    const quarters = mapChartData([
      { placed_at: "2025-04-01T00:00:00", _sum: { amount: 7 } },
      { placed_at: "2024-10-01T00:00:00", _sum: { amount: 3 } },
      { placed_at: null, _sum: { amount: 1 } },
    ], v2());
    expect(quarters.kind === "cartesian" && quarters.points.map((point) => [point.category, point.range])).toEqual([
      ["Q4 2024", ["2024-10-01T00:00:00", "2024-12-31T23:59:59.999"]],
      ["Q2 2025", ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"]],
      ["(null)", undefined],
    ]);
    const q2 = quarters.kind === "cartesian" ? quarters.points[1] : undefined;
    expect(drillFilter("placed_at", q2!.category, q2!.range)).toEqual({ column: "placed_at", operator: "_between", value: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] });
    // A date column (no time) drills to dates. 2024-12-30 is the Monday of ISO week 1 of 2025.
    const weeks = mapChartData([{ placed_at: "2024-12-30", _sum: { amount: 2 } }], v2({ dimension: { column: "placed_at", grain: "week" } }));
    const monday = new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeZone: "UTC" }).format(new Date(Date.UTC(2024, 11, 30)));
    expect(weeks.kind === "cartesian" && weeks.points[0]).toMatchObject({ category: `Week of ${monday}`, range: ["2024-12-30", "2025-01-05"] });
  });

  it("keeps a measure order instead of re-sorting by time", () => {
    const data = mapChartData([{ placed_at: "2025-04-01", _sum: { amount: 9 } }, { placed_at: "2024-01-01", _sum: { amount: 1 } }], v2({ dimension: { column: "placed_at", grain: "year" }, orderBy: { measure: 0, direction: "desc" } }));
    expect(data.kind === "cartesian" && data.points.map((point) => point.category)).toEqual(["2025", "2024"]);
  });

  it("stores a chart as v1 while it needs nothing newer, and as v2 once it does", () => {
    expect(storedChartDefinition(parseChartDefinition(sankeyV1)!)).toEqual(sankeyV1);
    expect(storedChartDefinition(v2())).toEqual(v2());
    expect(storedChartDefinition(v2({ dimension: { column: "region" }, chartType: "treemap" }))).toMatchObject({ version: 2 });
    expect(storedChartDefinition(v2({ dimension: { column: "region" }, measures: [{ op: "countDistinct", column: "customer_id" }] }))).toMatchObject({ version: 2 });
    // A stacked chart's series is a grouping; a plain bar's stored series is kept but not grouped by.
    expect(chartGroupFields(v2({ dimension: { column: "region" }, series: { column: "customer_id" } })).map((field) => field.column)).toEqual(["region"]);
    expect(chartGroupFields(v2({ chartType: "bar-stacked", dimension: { column: "region" }, series: { column: "customer_id" } })).map((field) => field.column)).toEqual(["region", "customer_id"]);
  });
});

describe("aggregate capabilities", () => {
  it("reads the DateGrain enum as the server's answer, and its absence as none", () => {
    expect(parseAggregateCapabilities({ dateGrain: { enumValues: [{ name: "year" }, { name: "month" }, { name: "fortnight" }] } })).toEqual({ dateGrains: ["year", "month"], orderBy: true, countDistinct: true });
    expect(parseAggregateCapabilities({ dateGrain: null })).toEqual(NO_AGGREGATE_CAPABILITIES);
    expect(parseAggregateCapabilities(undefined)).toEqual(NO_AGGREGATE_CAPABILITIES);
  });

  it("asks once per fetcher, and asks again after a failed probe", async () => {
    const query = vi.fn().mockResolvedValue({ dateGrain: { enumValues: [{ name: "day" }] } });
    const fetcher = { query };
    expect((await aggregateCapabilitiesFor(fetcher)).dateGrains).toEqual(["day"]);
    await aggregateCapabilitiesFor(fetcher);
    expect(query).toHaveBeenCalledTimes(1);
    expect(query).toHaveBeenCalledWith(AGGREGATE_CAPABILITIES_QUERY);
    // The probe never names "Aggregate": panes count their aggregate queries by that word.
    expect(AGGREGATE_CAPABILITIES_QUERY).not.toContain("Aggregate");
    const flaky = { query: vi.fn().mockRejectedValueOnce(new Error("offline")).mockResolvedValue({ dateGrain: { enumValues: [{ name: "year" }] } }) };
    expect(await aggregateCapabilitiesFor(flaky)).toEqual(NO_AGGREGATE_CAPABILITIES);
    expect((await aggregateCapabilitiesFor(flaky)).dateGrains).toEqual(["year"]);
  });
});
