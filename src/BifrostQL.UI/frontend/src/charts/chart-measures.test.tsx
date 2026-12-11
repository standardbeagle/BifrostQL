// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ChartPane, measureOpAllowed, nonNumericMeasureProblem, readableChartError, runChart } from "./ChartPane";
import { ChartDataTable } from "./ChartDataTable";
import { toPaneTables } from "../lib/pane-schema";
import type { ChartDefinition } from "./chart-model";

vi.mock("recharts", () => {
  const Box = ({ children }: { children?: React.ReactNode }) => <div>{children}</div>;
  return { Area: Box, AreaChart: Box, Bar: Box, BarChart: Box, CartesianGrid: Box, Cell: Box, ComposedChart: Box, Legend: Box, Line: Box, LineChart: Box, Pie: Box, PieChart: Box, ReferenceLine: Box, ResponsiveContainer: Box, Sankey: Box, Scatter: Box, ScatterChart: Box, Tooltip: Box, XAxis: Box, YAxis: Box, ZAxis: Box };
});

afterEach(cleanup);

const wire = [{ schema: "dbo", dbName: "sales_order", graphQlName: "sales_order", primaryKeys: ["id"], columns: [
  { dbName: "id", graphQlName: "id", paramType: "Int!", dbType: "int", isPrimaryKey: true },
  { dbName: "status", graphQlName: "status", paramType: "String", dbType: "nvarchar" },
  // A label the schema sets, unlike the humanized name ("Order Total"), so a chart that ignores the labels shows.
  { dbName: "order_total", graphQlName: "order_total", paramType: "Decimal", dbType: "money", metadata: [{ key: "label", value: "Amount due" }] },
  { dbName: "customer_id", graphQlName: "customer_id", paramType: "Int", dbType: "int" },
] }];
const [orders] = toPaneTables(wire);
const column = (name: string) => orders.columns.find((item) => item.graphQlName === name)!;
const byStatus = (op: "sum" | "avg" | "count", measured?: string): ChartDefinition =>
  ({ kind: "bifrost.chart", version: 1, source: { kind: "table", table: "sales_order" }, dimensions: ["status"], measures: [measured ? { op, column: measured } : { op }], chartType: "bar" }) as ChartDefinition;

// H-43: Sum and Average offered every column, and summing Status showed the
// server's "Cannot query field 'status' on type 'sales_order_aggregateFields'".
describe("numeric measures", () => {
  it("sums and averages numbers only, and counts anything", () => {
    for (const op of ["sum", "avg", "min", "max"] as const) {
      expect(measureOpAllowed(op, column("status"))).toBe(false);
      expect(measureOpAllowed(op, column("order_total"))).toBe(true);
      expect(measureOpAllowed(op, column("id"))).toBe(true);
    }
    expect(measureOpAllowed("count", column("status"))).toBe(true);
    expect(measureOpAllowed("countDistinct", column("status"))).toBe(true);
  });

  it("offers only numeric columns to Sum in the measure picker", async () => {
    const fetcher = { query: vi.fn(async (query: string) => query.includes("PaneSchema") ? { _dbSchema: wire } : { sales_orderAggregate: [] }) };
    render(<ChartPane fetcher={fetcher as never} initialDefinition={byStatus("sum", "order_total")} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByRole("option", { name: "Sales Order" });
    const picker = await screen.findByRole("combobox", { name: "Measure column" });
    const offered = within(picker).getAllByRole("option").map((option) => option.textContent);
    expect(offered).toContain("Amount due");
    expect(offered).not.toContain("Status");
    // Control: switching to Count drops the column picker, so Status is countable.
    fireEvent.change(screen.getByRole("combobox", { name: "Measure operation" }), { target: { value: "count" } });
    expect(screen.queryByRole("combobox", { name: "Measure column" })).toBeNull();
  });

  it("refuses a saved chart that sums text before it asks the server, in the column's name", async () => {
    const fetcher = { query: vi.fn() };
    await expect(runChart(fetcher as never, byStatus("sum", "status"), orders)).rejects.toThrow("Status is not a number, so it can't be summed. Choose a numeric column, or count it instead.");
    expect(fetcher.query).not.toHaveBeenCalled();
    expect(nonNumericMeasureProblem(byStatus("avg", "order_total"), orders.columns)).toBeNull();
  });

  it("turns the server's refusal into the same sentence", () => {
    const reason = new Error("Cannot query field 'status' on type 'sales_order_aggregateFields'.");
    expect(readableChartError(reason, orders.columns)).toBe("Status is not a number, so it can't be summed or averaged. Choose a numeric column, or count it instead.");
    // Control: any other failure keeps its own words.
    expect(readableChartError(new Error("Network down"), orders.columns)).toBe("Network down");
  });
});

// H-44: legends, the data table and its header read raw names ("Sum of order_total", "Category").
describe("chart labels", () => {
  it("names the dimension and the measure by the grid's column labels", async () => {
    const fetcher = { query: vi.fn(async () => ({ sales_orderAggregate: [{ status: "open", _sum: { order_total: 12 } }] })) };
    const data = await runChart(fetcher as never, byStatus("sum", "order_total"), orders);
    render(<ChartDataTable data={data} measures={[{ op: "sum", column: "order_total" }]} dimensions={["status"]} caption="Totals" />);
    const headers = screen.getAllByRole("columnheader").map((cell) => cell.textContent);
    expect(headers).toEqual(["Status", "Sum of Amount due"]);
    expect(headers).not.toContain("Category");
  });
});

// H-50: "Open in Charts" from an Assistant card opened an "Untitled chart".
describe("an opened chart", () => {
  it("takes the name it is opened with", async () => {
    const fetcher = { query: vi.fn(async (query: string) => query.includes("PaneSchema") ? { _dbSchema: wire } : { sales_orderAggregate: [] }) };
    const consumed = vi.fn();
    const store = { list: vi.fn().mockResolvedValue([]) };
    // The pane stays mounted across pane switches: the chart arrives after it mounted.
    const { rerender } = render(<ChartPane fetcher={fetcher as never} initialDefinition={null} store={store as never} />);
    expect((screen.getByRole("textbox", { name: "Chart name" }) as HTMLInputElement).value).toBe("Untitled chart");
    rerender(<ChartPane fetcher={fetcher as never} initialDefinition={byStatus("count")} initialName="Orders by status, Q2" onInitialDefinitionConsumed={consumed} store={store as never} />);
    await waitFor(() => expect((screen.getByRole("textbox", { name: "Chart name" }) as HTMLInputElement).value).toBe("Orders by status, Q2"));
    expect(consumed).toHaveBeenCalled();
  });
});
