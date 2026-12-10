// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { buildSchema, parse, validate } from "graphql";
import { DashboardPane } from "./DashboardPane";
import type { DashboardDefinition } from "./dashboard-model";

/**
 * Cross-filtering and slicers against a small server: every query must pass
 * the schema the server would generate (filter inputs with link fields and
 * `and`), and every answer is computed from the seeded rows under the filter
 * the query sent, so a count that moved proves the filter reached the server.
 */
const serverSchema = buildSchema(`
  scalar JSON
  enum AggregateDirection { asc desc }
  enum AggregateMeasure { count sum avg min max countDistinct }
  input TableFiltercustomersInput { id: JSON region: JSON name: JSON and: [TableFiltercustomersInput!] }
  input TableFilterordersInput { id: JSON status: JSON customer_id: JSON customer: TableFiltercustomersInput and: [TableFilterordersInput!] }
  input TableFilterproductsInput { id: JSON and: [TableFilterproductsInput!] }
  input customersOrder { measure: AggregateMeasure! direction: AggregateDirection! }
  input ordersOrder { measure: AggregateMeasure! direction: AggregateDirection! }
  enum customersColumns { id region name }
  enum ordersColumns { id status customer_id }
  type customersAggregateRow { region: String _count: Int }
  type ordersAggregateRow { status: String customer_id: Int _count: Int }
  type productsAggregateRow { _count: Int }
  type customersRow { id: Int name: String }
  type customers_paged { data: [customersRow] }
  type Query {
    customers(filter: TableFiltercustomersInput, limit: Int): customers_paged
    customersAggregate(limit: Int, filter: TableFiltercustomersInput, groupBy: [customersColumns!], orderBy: [customersOrder!]): [customersAggregateRow]
    ordersAggregate(limit: Int, filter: TableFilterordersInput, groupBy: [ordersColumns!], orderBy: [ordersOrder!]): [ordersAggregateRow]
    productsAggregate(limit: Int, filter: TableFilterproductsInput): [productsAggregateRow]
  }
`);

type Row = Record<string, unknown>;
const customers: Row[] = [
  { id: 1, region: "West", name: "Ada" }, { id: 2, region: "West", name: "Brook" },
  { id: 3, region: "North", name: "Cy" }, { id: 4, region: "South", name: "Dee" },
];
const orders: Row[] = [
  ...[1, 1, 1].map((customer_id) => ({ customer_id, status: "shipped" })),
  { customer_id: 2, status: "pending" },
  { customer_id: 3, status: "shipped" }, { customer_id: 3, status: "pending" },
  ...[4, 4, 4, 4, 4].map((customer_id) => ({ customer_id, status: "shipped" })),
];
const links: Record<string, Record<string, { rows: Row[]; key: string }>> = { orders: { customer: { rows: customers, key: "customer_id" } } };

/** The server's filter semantics for the operators the dashboard sends. */
function matches(table: string, row: Row, filter: Row | undefined): boolean {
  if (!filter) return true;
  return Object.entries(filter).every(([field, condition]) => {
    if (field === "and") return (condition as Row[]).every((part) => matches(table, row, part));
    const link = links[table]?.[field];
    if (link) return link.rows.some((target) => target.id === row[link.key] && matches("", target, condition as Row));
    const [[op, value]] = Object.entries(condition as Row);
    const cell = row[field];
    if (op === "_eq") return cell === value;
    if (op === "_in") return (value as unknown[]).includes(cell);
    if (op === "_contains") return String(cell).includes(String(value));
    throw new Error(`Unsupported operator ${op}`);
  });
}

function group(rows: Row[], column: string): Row[] {
  const counts = new Map<unknown, number>();
  for (const row of rows) counts.set(row[column], (counts.get(row[column]) ?? 0) + 1);
  return [...counts].map(([value, _count]) => ({ [column]: value, _count }));
}

