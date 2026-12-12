import { describe, expect, it } from "vitest";
import { buildSchema, parse, validate } from "graphql";
import { buildChartAggregateQuery, drillFilter, mapAggregateRows, mapChartData, mapSankeyData, MAX_CHART_CATEGORIES, measureKey, measureLabel, NULL_CATEGORY_LABEL, runAtTimeGrain, type ChartDefinition, type ChartDefinitionV1, type TimeGrain } from "./chart-model";
import { openChart, saveChart } from "./chart-store";

const definition = (chartType: ChartDefinition["chartType"] = "bar"): ChartDefinition => ({
  kind: "bifrost.chart", version: 1, chartType, source: { kind: "table", table: "orders", filterType: "TableFilterordersInput", filter: { status: { _eq: "paid" } } },
  dimensions: ["region"], measures: [{ op: "sum", column: "amount" }], limit: 100,
});
const groupedSqlFixture = [{ region: "north", _sum: { amount: 12 } }, { region: "south", _sum: { amount: 7 } }];

describe("chart aggregate model", () => {
  it.each(["bar", "line", "pie", "area"] as const)("maps server grouped values unchanged for %s", (chartType) => {
    // Equivalent SQL fixture: SELECT region, SUM(amount) FROM orders WHERE status='paid' GROUP BY region.
    expect(mapAggregateRows(groupedSqlFixture, definition(chartType)).map((p) => p.values["sum:amount"])).toEqual([12, 7]);
  });

  it("uses a server aggregate query and retains the active filter as a variable", () => {
    const result = buildChartAggregateQuery(definition());
    // TableSchemaGenerator declares aggregate(limit, offset, filter, groupBy). The
    // server row window would cut groups at 100 unasked, so the chart asks for
    // one past its category cap: the overflow guard needs to see the extra row.
    expect(result.query).toContain(`ordersAggregate(limit: ${MAX_CHART_CATEGORIES + 1}, filter: $filter, groupBy: [region]`);
    expect(result.query).not.toContain("paid");
    expect(result.variables).toEqual({ filter: { status: { _eq: "paid" } } });
  });

  it("validates its document against the server's grouped-aggregate argument contract", () => {
    // This mirrors TableSchemaGenerator: aggregate fields accept limit, offset,
    // filter and groupBy.
    const schema = buildSchema(`
      type Query { ordersAggregate(limit: Int, offset: Int, filter: TableFilterordersInput, groupBy: [ordersColumn!]): [ordersAggregate!]! }
      input TableFilterordersInput { status: StringFilter }
      input StringFilter { _eq: String }
      enum ordersColumn { region amount }
      type ordersAggregate { region: String, _sum: ordersAggregateFields, _count: Int! }
      type ordersAggregateFields { amount: Float }
    `);
    const { query } = buildChartAggregateQuery(definition());
    expect(validate(schema, parse(query)).map((error) => error.message)).toEqual([]);
  });

  it("does not accept user-supplied GraphQL identifiers", () => {
    const unsafe = definition(); unsafe.source.table = "orders) { evil";
    expect(() => buildChartAggregateQuery(unsafe)).toThrow("Invalid chart definition");
  });

  it("labels null and empty-string categories apart, keeping each one's value", () => {
    const values = mapAggregateRows([{ region: null, _sum: { amount: 1 } }, { region: "", _sum: { amount: 2 } }], definition());
    expect(values.map((v) => v.category)).toEqual([NULL_CATEGORY_LABEL, "(empty)"]);
    expect(values.map((v) => v.key)).toEqual([null, ""]);
  });

  it("guards high-cardinality aggregates before rendering", () => {
    const rows = Array.from({ length: MAX_CHART_CATEGORIES + 1 }, (_, i) => ({ region: String(i), _sum: { amount: 1 } }));
    expect(() => mapAggregateRows(rows, definition())).toThrow("Too many categories");
  });

  const sankeyDefinition = (): ChartDefinitionV1 => ({
    kind: "bifrost.chart", version: 1, chartType: "sankey", source: { kind: "table", table: "search_conversions" },
    dimensions: ["searched_category", "purchased_category"], measures: [{ op: "count" }], limit: 100,
  });
  const flowFixture = [
    { searched_category: "Electronics", purchased_category: "Electronics", _count: 60 },
    { searched_category: "Electronics", purchased_category: "Books", _count: 13 },
    { searched_category: "Books", purchased_category: null, _count: 33 },
  ];

  it("groups a sankey by BOTH dimensions and selects both", () => {
    const { query } = buildChartAggregateQuery(sankeyDefinition());
    expect(query).toContain("groupBy: [searched_category, purchased_category]");
    expect(query).toContain("searched_category purchased_category _count");
  });

  it("rejects a sankey without two distinct dimensions", () => {
    const one = sankeyDefinition(); one.dimensions = ["searched_category"];
    expect(() => buildChartAggregateQuery(one)).toThrow("source and a target dimension");
    const same = sankeyDefinition(); same.dimensions = ["searched_category", "searched_category"];
    expect(() => buildChartAggregateQuery(same)).toThrow("two different sankey dimensions");
  });

  it("keeps a non-sankey chart single-dimension even when extra dimensions are stored", () => {
    // A saved sankey switched to a bar chart must degrade cleanly, not smuggle
    // the second dimension into groupBy.
    const bar = sankeyDefinition(); bar.chartType = "bar";
    expect(buildChartAggregateQuery(bar).query).toContain("groupBy: [searched_category]");
  });

  it("maps flows to indexed links with SEPARATE source and target nodes for a shared name", () => {
    const { nodes, links } = mapSankeyData(flowFixture, sankeyDefinition());
    // "Electronics" appears on BOTH sides: collapsing it into one node would
    // draw a cycle a sankey cannot lay out.
    expect(nodes.filter((n) => n.name === "Electronics")).toHaveLength(2);
    expect(nodes.map((n) => n.name)).toContain(NULL_CATEGORY_LABEL);
    expect(links).toHaveLength(3);
    for (const link of links) {
      expect(nodes[link.source]).toBeDefined();
      expect(nodes[link.target]).toBeDefined();
      expect(link.source).not.toBe(link.target);
    }
    expect(links[0].value).toBe(60);
  });

  // T-02's sibling: a sankey between foreign keys drew its nodes as ids.
  it("names labelled sankey nodes by label, keeps each value its own node, and keeps the value as the key", () => {
    const rows = [
      { searched_category: 1, purchased_category: 2, _count: 4 },
      { searched_category: 3, purchased_category: 2, _count: 2 },
    ];
    const labels = { searched_category: new Map([["1", "Books (#1)"], ["3", "Books (#3)"]]), purchased_category: new Map([["2", "Toys"]]) };
    const { nodes, links } = mapSankeyData(rows, sankeyDefinition(), labels);
    expect(nodes).toEqual([{ name: "Books (#1)", key: "1" }, { name: "Toys", key: "2" }, { name: "Books (#3)", key: "3" }]);
    expect(links.map((link) => [link.source, link.target])).toEqual([[0, 1], [2, 1]]);
  });

  it("drops null and non-positive flow values instead of rendering them", () => {
    const rows = [
      { searched_category: "A", purchased_category: "B", _count: 5 },
      { searched_category: "A", purchased_category: "C", _count: 0 },
      { searched_category: "A", purchased_category: "D", _count: null },
    ];
    expect(mapSankeyData(rows, sankeyDefinition()).links).toHaveLength(1);
  });

  it("guards high-cardinality flows before rendering", () => {
    const rows = Array.from({ length: MAX_CHART_CATEGORIES + 1 }, (_, i) => ({ searched_category: String(i), purchased_category: "x", _count: 1 }));
    expect(() => mapSankeyData(rows, sankeyDefinition())).toThrow("Too many flows");
  });

  it("drills a category to _eq and the null node to _null, never to the label text", () => {
    expect(drillFilter("status", "open")).toEqual({ column: "status", operator: "_eq", value: "open" });
    // NULL drills by the key (null), never by its label: a text "(null)" is that text.
    expect(drillFilter("status", null)).toEqual({ column: "status", operator: "_null", value: true });
    expect(drillFilter("status", NULL_CATEGORY_LABEL)).toEqual({ column: "status", operator: "_eq", value: "(null)" });
    expect(drillFilter("status", "")).toEqual({ column: "status", operator: "_eq", value: "" });
  });

  it("routes each chart type to its mapped shape through mapChartData", () => {
    expect(mapChartData(flowFixture, sankeyDefinition()).kind).toBe("sankey");
    expect(mapChartData(groupedSqlFixture, definition()).kind).toBe("cartesian");
  });

  it("saves charts as query saved objects and reloads an identical definition", async () => {
    const put = async (value: any) => ({ ...value, version: 1 });
    const stored = await saveChart({ put } as any, { id: "chart-1", name: "Revenue", definition: definition(), version: 0 });
    expect(stored.type).toBe("query");
    // Nothing in it needs v2, so it is stored as v1 (an older build still opens it) and opened as v2.
    expect(stored.definition).toEqual(definition());
    expect(openChart(stored)).toEqual({ kind: "bifrost.chart", version: 2, chartType: "bar", source: definition().source, dimension: { column: "region" }, measures: [{ op: "sum", column: "amount" }] });
  });
});

