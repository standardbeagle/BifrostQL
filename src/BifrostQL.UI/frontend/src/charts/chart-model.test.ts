import { describe, expect, it } from "vitest";
import { buildSchema, parse, validate } from "graphql";
import { buildChartAggregateQuery, drillFilter, mapAggregateRows, mapChartData, mapSankeyData, MAX_CHART_CATEGORIES, measureKey, measureLabel, NULL_CATEGORY_LABEL, type ChartDefinition } from "./chart-model";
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

  it("labels null categories explicitly and preserves empty-string categories", () => {
    const values = mapAggregateRows([{ region: null, _sum: { amount: 1 } }, { region: "", _sum: { amount: 2 } }], definition());
    expect(values.map((v) => v.category)).toEqual([NULL_CATEGORY_LABEL, ""]);
  });

  it("guards high-cardinality aggregates before rendering", () => {
    const rows = Array.from({ length: MAX_CHART_CATEGORIES + 1 }, (_, i) => ({ region: String(i), _sum: { amount: 1 } }));
    expect(() => mapAggregateRows(rows, definition())).toThrow("Too many categories");
  });

  const sankeyDefinition = (): ChartDefinition => ({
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
    // "(null)" is a LABEL for SQL NULL — drilling it as _eq would match rows
    // whose text literally equals the label.
    expect(drillFilter("status", NULL_CATEGORY_LABEL)).toEqual({ column: "status", operator: "_null", value: true });
  });

  it("routes each chart type to its mapped shape through mapChartData", () => {
    expect(mapChartData(flowFixture, sankeyDefinition()).kind).toBe("sankey");
    expect(mapChartData(groupedSqlFixture, definition()).kind).toBe("cartesian");
  });

  it("saves charts as query saved objects and reloads an identical definition", async () => {
    const put = async (value: any) => ({ ...value, version: 1 });
    const stored = await saveChart({ put } as any, { id: "chart-1", name: "Revenue", definition: definition(), version: 0 });
    expect(stored.type).toBe("query");
    expect(openChart(stored)).toEqual(definition());
  });
});

// Sibling of R1-08: the legend and tooltip named a series by its data key
// ("sum:total"), as the report printed "_count.count".
describe("measureLabel", () => {
  it("names a measure for a reader and keeps the data key separate", () => {
    expect(measureLabel({ op: "count" })).toBe("Count");
    expect(measureLabel({ op: "sum", column: "total" })).toBe("Sum of total");
    expect(measureLabel({ op: "avg", column: "price" })).toBe("Average of price");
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