const dbSchema = [
  { schema: "dbo", dbName: "customers", graphQlName: "customers", labelColumn: "name", primaryKeys: ["id"], columns: [{ dbName: "id", graphQlName: "id", paramType: "Int", isPrimaryKey: true }, { dbName: "region", graphQlName: "region", paramType: "String" }, { dbName: "name", graphQlName: "name", paramType: "String" }], singleJoins: [] },
  { schema: "dbo", dbName: "orders", graphQlName: "orders", primaryKeys: ["id"], columns: [{ dbName: "id", graphQlName: "id", paramType: "Int", isPrimaryKey: true }, { dbName: "status", graphQlName: "status", paramType: "String" }, { dbName: "customer_id", graphQlName: "customer_id", paramType: "Int" }], singleJoins: [{ fieldName: "customer", sourceColumnNames: ["customer_id"], destinationTable: "customers", destinationColumnNames: ["id"] }] },
  { schema: "dbo", dbName: "products", graphQlName: "products", primaryKeys: ["id"], columns: [{ dbName: "id", graphQlName: "id", paramType: "Int", isPrimaryKey: true }], singleJoins: [] },
];

function server({ manyStatuses = false } = {}) {
  const sent: Array<{ query: string; variables?: Record<string, unknown> }> = [];
  const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
    sent.push({ query: text, variables });
    if (text.includes("PaneSchema")) return { _dbSchema: dbSchema };
    const errors = validate(serverSchema, parse(text));
    if (errors.length) throw new Error(errors.map((error) => error.message).join("; "));
    if (text.includes("ChartServerFeatures")) return { dateGrain: { enumValues: [{ name: "year" }, { name: "month" }] } };
    const filter = variables?.filter as Row | undefined;
    if (text.includes("ForeignLabels")) {
      const keys = (filter?.id as { _in: unknown[] })._in;
      return { customers: { data: customers.filter((row) => keys.includes(row.id)).map((row) => ({ key: row.id, label: row.name })) } };
    }
    if (text.includes("customersAggregate")) {
      const rows = customers.filter((row) => matches("customers", row, filter));
      return { customersAggregate: text.includes("groupBy: [region]") ? group(rows, "region") : [{ _count: rows.length }] };
    }
    if (text.includes("ordersAggregate")) {
      if (manyStatuses && text.includes("groupBy: [status]")) {
        const statuses = Array.from({ length: 101 }, (_, i) => ({ status: `s${i}`, _count: 1 })).filter((row) => matches("orders", row, filter));
        return { ordersAggregate: statuses };
      }
      const rows = orders.filter((row) => matches("orders", row, filter));
      const by = /groupBy: \[(\w+)\]/.exec(text)?.[1];
      return { ordersAggregate: by ? group(rows, by) : [{ _count: rows.length }] };
    }
    if (text.includes("productsAggregate")) return { productsAggregate: [{ _count: 9 }] };
    throw new Error(`Unhandled operation: ${text}`);
  });
  return { query, sent };
}

/** recharts drawn as one button per bar, so a test clicks a mark the way a user does. */
vi.mock("recharts", async () => {
  const React = await import("react");
  const Data = React.createContext<Array<Record<string, unknown>>>([]);
  const Box = ({ children }: { children?: React.ReactNode }) => <div>{children}</div>;
  const Chart = ({ children, data }: { children?: React.ReactNode; data?: Array<Record<string, unknown>> }) => <Data.Provider value={data ?? []}><div data-testid="chart">{children}</div></Data.Provider>;
  const Bar = ({ onClick }: { onClick?: (entry: unknown) => void }) => {
    const data = React.useContext(Data);
    return <div>{data.map((entry, index) => <button type="button" key={index} onClick={() => onClick?.({ payload: entry })}>bar {String(entry.category)} {String(entry.count)}</button>)}</div>;
  };
  return { Area: Box, AreaChart: Chart, Bar, BarChart: Chart, CartesianGrid: Box, Legend: Box, Line: Box, LineChart: Chart, Pie: Box, PieChart: Chart, ResponsiveContainer: Box, Sankey: Box, Tooltip: Box, XAxis: Box, YAxis: Box, Cell: Box };
});

afterEach(cleanup);