// Sibling of R1-08: the legend and tooltip named a series by its data key
// ("sum:total"), as the report printed "_count.count".
describe("measureLabel", () => {
  it("names a measure for a reader and keeps the data key separate", () => {
    expect(measureLabel({ op: "count" })).toBe("Count");
    expect(measureLabel({ op: "sum", column: "total" })).toBe("Sum of Total");
    expect(measureLabel({ op: "avg", column: "price" })).toBe("Average of Price");
    expect(measureKey({ op: "sum", column: "total" })).toBe("sum:total");
  });
});

// R2-13: a chart on a timestamp drew one height-1 bar per instant under a raw
// ISO label ("2025-01-09T11:00:00").
describe("time dimensions", () => {
  const timed = (measures: ChartDefinition["measures"], dimension = "happened_at"): ChartDefinition => ({
    kind: "bifrost.chart", version: 1, chartType: "bar", source: { kind: "table", table: "audit_log" },
    dimensions: [dimension], measures, limit: 100,
  });
  const day = (d: number) => new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeZone: "UTC" }).format(new Date(Date.UTC(2025, 0, d)));
  const isoLabel = /\d{4}-\d\d-\d\d/;

  it("buckets instants into readable periods, adding counts and sums, keeping min and max", () => {
    const rows = [
      { happened_at: "2025-01-02T07:00:00", _count: 1, _sum: { amount: 5 }, _max: { amount: 5 } },
      { happened_at: "2025-01-01T00:00:00", _count: 1, _sum: { amount: 2 }, _max: { amount: 2 } },
      { happened_at: "2025-01-01T07:00:00", _count: 1, _sum: { amount: 3 }, _max: { amount: 3 } },
      { happened_at: "2025-01-01T14:00:00", _count: 1, _sum: { amount: 4 }, _max: { amount: 4 } },
      { happened_at: null, _count: 2, _sum: { amount: 1 }, _max: { amount: 1 } },
    ];
    const points = mapAggregateRows(rows, timed([{ op: "count" }, { op: "sum", column: "amount" }, { op: "max", column: "amount" }]));
    expect(points.map((p) => p.category)).toEqual([day(1), day(2), NULL_CATEGORY_LABEL]);
    expect(points[0].values).toEqual({ count: 3, "sum:amount": 9, "max:amount": 4 });
    expect(points[1].values).toEqual({ count: 1, "sum:amount": 5, "max:amount": 5 });
    expect(points.some((p) => isoLabel.test(p.category))).toBe(false);
    // A bucket drills to the period it covers, in the value's own form.
    expect(points[0].range).toEqual(["2025-01-01T00:00:00", "2025-01-01T23:59:59.999"]);
    expect(drillFilter("happened_at", points[0].category, points[0].range)).toEqual({ column: "happened_at", operator: "_between", value: ["2025-01-01T00:00:00", "2025-01-01T23:59:59.999"] });
    expect(points[2].range).toBeUndefined();
  });

  it("keeps a space-separated value's separator, and picks hours, months or years by the spread", () => {
    const hours = mapAggregateRows([{ t: "2025-03-04 09:15:00", _count: 1 }, { t: "2025-03-04 09:45:00", _count: 2 }, { t: "2025-03-04 11:00:00", _count: 1 }], timed([{ op: "count" }], "t"));
    expect(hours.map((p) => p.values.count)).toEqual([3, 1]);
    expect(hours[0].range).toEqual(["2025-03-04 09:00:00", "2025-03-04 09:59:59.999"]);
    const months = mapAggregateRows([{ t: "2025-01-05", _count: 1 }, { t: "2025-01-20", _count: 1 }, { t: "2025-06-01", _count: 4 }], timed([{ op: "count" }], "t"));
    expect(months.map((p) => p.values.count)).toEqual([2, 4]);
    expect(months[0].range).toEqual(["2025-01-01", "2025-01-31"]);
    const years = mapAggregateRows([{ t: "2019-05-05", _count: 1 }, { t: "2025-01-20", _count: 1 }], timed([{ op: "count" }], "t"));
    expect(years.map((p) => p.category)).toEqual(["2019", "2025"]);
  });

  it("cannot merge averages, so it keeps a point per instant with a date label", () => {
    const points = mapAggregateRows([{ happened_at: "2025-01-01T07:00:00", _avg: { amount: 2 } }, { happened_at: "2025-01-01T09:00:00", _avg: { amount: 4 } }], timed([{ op: "avg", column: "amount" }]));
    expect(points.map((p) => p.values["avg:amount"])).toEqual([2, 4]);
    expect(points.every((p) => !isoLabel.test(p.category) && p.category.length > 0)).toBe(true);
    expect(new Set(points.map((p) => p.category)).size).toBe(2);
    expect(points[0].range).toEqual(["2025-01-01T07:00:00", "2025-01-01T07:00:00"]);
  });

  it("leaves a dimension alone when any value is not a date", () => {
    const points = mapAggregateRows([{ code: "2025-01-01", _count: 1 }, { code: "A-7", _count: 1 }], timed([{ op: "count" }], "code"));
    expect(points.map((p) => p.category)).toEqual(["2025-01-01", "A-7"]);
    expect(points.every((p) => p.range === undefined)).toBe(true);
  });
});

