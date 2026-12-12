import { describe, expect, it } from "vitest";
import { buildPivotTotalsQuery, cellColors, dataBar, keyOf, matrixScale, parsePivotTotals } from "./matrix-format";
import { groupKeyId } from "../lib/group-key";
import type { PivotDefinition, PivotPayload } from "./pivot-model";

const payload = (cells: Array<Record<string, unknown>>): Pick<PivotPayload, "rows" | "columns"> => ({ columns: ["Jan", "Feb"], rows: cells.map((c, i) => ({ region: `r${i}`, cells: c })) });
const definition: PivotDefinition = { kind: "bifrost.pivot", version: 1, source: { kind: "table", table: "orders" }, rowKeys: ["region", "rep"], pivotColumn: "month", valueColumn: "total", aggregate: "avg" };

describe("matrix formatting", () => {
  it("scales the body cells from the smallest to the largest value", () => {
    const scale = matrixScale(payload([{ Jan: 10, Feb: 30 }, { Jan: 50, Feb: null }]));
    expect(scale).toEqual({ min: 10, max: 50, diverging: false });
    expect(cellColors(10, scale)).toEqual({ background: "var(--chart-seq-1)", color: "var(--chart-seq-1-ink)" });
    expect(cellColors(50, scale)).toEqual({ background: "var(--chart-seq-5)", color: "var(--chart-seq-5-ink)" });
    expect(cellColors(null, scale)).toBeNull();
  });

  it("switches to the diverging scale when the values straddle 0", () => {
    const scale = matrixScale(payload([{ Jan: -40, Feb: 10 }, { Jan: 0, Feb: 40 }]));
    expect(scale?.diverging).toBe(true);
    expect(cellColors(-40, scale)?.background).toBe("var(--chart-div-neg-3)");
    expect(cellColors(0, scale)?.background).toBe("var(--chart-div-mid)");
    expect(cellColors(40, scale)?.background).toBe("var(--chart-div-pos-3)");
  });

  it("sizes data bars by their share of the largest magnitude", () => {
    const scale = matrixScale(payload([{ Jan: -25, Feb: 100 }]));
    expect(dataBar(100, scale)).toEqual({ width: 100, negative: false });
    expect(dataBar(-25, scale)).toEqual({ width: 25, negative: true });
  });
});

describe("matrix totals", () => {
  it("asks the server for row, column, subtotal and grand totals in one document, never summing cells", () => {
    const { query, variables } = buildPivotTotalsQuery(definition, { rows: 4, columns: 2, groups: 2 });
    expect(query).toBe("query PivotTotals { "
      + "_rowTotals: ordersAggregate(limit: 4, groupBy: [region, rep]) { region rep _avg { total } } "
      + "_columnTotals: ordersAggregate(limit: 3, groupBy: [month]) { month _avg { total } } "
      + "_grandTotal: ordersAggregate { _avg { total } } "
      + "_groupCells: ordersAggregate(limit: 5, groupBy: [region, month]) { region month _avg { total } } "
      + "_groupTotals: ordersAggregate(limit: 2, groupBy: [region]) { region _avg { total } } }");
    expect(variables).toEqual({});
  });

  it("counts the value column's non-null values, as the pivot's COUNT(value) does, within the pivot's filter", () => {
    const counted: PivotDefinition = { ...definition, rowKeys: ["region"], aggregate: "count", source: { kind: "table", table: "orders", filter: { status: { _eq: "open" } }, filterType: "TableFilterordersInput" } };
    const { query, variables } = buildPivotTotalsQuery(counted, { rows: 2, columns: 2, groups: 0 });
    expect(query.startsWith("query PivotTotals($filter: TableFilterordersInput) { _rowTotals: ordersAggregate(limit: 2, filter: $filter, groupBy: [region]) { region _count }")).toBe(true);
    expect(variables).toEqual({ filter: { and: [{ status: { _eq: "open" } }, { total: { _null: false } }] } });
  });

  it("refuses a name that is not a GraphQL name", () => {
    expect(() => buildPivotTotalsQuery({ ...definition, valueColumn: "x){" }, { rows: 1, columns: 1, groups: 0 })).toThrow(/Invalid GraphQL/);
  });

  it("reads each total from its aggregate: an average's total is the server's, not the cells' sum", () => {
    // Cells (averages) West/Ann: Jan 10, West/Bo: Jan 30. Their sum is 40; the
    // server's average over West's rows is 25.
    const totals = parsePivotTotals({
      _rowTotals: [{ region: "West", rep: "Ann", _avg: { total: 10 } }, { region: "West", rep: "Bo", _avg: { total: 30 } }],
      _columnTotals: [{ month: "Jan", _avg: { total: 25 } }, { month: null, _avg: { total: 7 } }],
      _grandTotal: [{ _avg: { total: 21.5 } }],
      _groupCells: [{ region: "West", month: "Jan", _avg: { total: 25 } }],
      _groupTotals: [{ region: "West", _avg: { total: 25 } }],
    }, definition);
    expect(totals.rows.get(keyOf({ region: "West", rep: "Bo" }, ["region", "rep"]))).toBe(30);
    expect(totals.columns.get(groupKeyId("Jan"))).toBe(25);
    expect(totals.columns.get(groupKeyId(null))).toBe(7);
    // The NULL column's total is not the text "(null)"'s.
    expect(totals.columns.get(groupKeyId("(null)"))).toBeUndefined();
    expect(totals.grand).toBe(21.5);
    expect(totals.groups?.get(groupKeyId("West"))).toEqual({ cells: new Map([[groupKeyId("Jan"), 25]]), total: 25 });
  });
});