const tile = (id: string, title: string, x: number, rest: Record<string, unknown>) => ({ id, title, layout: { x, y: 0, w: 3, h: 4 }, ...rest });
function dashboard(extra: unknown[] = []): DashboardDefinition {
  return {
    kind: "bifrost.dashboard", version: 2, grid: { cols: 12 }, tiles: [
      tile("regions", "Customers by region", 0, { kind: "chart", config: { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "customers" }, dimension: { column: "region" }, measures: [{ op: "count" }], chartType: "bar" } }),
      tile("orders", "Order count", 3, { kind: "count", config: { table: "orders", label: "Orders" } }),
      tile("products", "Product count", 6, { kind: "count", config: { table: "products", label: "Products" } }),
      ...extra,
    ] as DashboardDefinition["tiles"],
  };
}
function store(definition: DashboardDefinition) {
  const objects = [{ id: "d1", type: "dashboard", name: "Sales", definition, version: 1 }];
  return { list: vi.fn(async () => objects), put: vi.fn(async (object: unknown) => object), remove: vi.fn() };
}
async function openDashboard(definition: DashboardDefinition, fetcher = server()) {
  render(<DashboardPane fetcher={fetcher as never} store={store(definition) as never} />);
  fireEvent.click(await screen.findByRole("button", { name: "Sales" }));
  return fetcher;
}
const countIn = (title: string) => within(screen.getByRole("article", { name: `${title} tile` })).getByRole("group").querySelector(".bifrost-dashboard-count")?.textContent;
const lastOrdersFilter = (sent: Array<{ query: string; variables?: Record<string, unknown> }>) => [...sent].reverse().find((item) => item.query.includes("DashboardCount") && item.query.includes("ordersAggregate"))?.variables?.filter;