// A chart over a timestamp grouped by each instant, so past 100 distinct
// instants it failed with "Too many categories" before it could bucket them.
// A date dimension is now bucketed by the server (groupByGrain).
describe("server time grains", () => {
  const timed: ChartDefinition = {
    kind: "bifrost.chart", version: 1, chartType: "line", source: { kind: "table", table: "orders" },
    dimensions: ["placed_at"], measures: [{ op: "count" }, { op: "sum", column: "amount" }], limit: 100,
  };

  it("asks the server for the grain instead of each instant, and the query validates against the aggregate SDL", () => {
    // Mirrors TableSchemaGenerator: groupByGrain names the table's date-column enum and the shared DateGrain enum.
    const schema = buildSchema(`
      type Query { ordersAggregate(limit: Int, offset: Int, groupBy: [ordersEnum!], groupByGrain: [orders_groupByGrain!]): [orders_aggregate!]! }
      enum ordersEnum { placed_at amount }
      enum orders_dateColumnEnum { placed_at }
      enum DateGrain { year quarter month week day hour }
      input orders_groupByGrain { column: orders_dateColumnEnum!, grain: DateGrain! }
      type orders_aggregate { placed_at: String, _count: Int!, _sum: orders_aggregateFields }
      type orders_aggregateFields { amount: Float }
    `);
    const { query } = buildChartAggregateQuery(timed, { grain: "month" });
    expect(query).toContain("groupByGrain: [{ column: placed_at, grain: month }]");
    expect(query).not.toContain("groupBy:");
    expect(query).toContain(`limit: ${MAX_CHART_CATEGORIES + 1}`);
    expect(validate(schema, parse(query)).map((error) => error.message)).toEqual([]);
    // Without a grain the chart still groups by the column itself.
    expect(buildChartAggregateQuery(timed).query).toContain("groupBy: [placed_at]");
  });

  it("refuses a grain that is not one of the fixed set", () => {
    expect(() => buildChartAggregateQuery(timed, { grain: "month){ evil" as TimeGrain })).toThrow("Invalid chart time grain");
  });

  it("labels each server bucket as its period and drills to the whole period, for date-time and date columns", () => {
    const months = mapAggregateRows([
      { placed_at: "2025-04-01T00:00:00", _count: 3, _sum: { amount: 30 } },
      { placed_at: "2025-02-01T00:00:00", _count: 1, _sum: { amount: 5 } },
      { placed_at: null, _count: 2, _sum: { amount: 1 } },
    ], timed, undefined, "month");
    const month = (m: number) => new Intl.DateTimeFormat(undefined, { month: "short", year: "numeric", timeZone: "UTC" }).format(new Date(Date.UTC(2025, m - 1, 1)));
    expect(months.map((p) => p.category)).toEqual([month(2), month(4), NULL_CATEGORY_LABEL]);
    expect(months[1].values).toEqual({ count: 3, "sum:amount": 30 });
    expect(months[1].range).toEqual(["2025-04-01T00:00:00", "2025-04-30T23:59:59.999"]);
    const dates = mapAggregateRows([{ placed_at: "2024-01-01", _count: 1 }], timed, undefined, "year");
    expect(dates[0]).toMatchObject({ category: "2024", range: ["2024-01-01", "2024-12-31"] });
  });

  const server = (byGrain: Partial<Record<TimeGrain, Record<string, unknown>[]>>) => {
    const asked: TimeGrain[] = [];
    const run = async (grain: TimeGrain) => { asked.push(grain); return byGrain[grain] ?? []; };
    return { asked, run };
  };
  const at = (...values: string[]) => values.map((placed_at) => ({ placed_at, _count: 1 }));

  it("keeps years when the data spans more than three years, after one query", async () => {
    const { asked, run } = server({ year: at("2019-01-01T00:00:00", "2025-01-01T00:00:00") });
    expect((await runAtTimeGrain("placed_at", run)).grain).toBe("year");
    expect(asked).toEqual(["year"]);
  });

  it("charts months when the data spans more than two months", async () => {
    const { asked, run } = server({ year: at("2024-01-01T00:00:00", "2025-01-01T00:00:00"), month: at("2024-11-01T00:00:00", "2025-03-01T00:00:00") });
    const chosen = await runAtTimeGrain("placed_at", run);
    expect(chosen.grain).toBe("month");
    expect(chosen.rows).toEqual(at("2024-11-01T00:00:00", "2025-03-01T00:00:00"));
    expect(asked).toEqual(["year", "month"]);
  });

  it("charts days within two months, and hours within one day of a date-time column", async () => {
    const days = server({ year: at("2025-01-01T00:00:00"), month: at("2025-01-01T00:00:00"), day: at("2025-01-03T00:00:00", "2025-01-20T00:00:00") });
    expect((await runAtTimeGrain("placed_at", days.run)).grain).toBe("day");
    expect(days.asked).toEqual(["year", "month", "day"]);
    const hours = server({ year: at("2025-01-01T00:00:00"), month: at("2025-01-01T00:00:00"), day: at("2025-01-03T00:00:00"), hour: at("2025-01-03T09:00:00", "2025-01-03T11:00:00") });
    expect((await runAtTimeGrain("placed_at", hours.run)).grain).toBe("hour");
    // A date column has no hours: one day stays a day.
    const dateOnly = server({ year: at("2025-01-01"), month: at("2025-01-01"), day: at("2025-01-03") });
    expect((await runAtTimeGrain("placed_at", dateOnly.run)).grain).toBe("day");
    expect(dateOnly.asked).not.toContain("hour");
  });

  it("stays at months when the days would pass the category cap", async () => {
    const manyDays = Array.from({ length: MAX_CHART_CATEGORIES + 1 }, (_, i) => new Date(Date.UTC(2025, 0, 1 + (i % 59))).toISOString().slice(0, 19));
    const { asked, run } = server({ year: at("2025-01-01T00:00:00"), month: at("2025-01-01T00:00:00", "2025-02-01T00:00:00"), day: at(...manyDays) });
    const chosen = await runAtTimeGrain("placed_at", run);
    expect(chosen.grain).toBe("month");
    expect(chosen.rows).toHaveLength(2);
    expect(asked).toEqual(["year", "month", "day"]);
  });
});