describe("dashboard cross-filtering", () => {
  it("a click on a bar filters the other tiles through their links, and a second click clears it", async () => {
    const { sent } = await openDashboard(dashboard());
    await waitFor(() => expect(countIn("Order count")).toBe("11"));
    fireEvent.click(await screen.findByRole("button", { name: "bar West 2" }));
    // The orders tile reaches customers through orders.customer: 4 of the 11 orders are West's.
    await waitFor(() => expect(countIn("Order count")).toBe("4"));
    expect(lastOrdersFilter(sent)).toEqual({ customer: { region: { _eq: "West" } } });
    // The chart clicked keeps every bar; products has no link to customers.
    expect(screen.getByRole("button", { name: "bar North 1" })).toBeTruthy();
    expect(within(screen.getByRole("article", { name: "Product count tile" })).getByText("Not affected by: Region")).toBeTruthy();
    expect(countIn("Product count")).toBe("9");
    expect(within(screen.getByRole("region", { name: "Dashboard filters" })).getByText("Region: West")).toBeTruthy();

    // Ctrl-click adds North (2 orders) into one _in filter.
    fireEvent.click(screen.getByRole("button", { name: "bar North 1" }), { ctrlKey: true });
    await waitFor(() => expect(countIn("Order count")).toBe("6"));
    expect(lastOrdersFilter(sent)).toEqual({ customer: { region: { _in: ["West", "North"] } } });

    // A plain click replaces the selection; the same click again clears it.
    fireEvent.click(screen.getByRole("button", { name: "bar West 2" }));
    await waitFor(() => expect(countIn("Order count")).toBe("4"));
    fireEvent.click(screen.getByRole("button", { name: "bar West 2" }));
    await waitFor(() => expect(countIn("Order count")).toBe("11"));
    expect(lastOrdersFilter(sent)).toBeUndefined();
    expect(screen.getByText("None: every tile shows all its rows.")).toBeTruthy();
  });

  it("filters from the keyboard through the chart's data table, and Clear all resets every tile", async () => {
    await openDashboard(dashboard());
    fireEvent.click(await screen.findByRole("button", { name: "Data for Customers by region" }));
    const filterWest = await screen.findByRole("button", { name: "Filter the dashboard by West" });
    expect(filterWest.getAttribute("aria-pressed")).toBe("false");
    fireEvent.click(filterWest);
    await waitFor(() => expect(countIn("Order count")).toBe("4"));
    expect(screen.getByRole("button", { name: "Filter the dashboard by West" }).getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(screen.getByRole("button", { name: "Clear all filters" }));
    await waitFor(() => expect(countIn("Order count")).toBe("11"));
  });

  it("opens the rows behind a bar when the dashboard does not cross-filter", async () => {
    const onDrill = vi.fn();
    const definition = { ...dashboard(), interactions: { crossFilter: false } };
    render(<DashboardPane fetcher={server() as never} store={store(definition) as never} onDrill={onDrill} />);
    fireEvent.click(await screen.findByRole("button", { name: "Sales" }));
    fireEvent.click(await screen.findByRole("button", { name: "bar West 2" }));
    expect(onDrill).toHaveBeenCalledWith("customers", [{ column: "region", operator: "_eq", value: "West" }]);
  });
});

describe("dashboard slicers", () => {
  const slicer = (column: string, extra: Record<string, unknown> = {}) => tile("slicer", column === "status" ? "Status" : "Customer", 9, { kind: "slicer", config: { target: { table: "orders", column }, control: "dropdown", ...extra } });

  it("lists a dropdown's values from the server and filters every tile it reaches", async () => {
    const { sent } = await openDashboard(dashboard([slicer("status")]));
    const select = await screen.findByRole("combobox", { name: "Status" });
    await waitFor(() => expect(within(select).getByRole("option", { name: "shipped (9)" })).toBeTruthy());
    expect(sent.some((item) => item.query === "query SlicerValues { ordersAggregate(limit: 101, groupBy: [status], orderBy: [{ measure: count, direction: desc }]) { status _count } }")).toBe(true);
    fireEvent.change(select, { target: { value: String(within(select).getAllByRole("option").findIndex((option) => option.textContent === "pending (2)") - 1) } });
    await waitFor(() => expect(countIn("Order count")).toBe("2"));
    expect(lastOrdersFilter(sent)).toEqual({ status: { _eq: "pending" } });
    // customers is not reached from orders (the link runs the other way).
    expect(within(screen.getByRole("article", { name: "Customers by region tile" })).getByText("Not affected by: Status")).toBeTruthy();
  });

  it("names a foreign-key value by its linked row and filters by its key, as a number", async () => {
    const { sent } = await openDashboard(dashboard([slicer("customer_id")]));
    const select = await screen.findByRole("combobox", { name: "Customer Id" });
    await waitFor(() => expect(within(select).getByRole("option", { name: "Cy (2)" })).toBeTruthy());
    const index = within(select).getAllByRole("option").findIndex((option) => option.textContent === "Cy (2)") - 1;
    fireEvent.change(select, { target: { value: String(index) } });
    await waitFor(() => expect(countIn("Order count")).toBe("2"));
    expect(lastOrdersFilter(sent)).toEqual({ customer_id: { _eq: 3 } });
  });

  it("past 100 values asks the user to search, and searches on the server", async () => {
    const fetcher = server({ manyStatuses: true });
    await openDashboard(dashboard([slicer("status")]), fetcher);
    expect(await screen.findByText("100+ values: type to search.")).toBeTruthy();
    expect(within(screen.getByRole("combobox", { name: "Status" })).getAllByRole("option")).toHaveLength(101);
    fireEvent.change(screen.getByRole("searchbox", { name: "Search Status values" }), { target: { value: "s10" } });
    await waitFor(() => expect(fetcher.sent.some((item) => JSON.stringify(item.variables) === JSON.stringify({ filter: { status: { _contains: "s10" } } }))).toBe(true), { timeout: 2000 });
  });

  it("opens with the slicer's saved value applied", async () => {
    const { sent } = await openDashboard(dashboard([slicer("status", { default: { op: "_eq", values: ["pending"], labels: ["pending"] } })]));
    await waitFor(() => expect(countIn("Order count")).toBe("2"));
    expect(lastOrdersFilter(sent)).toEqual({ status: { _eq: "pending" } });
    fireEvent.click(screen.getByRole("button", { name: "Remove filter Status: pending" }));
    await waitFor(() => expect(countIn("Order count")).toBe("11"));
  });
});
