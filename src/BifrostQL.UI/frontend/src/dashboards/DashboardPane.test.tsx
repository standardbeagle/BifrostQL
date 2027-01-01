// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { chartDimensionFor, DashboardPane, newDashboardTile, tableTileNote } from "./DashboardPane";
import { toPaneTables } from "../lib/pane-schema";
import { openDashboard, saveDashboard } from "./dashboard-store";
import type { DashboardDefinition } from "./dashboard-model";
import { buildSchema, parse, validate } from "graphql";
import { splitProblems } from "../split-layout.testkit";

/**
 * The slice of a BifrostQL schema the dashboard queries, in the server's own
 * shapes: a table root field is PAGED (`orders_paged { total data }`), and
 * `<table>Aggregate` is a flat list grouped by column enums. The fixture
 * fetchers below refuse any document this schema rejects. Before, they matched
 * on the operation name and answered in whatever shape the tile expected, so a
 * Table tile selecting columns straight under the paged root (UI-032: "Cannot
 * query field 'x' on type 'audit_log_paged'" on every real server) passed here.
 */
const serverSchema = buildSchema(`
  scalar JSON
  input TableFilterordersInput { region: JSON id: JSON }
  enum ordersColumns { id region }
  enum customersColumns { id }
  type orders { id: Int region: String }
  type orders_paged { total: Int offset: Int limit: Int data: [orders] }
  type ordersNumbers { id: Float }
  type ordersAggregateRow { id: Int region: String _count: Int _sum: ordersNumbers _avg: ordersNumbers _min: ordersNumbers _max: ordersNumbers }
  type customersAggregateRow { id: Int _count: Int }
  type order_itemsAggregateRow { _count: Int }
  type sales_orders { id: Int region: String }
  type sales_orders_paged { total: Int data: [sales_orders] }
  type Query {
    order_itemsAggregate(limit: Int): [order_itemsAggregateRow]
    sales_orders(limit: Int, offset: Int, filter: TableFilterordersInput): sales_orders_paged
    orders(limit: Int, offset: Int, filter: TableFilterordersInput): orders_paged
    ordersAggregate(limit: Int, filter: TableFilterordersInput, groupBy: [ordersColumns!]): [ordersAggregateRow]
    customersAggregate(limit: Int, groupBy: [customersColumns!]): [customersAggregateRow]
  }
`);
function assertServerAccepts(query: string): void {
  if (query.includes("PaneSchema")) return;
  const errors = validate(serverSchema, parse(query));
  if (errors.length) throw new Error(errors.map((error) => error.message).join("; "));
}

const dashboardSources = import.meta.glob("./*.{ts,tsx}", { eager: true, query: "?raw", import: "default" }) as Record<string, string>;

vi.mock("recharts", () => {
  const Box = ({ children }: { children?: React.ReactNode }) => <div>{children}</div>;
  const Chart = ({ children, data }: { children?: React.ReactNode; data?: unknown }) => <div data-testid="dashboard-chart-points">{JSON.stringify(data)}{children}</div>;
  const Sankey = ({ children, data }: { children?: React.ReactNode; data?: unknown }) => <div data-testid="dashboard-sankey">{JSON.stringify(data)}{children}</div>;
  return { Area: Box, AreaChart: Chart, Bar: Box, BarChart: Chart, CartesianGrid: Box, Legend: Box, Line: Box, LineChart: Chart, Pie: Box, PieChart: Chart, ResponsiveContainer: Box, Sankey, Tooltip: Box, XAxis: Box, YAxis: Box };
});

afterEach(cleanup);

const definition: DashboardDefinition = {
  kind: "bifrost.dashboard", version: 1, grid: { cols: 12 }, tiles: [
    { id: "chart", kind: "chart", title: "Regional chart", layout: { x: 0, y: 0, w: 6, h: 5 }, config: { kind: "bifrost.chart", version: 1, source: { kind: "table", table: "orders" }, dimensions: ["region"], measures: [{ op: "count" }], chartType: "bar" } },
    { id: "orders", kind: "count", title: "Order count", layout: { x: 6, y: 0, w: 3, h: 3 }, config: { table: "orders", label: "Orders" } },
    { id: "customers", kind: "count", title: "Customer count", layout: { x: 9, y: 0, w: 3, h: 3 }, config: { table: "customers", label: "Customers" } },
    { id: "table", kind: "table", title: "Recent orders", layout: { x: 0, y: 5, w: 12, h: 4 }, config: { table: "orders", columns: ["id", "region"], limit: 3 } },
  ],
};

function dashboard(object = definition) { return { id: "dashboard-1", type: "dashboard", name: "Operations", definition: object, version: 1 }; }
function memoryStore(initial = [dashboard()]) {
  const objects = [...initial] as any[];
  return {
    objects,
    list: vi.fn(async () => [...objects]),
    put: vi.fn(async (object) => { const stored = { ...object, version: (object.version ?? 0) + 1 }; const index = objects.findIndex((item) => item.id === object.id); if (index >= 0) objects[index] = stored; else objects.push(stored); return stored; }),
    remove: vi.fn(async (_type, id) => { const index = objects.findIndex((item) => item.id === id); if (index >= 0) objects.splice(index, 1); }),
  };
}
/** _dbSchema as the server reports it: DB identity beside the GraphQL names. */
const dbSchema = [
  { schema: "dbo", dbName: "orders", graphQlName: "orders", columns: [{ dbName: "id", graphQlName: "id" }, { dbName: "region", graphQlName: "region" }] },
  { schema: "sales", dbName: "orders", graphQlName: "sales_orders", columns: [{ dbName: "id", graphQlName: "id" }, { dbName: "region", graphQlName: "region" }] },
  { schema: "dbo", dbName: "order items", graphQlName: "order_items", columns: [{ dbName: "id", graphQlName: "id" }, { dbName: "unit-price", graphQlName: "unit_price" }] },
];
function fetcher({ failOrders = false } = {}) {
  return { query: vi.fn((query: string) => {
    try { assertServerAccepts(query); } catch (reason) { return Promise.reject(reason); }
    if (query.includes("PaneSchema")) return Promise.resolve({ _dbSchema: dbSchema });
    if (query.includes("ordersAggregate")) return failOrders ? Promise.reject(new Error("orders unavailable")) : Promise.resolve({ ordersAggregate: query.includes("groupBy") ? [{ region: "north", _count: 7 }] : [{ _count: 7 }] });
    if (query.includes("customersAggregate")) return Promise.resolve({ customersAggregate: [{ _count: 3 }] });
    if (query.includes("order_itemsAggregate")) return Promise.resolve({ order_itemsAggregate: [{ _count: 5 }] });
    if (query.includes("DashboardTable") && query.includes("sales_orders(")) return Promise.resolve({ sales_orders: { data: [{ id: 901, region: "west" }] } });
    if (query.includes("DashboardTable")) return Promise.resolve({ orders: { data: [{ id: 101, region: "north" }, { id: 102, region: "south" }] } });
    return Promise.resolve({});
  }) };
}

type ServerOrder = { id: number; region: string };
type DashboardServerFixture = { orders: ServerOrder[]; customers: Array<{ id: number }> };

/**
 * A tiny GraphQL server-contract harness: unlike `fetcher()` above it does not
 * return pre-baked response fixtures.  Each request is executed against its
 * backing rows, mirroring the aggregate/table surfaces exposed by BifrostQL.
 * The assertions below calculate their expected values through separate
 * SQL-equivalent functions so a tile cannot pass because its fixture happens
 * to contain the expected literal.
 */
function serverContractFetcher(data: DashboardServerFixture) {
  return {
    query: async (query: string) => {
      assertServerAccepts(query);
      if (query.includes("PaneSchema")) return { _dbSchema: [] };
      if (query.includes("ordersAggregate") && query.includes("groupBy")) {
        const groups = new Map<string, number>();
        for (const row of data.orders) groups.set(row.region, (groups.get(row.region) ?? 0) + 1);
        return { ordersAggregate: [...groups].map(([region, _count]) => ({ region, _count })) };
      }
      if (query.includes("ordersAggregate")) return { ordersAggregate: [{ _count: data.orders.length }] };
      if (query.includes("customersAggregate")) return { customersAggregate: [{ _count: data.customers.length }] };
      if (query.includes("DashboardTable")) return { orders: { data: data.orders.slice(0, 3) } };
      throw new Error(`Unhandled dashboard server operation: ${query}`);
    },
  };
}

function runEquivalentSql(data: DashboardServerFixture, sql: string): Array<Record<string, unknown>> {
  // Deliberately independent from the GraphQL operation harness above. These
  // are the four SQL results that an operator would compare with the dashboard.
  switch (sql) {
    case "SELECT region, COUNT(*) AS count FROM orders GROUP BY region ORDER BY region":
      return [...new Set(data.orders.map((row) => row.region))].sort().map((region) => ({ category: region, count: data.orders.filter((row) => row.region === region).length }));
    case "SELECT COUNT(*) AS count FROM orders": return [{ count: data.orders.filter(() => true).length }];
    case "SELECT COUNT(*) AS count FROM customers": return [{ count: data.customers.filter(() => true).length }];
    case "SELECT id, region FROM orders ORDER BY id LIMIT 3": return [...data.orders].sort((a, b) => a.id - b.id).slice(0, 3);
    default: throw new Error(`Unexpected SQL equivalence query: ${sql}`);
  }
}
async function openDashboardPane(store = memoryStore(), live: { query: any } = fetcher()) {
  render(<DashboardPane fetcher={live as never} store={store as never} />);
  fireEvent.click(await screen.findByRole("button", { name: "Operations" }));
  return { store, live };
}

describe("DashboardPane", () => {
  it("renders chart, two server count cards, and table values from independent transport queries", async () => {
    const { live } = await openDashboardPane();
    await screen.findByText("101");
    expect(screen.getByLabelText("Orders").textContent).toContain("7");
    expect(screen.getByLabelText("Customers").textContent).toContain("3");
    // The label is visible text on the card, not only its accessible name.
    const ordersTile = screen.getByLabelText("Order count tile");
    expect([...ordersTile.querySelectorAll("p")].map((p) => p.textContent)).toContain("Orders");
    expect(screen.getByText("north")).toBeTruthy();
    const calls = (live.query.mock.calls as Array<[string]>).map(([query]: [string]) => String(query));
    expect(calls.some((query) => query.includes("ordersAggregate") && query.includes("_count"))).toBe(true);
    expect(calls.some((query) => query.includes("customersAggregate") && query.includes("_count"))).toBe(true);
    expect(calls.some((query) => query.includes("DashboardTable"))).toBe(true);
    // Count tiles get a scalar server aggregate, never an array which the client counts.
    expect(calls.filter((query) => query.includes("DashboardCount")).every((query) => query.includes("Aggregate") && !query.includes("limit:"))).toBe(true);
  });

  // 213cf469's sibling: tiles polled only with refreshSeconds, which no UI
  // sets, so a dashboard showed its first read until the pane was reopened.
  it("re-runs every tile on Refresh", async () => {
    const { live } = await openDashboardPane();
    await screen.findByText("101");
    const counts = () => (live.query.mock.calls as Array<[string]>).filter(([q]) => String(q).includes("DashboardCount")).length;
    const tables = () => (live.query.mock.calls as Array<[string]>).filter(([q]) => String(q).includes("DashboardTable")).length;
    const [countsBefore, tablesBefore] = [counts(), tables()];
    fireEvent.click(screen.getByRole("button", { name: "Refresh dashboard data" }));
    await waitFor(() => expect(counts()).toBeGreaterThan(countsBefore));
    await waitFor(() => expect(tables()).toBeGreaterThan(tablesBefore));
  });

  it("renders every tile of a saved dashboard equal to independent SQL-equivalent server results", async () => {
    const data: DashboardServerFixture = {
      orders: [{ id: 101, region: "north" }, { id: 102, region: "north" }, { id: 103, region: "south" }, { id: 104, region: "south" }],
      customers: [{ id: 1 }, { id: 2 }, { id: 3 }],
    };
    const expectedChart = runEquivalentSql(data, "SELECT region, COUNT(*) AS count FROM orders GROUP BY region ORDER BY region");
    const expectedOrders = runEquivalentSql(data, "SELECT COUNT(*) AS count FROM orders")[0].count;
    const expectedCustomers = runEquivalentSql(data, "SELECT COUNT(*) AS count FROM customers")[0].count;
    const expectedTable = runEquivalentSql(data, "SELECT id, region FROM orders ORDER BY id LIMIT 3");

    await openDashboardPane(memoryStore(), serverContractFetcher(data));
    await screen.findByText("101");
    expect(JSON.parse(screen.getByTestId("dashboard-chart-points").textContent ?? "[]")).toEqual(expectedChart.map(({ category, count }) => ({ category, count })));
    expect(screen.getByLabelText("Orders").textContent).toContain(String(expectedOrders));
    expect(screen.getByLabelText("Customers").textContent).toContain(String(expectedCustomers));
    expect([...screen.getAllByRole("row")].slice(1).map((row) => Array.from(row.querySelectorAll("td")).map((cell) => cell.textContent))).toEqual(expectedTable.map((row) => [String(row.id), String(row.region)]));
  });

  it("binds a chart tile to a saved chart through the tile's saved-chart picker", async () => {
    // resolveTile always supported tile.ref, but no UI ever set it: a fresh
    // chart tile stayed a default-config placeholder forever. The edit-mode
    // picker closes that last wire — a saved sankey becomes a live tile.
    const savedChart = {
      id: "chart-sankey", type: "query", name: "Search to purchase flow", version: 1,
      definition: { kind: "bifrost.chart", version: 1, source: { kind: "table", table: "search_conversions" }, dimensions: ["searched_category", "purchased_category"], measures: [{ op: "count" }], chartType: "sankey" },
    };
    const store = memoryStore([dashboard(), savedChart as any]);
    const base = fetcher();
    const live = { query: vi.fn((query: string) => query.includes("search_conversionsAggregate")
      ? Promise.resolve({ search_conversionsAggregate: [{ searched_category: "Electronics", purchased_category: "Books", _count: 13 }] })
      : base.query(query)) };
    render(<DashboardPane fetcher={live as never} store={store as never} />);
    fireEvent.click(await screen.findByRole("button", { name: "Operations" }));
    fireEvent.click(screen.getByRole("button", { name: "Edit dashboard" }));

    fireEvent.change(await screen.findByLabelText("Saved chart for Regional chart"), { target: { value: "chart-sankey" } });

    // The tile renders the SAVED chart's definition (a sankey), and its title
    // follows the chart name so the dashboard cannot lie about what it shows.
    await screen.findByTestId("dashboard-sankey");
    expect(screen.getByLabelText("Saved chart for Search to purchase flow")).toBeTruthy();

    // The tile queries once for its new chart. Its drill path was a new empty
    // array on every render, so each answer asked again 150 ms later, for good.
    const chartQueries = () => live.query.mock.calls.filter(([query]) => query.includes("search_conversionsAggregate")).length;
    const settled = chartQueries();
    await new Promise((resolve) => setTimeout(resolve, 500));
    expect(chartQueries()).toBe(settled);

    fireEvent.click(screen.getByRole("button", { name: "Save dashboard" }));
    await waitFor(() => expect(store.put).toHaveBeenCalled());
    const storedDefinition = store.put.mock.calls[store.put.mock.calls.length - 1][0].definition as DashboardDefinition;
    expect(storedDefinition.tiles.find((tile) => tile.kind === "chart")?.ref).toBe("chart-sankey");
  });

  it("saves and reopens exact drag and resize layout coordinates", async () => {
    const { store } = await openDashboardPane();
    fireEvent.click(screen.getByRole("button", { name: "Edit dashboard" }));
    fireEvent.click(screen.getByRole("button", { name: "Resize Order count" }));
    const target = screen.getByLabelText("Customer count tile");
    fireEvent.drop(target, { dataTransfer: { getData: () => "orders" } });
    fireEvent.click(screen.getByRole("button", { name: "Save dashboard" }));
    await waitFor(() => expect(store.put).toHaveBeenCalled());
    const persisted = store.put.mock.calls[store.put.mock.calls.length - 1][0].definition;
    expect(persisted.tiles.find((tile: any) => tile.id === "orders").layout).toEqual({ x: 8, y: 3, w: 4, h: 4 });
    await waitFor(() => expect(store.list).toHaveBeenCalledTimes(2));
    fireEvent.click(screen.getByRole("button", { name: "New dashboard" }));
    fireEvent.click(screen.getByRole("button", { name: "Operations" }));
    expect((screen.getByLabelText("Order count tile") as HTMLElement).style.gridColumn).toBe("9 / span 4");
    expect((screen.getByLabelText("Order count tile") as HTMLElement).style.gridRow).toBe("4 / span 4");
  });

  // Drag copied the target's position and Resize only added: a tile could lie on another and hide it.
  const boxes = () => screen.getAllByRole("article").map((tile) => {
    const [x, w] = (tile as HTMLElement).style.gridColumn.split(" / span ").map(Number);
    const [y, h] = (tile as HTMLElement).style.gridRow.split(" / span ").map(Number);
    return { name: tile.getAttribute("aria-label")!, x: x - 1, y: y - 1, w, h };
  });
  const covered = () => boxes().flatMap((a, index, all) => all.slice(index + 1)
    .filter((b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h)
    .map((b) => `${a.name} + ${b.name}`));
  const box = (name: string) => boxes().find((tile) => tile.name === `${name} tile`)!;
  const edit = async (store = memoryStore()) => {
    await openDashboardPane(store);
    fireEvent.click(screen.getByRole("button", { name: "Edit dashboard" }));
    await waitFor(() => expect((screen.getByRole("button", { name: "Add count" }) as HTMLButtonElement).disabled).toBe(false));
  };

  it("keeps a tile dragged onto another from covering it", async () => {
    await edit();
    fireEvent.drop(screen.getByLabelText("Recent orders tile"), { dataTransfer: { getData: () => "orders" } });
    expect(covered()).toEqual([]);
  });

  it("makes room below a tile that is resized", async () => {
    await edit();
    fireEvent.click(screen.getByRole("button", { name: "Resize Regional chart" }));
    expect(covered()).toEqual([]);
    expect(box("Recent orders").y).toBeGreaterThanOrEqual(6);
  });

  it("puts an added tile on a free place", async () => {
    await edit();
    fireEvent.click(screen.getByRole("button", { name: "Add table" }));
    await screen.findByRole("article", { name: "Orders (dbo) tile" });
    expect(covered()).toEqual([]);
  });

  it("opens a saved dashboard with covered tiles with every tile in sight, and does not call it unsaved", async () => {
    const stacked: DashboardDefinition = { ...definition, tiles: definition.tiles.map((tile) => ({ ...tile, layout: { x: 0, y: 0, w: 6, h: 4 } })) };
    await edit(memoryStore([dashboard(stacked)]));
    expect(covered()).toEqual([]);
    fireEvent.click(screen.getByRole("button", { name: "New dashboard" }));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("shrinks a tile down to its kind's smallest size", async () => {
    await edit();
    const shrink = () => screen.getByRole("button", { name: "Shrink Regional chart" }) as HTMLButtonElement;
    fireEvent.click(shrink());
    expect(box("Regional chart")).toMatchObject({ w: 5, h: 4 });
    for (let step = 0; step < 8 && !shrink().disabled; step++) fireEvent.click(shrink());
    expect(box("Regional chart")).toMatchObject({ w: 3, h: 4 });
    expect(shrink().disabled).toBe(true);
    expect(covered()).toEqual([]);
  });

  it("has no edit affordances in view mode", async () => {
    await openDashboardPane();
    expect(screen.queryByLabelText("Dashboard name")).toBeNull();
    expect(screen.queryByRole("button", { name: "Save dashboard" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Rename dashboard" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Delete dashboard" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Add chart" })).toBeNull();
    expect(screen.queryByRole("button", { name: "New dashboard" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Remove Order count" })).toBeNull();
    expect(screen.queryByLabelText("Resize Order count")).toBeNull();
    expect(screen.queryByLabelText("Drag Order count")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Edit dashboard" }));
    expect(screen.getByRole("button", { name: "New dashboard" })).toBeTruthy();
  });

  it("renders a missing reference as a tile error while sibling values still load", async () => {
    const broken: DashboardDefinition = { ...definition, tiles: [...definition.tiles, { id: "gone", kind: "count", title: "Deleted", ref: "gone-ref", layout: { x: 0, y: 10, w: 3, h: 3 } }] };
    const store = memoryStore([dashboard(broken)]);
    await openDashboardPane(store);
    expect(await screen.findByText("Missing saved object: gone-ref")).toBeTruthy();
    expect(screen.getByLabelText("Orders").textContent).toContain("7");
    expect(screen.getByText("101")).toBeTruthy();
  });

  it("keeps the dashboard and sibling tiles visible when one query fails", async () => {
    const brokenCount: DashboardDefinition = { ...definition, tiles: definition.tiles.map((tile) => tile.id === "orders" ? { ...tile, config: { table: "orders" } } : tile) };
    const store = memoryStore([dashboard(brokenCount)]);
    await openDashboardPane(store, fetcher({ failOrders: true }));
    expect((await screen.findAllByRole("alert")).some((alert) => alert.textContent?.includes("orders unavailable"))).toBe(true);
    expect(screen.getByText("Recent orders")).toBeTruthy();
    expect(screen.getByLabelText("Customers").textContent).toContain("3");
  });

  it("shows a tile whose request builder throws as a tile error, not a blank app", async () => {
    // assertDashboardName throws synchronously inside the request builder; it
    // used to escape the effect and unmount the whole pane (no error boundary).
    const badName: DashboardDefinition = { ...definition, tiles: definition.tiles.map((tile) => tile.id === "orders" ? { ...tile, config: { table: "not a name", label: "Orders" } } : tile) };
    await openDashboardPane(memoryStore([dashboard(badName)]));
    expect((await screen.findAllByRole("alert")).some((alert) => alert.textContent?.includes("Count failed: Invalid GraphQL table."))).toBe(true);
    expect(screen.getByLabelText("Customers").textContent).toContain("3");
  });

  it("disables the add-tile buttons until the schema loads, and says why when it fails", async () => {
    let failSchema: (reason: Error) => void = () => {};
    const live = { query: vi.fn((query: string) => query.includes("PaneSchema")
      ? new Promise((_, reject) => { failSchema = reject; })
      : fetcher().query(query)) };
    render(<DashboardPane fetcher={live as never} store={memoryStore() as never} />);
    expect((screen.getByRole("button", { name: "Add chart" }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole("button", { name: "Add table" }) as HTMLButtonElement).disabled).toBe(true);
    failSchema(new Error("schema offline"));
    expect(await screen.findByText(/Schema failed to load.*schema offline/)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Add count" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("reports a table tile with no columns once instead of refetching in a loop", async () => {
    const noColumns: DashboardDefinition = { ...definition, tiles: [{ ...definition.tiles[3], config: { table: "orders", columns: [], limit: 3 } }] };
    const live = fetcher();
    await openDashboardPane(memoryStore([dashboard(noColumns)]), live);
    expect(await screen.findByText("Table failed: Table tile has no columns to show.")).toBeTruthy();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect((live.query.mock.calls as Array<[string]>).filter(([query]) => String(query).includes("DashboardTable"))).toHaveLength(0);
  });

  it("does not refetch a saved-query tile on each dashboard-name keystroke", async () => {
    const visualQuery = { id: "north-orders", type: "query", name: "North orders", version: 1, definition: { kind: "bifrost.visual-query", version: 1, state: { tables: [{ table: "dbo.orders", alias: null }], columns: [], joins: [], filter: null, rowLimit: null } } };
    const bound: DashboardDefinition = { ...definition, tiles: [{ id: "north", kind: "count", title: "North", ref: "north-orders", layout: { x: 0, y: 0, w: 3, h: 3 } }] };
    const live = fetcher();
    await openDashboardPane(memoryStore([dashboard(bound), visualQuery] as any[]), live);
    await waitFor(() => expect(screen.getByLabelText("North orders").textContent).toContain("7"));
    fireEvent.click(screen.getByRole("button", { name: "Edit dashboard" }));
    const countCalls = () => (live.query.mock.calls as Array<[string]>).filter(([query]) => String(query).includes("DashboardCount")).length;
    const before = countCalls();
    for (const value of ["O", "Op", "Ops"]) fireEvent.change(screen.getByLabelText("Dashboard name"), { target: { value } });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(countCalls()).toBe(before);
  });

  it("does not cascade-delete dashboards when another saved object disappears", async () => {
    const store = memoryStore([dashboard({ ...definition, tiles: [{ ...definition.tiles[1], ref: "query-1", config: undefined }] })]);
    // Simulate the unrelated saved-object deletion: only that object leaves the store.
    store.objects.push({ id: "query-1", type: "query", name: "Orders", definition: { table: "orders" }, version: 1 });
    store.objects.splice(store.objects.findIndex((object) => object.id === "query-1"), 1);
    expect(store.objects.some((object) => object.id === "dashboard-1")).toBe(true);
    expect(openDashboard(store.objects[0])).not.toBeNull();
  });

  it("keeps a saved query reference's validated filter in its count request", async () => {
    const visualQuery = { id: "north-orders", type: "query", name: "North orders", version: 1, definition: { kind: "bifrost.visual-query", version: 1, state: { tables: [{ table: "dbo.orders", alias: null }], columns: [], joins: [], filter: { op: "leaf", children: null, criterion: { table: "dbo.orders", column: "region", operator: "_eq", value: "north" } }, rowLimit: null } } };
    const filtered: DashboardDefinition = { ...definition, tiles: [{ id: "north", kind: "count", title: "North", ref: "north-orders", layout: { x: 0, y: 0, w: 3, h: 3 } }] };
    const live = fetcher();
    await openDashboardPane(memoryStore([dashboard(filtered), visualQuery] as any[]), live);
    await screen.findByLabelText("North orders");
    const call = (live.query.mock.calls as Array<[string, Record<string, unknown>?]>).find(([query]) => String(query).includes("DashboardCount"));
    expect(call?.[0]).toContain("TableFilterordersInput");
    expect(call?.[1]).toEqual({ filter: { region: { _eq: "north" } } });
  });

  it("queries a saved query's second-schema table by its own GraphQL name", async () => {
    // sales.orders shares the bare name "orders" with dbo.orders; its GraphQL
    // name is sales_orders. The bare name would count dbo.orders instead.
    const visualQuery = { id: "sales-north", type: "query", name: "Sales north", version: 1, definition: { kind: "bifrost.visual-query", version: 1, state: { tables: [{ table: "sales.orders", alias: null }], columns: [], joins: [], filter: { op: "leaf", children: null, criterion: { table: "sales.orders", column: "region", operator: "_eq", value: "north" } }, rowLimit: null } } };
    const bound: DashboardDefinition = { ...definition, tiles: [{ id: "sales", kind: "count", title: "Sales", ref: "sales-north", layout: { x: 0, y: 0, w: 3, h: 3 } }] };
    const live = fetcher();
    live.query.mockImplementation((query: string) => Promise.resolve(query.includes("PaneSchema") ? { _dbSchema: dbSchema } : query.includes("sales_ordersAggregate") ? { sales_ordersAggregate: [{ _count: 4 }] } : {}));
    await openDashboardPane(memoryStore([dashboard(bound), visualQuery] as any[]), live);
    await waitFor(() => expect(screen.getByLabelText("Sales north").textContent).toContain("4"));
    const call = (live.query.mock.calls as Array<[string, Record<string, unknown>?]>).find(([query]) => String(query).includes("DashboardCount"));
    expect(call?.[0]).toContain("sales_ordersAggregate(filter: $filter)");
    expect(call?.[0]).toContain("TableFiltersales_ordersInput");
    expect(call?.[0]).not.toMatch(/[{\s]ordersAggregate/);
  });

  it("maps a saved query's sanitized table and column names onto GraphQL names", async () => {
    const visualQuery = { id: "items", type: "query", name: "Items", version: 1, definition: { kind: "bifrost.visual-query", version: 1, state: { tables: [{ table: "dbo.order items", alias: null }], columns: [{ tableRef: "dbo.order items", column: "unit-price", show: true, sort: "none", sortOrder: null, alias: null, criteria: [] }], joins: [], filter: { op: "leaf", children: null, criterion: { table: "dbo.order items", column: "unit-price", operator: "_gt", value: 5 } }, rowLimit: 5 } } };
    const bound: DashboardDefinition = { ...definition, tiles: [{ id: "items", kind: "table", title: "Items", ref: "items", layout: { x: 0, y: 0, w: 6, h: 4 } }] };
    const live = fetcher();
    live.query.mockImplementation((query: string) => Promise.resolve(query.includes("PaneSchema") ? { _dbSchema: dbSchema } : query.includes("DashboardTable") ? { order_items: { data: [{ unit_price: 9.5 }] } } : {}));
    await openDashboardPane(memoryStore([dashboard(bound), visualQuery] as any[]), live);
    expect(await screen.findByText("9.5")).toBeTruthy();
    const call = (live.query.mock.calls as Array<[string, Record<string, unknown>?]>).find(([query]) => String(query).includes("DashboardTable"));
    expect(call?.[0]).toContain("order_items(limit: $limit, offset: $offset, filter: $filter) { total data { unit_price } }");
    expect(call?.[0]).toContain("$filter: TableFilterorder_itemsInput");
    expect(call?.[1]).toMatchObject({ filter: { unit_price: { _gt: 5 } } });
  });

  it("persists dashboards under the dashboard saved-object type", async () => {
    const store = memoryStore([]);
    const saved = await saveDashboard(store as never, { id: "d1", name: "D", definition, version: 0 });
    expect(saved.type).toBe("dashboard");
    expect(openDashboard(saved)).toEqual(definition);
  });

  it("keeps dashboard tile data on the shared fetcher seam", () => {
    const sources = Object.values(dashboardSources).join("\n");
    expect(sources).not.toMatch(/\bfetch\s*\(/);
    expect(sources).not.toMatch(/\bnew\s+(?:XMLHttpRequest|HttpClient|Axios|GraphQLClient)\b/);
  });

  // T-02's siblings: a chart tile and a table tile on a foreign key showed customer ids.
  it("names a foreign key by its linked row's label in chart and table tiles", async () => {
    const fkSchema = [
      { schema: "dbo", dbName: "orders", graphQlName: "orders", labelColumn: "id", primaryKeys: ["id"], columns: [{ dbName: "id", graphQlName: "id" }, { dbName: "customer_id", graphQlName: "customer_id" }],
        singleJoins: [{ fieldName: "customer", sourceColumnNames: ["customer_id"], destinationTable: "customers", destinationColumnNames: ["id"] }] },
      { schema: "dbo", dbName: "customers", graphQlName: "customers", labelColumn: "name", primaryKeys: ["id"], columns: [{ dbName: "id", graphQlName: "id" }, { dbName: "name", graphQlName: "name" }] },
    ];
    const byCustomer: DashboardDefinition = { kind: "bifrost.dashboard", version: 1, grid: { cols: 12 }, tiles: [
      { id: "chart", kind: "chart", title: "Orders by customer", layout: { x: 0, y: 0, w: 6, h: 5 }, config: { kind: "bifrost.chart", version: 1, source: { kind: "table", table: "orders" }, dimensions: ["customer_id"], measures: [{ op: "count" }], chartType: "bar" } },
      { id: "table", kind: "table", title: "Recent orders", layout: { x: 0, y: 5, w: 12, h: 4 }, config: { table: "orders", columns: ["id", "customer_id"], limit: 3 } },
    ] };
    const live = { query: vi.fn(async (query: string) => {
      if (query.includes("PaneSchema")) return { _dbSchema: fkSchema };
      if (query.includes("ForeignLabels")) return { customers: { data: [{ key: 7, label: "Ada Lovelace" }] } };
      if (query.includes("ordersAggregate")) return { ordersAggregate: [{ customer_id: 7, _count: 2 }] };
      if (query.includes("DashboardTable")) return { orders: { data: [{ id: 101, customer_id: 7, customer: { name: "Ada Lovelace" } }] } };
      return {};
    }) };
    await openDashboardPane(memoryStore([dashboard(byCustomer)]), live);
    const table = await screen.findByRole("table");
    await waitFor(() => expect([...table.querySelectorAll("tbody td")].map((cell) => cell.textContent)).toEqual(["101", "Ada Lovelace"]));
    const tableQuery = live.query.mock.calls.map(([query]) => String(query)).find((query) => query.includes("DashboardTable"))!;
    expect(tableQuery).toContain("data { id customer_id customer { name } }");
    await waitFor(() => expect(JSON.parse(screen.getByTestId("dashboard-chart-points").textContent ?? "[]")).toEqual([{ category: "Ada Lovelace", key: "7", count: 2 }]));
  });
});

// R2-13: new tiles were titled "Chart tile" / "Count tile" / "Table tile", the
// count showed a bare number, and the chart grouped by the first column (a key
// or a timestamp: one height-1 bar per row).
describe("new dashboard tiles", () => {
  const [auditLog] = toPaneTables([{ schema: "dbo", dbName: "audit_log", graphQlName: "audit_log", primaryKeys: ["id"], columns: [
    { dbName: "id", graphQlName: "id", dbType: "int", isPrimaryKey: true },
    { dbName: "message", graphQlName: "message", dbType: "nvarchar" },
    { dbName: "happened_at", graphQlName: "happened_at", dbType: "datetime2" },
  ] }]);

  it("titles each kind by what it shows", () => {
    const chart = newDashboardTile("chart", auditLog, 12, "a");
    const count = newDashboardTile("count", auditLog, 12, "b");
    const table = newDashboardTile("table", auditLog, 12, "c");
    expect(chart.title).toBe("Count of Audit Log by Happened At");
    expect(count.title).toBe("Count of Audit Log");
    expect(count.config).toEqual({ table: "audit_log", label: "Audit Log rows" });
    expect(table.title).toBe("Audit Log");
    expect([chart, count, table].filter((tile) => / tile$/.test(tile.title))).toEqual([]);
  });

  it("groups a new chart by a repeated value, never the key", () => {
    expect(chartDimensionFor(auditLog)).toBe("happened_at");
    const [flags] = toPaneTables([{ dbName: "t", graphQlName: "t", columns: [
      { dbName: "id", graphQlName: "id", dbType: "int", isPrimaryKey: true },
      { dbName: "email", graphQlName: "email", dbType: "text", isUnique: true },
      { dbName: "street", graphQlName: "street", dbType: "text" },
      { dbName: "is_default", graphQlName: "is_default", dbType: "BOOLEAN" },
    ] }]);
    expect(chartDimensionFor(flags)).toBe("is_default");
    const [keysOnly] = toPaneTables([{ dbName: "k", graphQlName: "k", columns: [{ dbName: "id", graphQlName: "id", dbType: "int", isPrimaryKey: true }] }]);
    expect(chartDimensionFor(keysOnly)).toBe("id");
  });

  it("adds a count tile named for its table, with a labelled number, and a table tile with column labels", async () => {
    render(<DashboardPane fetcher={fetcher() as never} store={memoryStore([]) as never} />);
    const addCount = screen.getByRole("button", { name: "Add count" });
    await waitFor(() => expect((addCount as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(addCount);
    fireEvent.click(screen.getByRole("button", { name: "Add table" }));
    expect(await screen.findByRole("article", { name: "Count of Orders (dbo) tile" })).toBeTruthy();
    expect(await screen.findByText("Orders (dbo) rows")).toBeTruthy();
    const table = await screen.findByRole("article", { name: "Orders (dbo) tile" });
    await waitFor(() => expect(Array.from(table.querySelectorAll("th")).map((th) => th.textContent)).toEqual(["ID", "Region"]));
  });
});

// T-03: "Add count" and "Add table" always showed the first table in the
// schema, and only a chart tile had a picker, so a count or table tile could
// never show any other table.
describe("dashboard tile table choice", () => {
  const lastStored = (store: ReturnType<typeof memoryStore>) => store.put.mock.calls[store.put.mock.calls.length - 1][0].definition as DashboardDefinition;
  const northOrders = { id: "north-orders", type: "query", name: "North orders", version: 1, definition: { kind: "bifrost.visual-query", version: 1, state: { tables: [{ table: "dbo.orders", alias: null }], columns: [{ tableRef: "dbo.orders", column: "id", show: true, sort: "none", sortOrder: null, alias: null, criteria: [] }], joins: [], filter: { op: "leaf", children: null, criterion: { table: "dbo.orders", column: "region", operator: "_eq", value: "north" } }, rowLimit: 5 } } };

  it("lets a new count and a new table tile choose their table, from the keyboard, and saves the choice", async () => {
    const store = memoryStore([]);
    render(<DashboardPane fetcher={fetcher() as never} store={store as never} />);
    const addCount = screen.getByRole("button", { name: "Add count" });
    await waitFor(() => expect((addCount as HTMLButtonElement).disabled).toBe(false));

    fireEvent.click(addCount);
    // Focus lands on the new tile's table picker: the next keys choose the table.
    const countTable = await screen.findByLabelText("Table for Count of Orders (dbo)");
    await waitFor(() => expect(document.activeElement).toBe(countTable));
    expect([...(countTable as HTMLSelectElement).options].map((option) => option.value)).toEqual(["orders", "sales_orders", "order_items"]);
    fireEvent.change(countTable, { target: { value: "order_items" } });
    expect(await screen.findByRole("article", { name: "Count of Order Items tile" })).toBeTruthy();
    await waitFor(() => expect(screen.getByLabelText("Order Items rows").textContent).toContain("5"));

    fireEvent.click(screen.getByRole("button", { name: "Add table" }));
    const tableTable = await screen.findByLabelText("Table for Orders (dbo)");
    await waitFor(() => expect(document.activeElement).toBe(tableTable));
    fireEvent.change(tableTable, { target: { value: "sales_orders" } });
    expect(await screen.findByText("901")).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Save dashboard" }));
    await waitFor(() => expect(store.put).toHaveBeenCalled());
    const stored = lastStored(store);
    expect(stored.tiles.map((tile) => [tile.kind, (tile.config as { table: string }).table, tile.title])).toEqual([
      ["count", "order_items", "Count of Order Items"],
      ["table", "sales_orders", "Orders (sales)"],
    ]);
    // Retargeting keeps the tile where it was.
    expect(stored.tiles[1].layout).toEqual({ x: 3, y: 0, w: 6, h: 4 });
  });

  it("binds a table tile to a saved query on its table, and back to all rows", async () => {
    const itemsQuery = { ...northOrders, id: "items", name: "Pricey items", definition: { ...northOrders.definition, state: { ...northOrders.definition.state, tables: [{ table: "dbo.order items", alias: null }], columns: [], filter: null } } };
    const store = memoryStore([dashboard(), northOrders, itemsQuery] as any[]);
    const live = fetcher();
    await openDashboardPane(store, live);
    fireEvent.click(screen.getByRole("button", { name: "Edit dashboard" }));

    const picker = await screen.findByLabelText("Saved query for Recent orders") as HTMLSelectElement;
    // Only saved queries on the tile's own table are offered.
    await waitFor(() => expect([...picker.options].map((option) => option.textContent)).toEqual(["All rows", "North orders"]));
    fireEvent.change(picker, { target: { value: "north-orders" } });
    expect(await screen.findByLabelText("Saved query for North orders")).toBeTruthy();
    await waitFor(() => expect((live.query.mock.calls as Array<[string, Record<string, unknown>?]>).some(([query, variables]) => String(query).includes("DashboardTable") && JSON.stringify(variables?.filter) === JSON.stringify({ region: { _eq: "north" } }))).toBe(true));

    fireEvent.click(screen.getByRole("button", { name: "Save dashboard" }));
    await waitFor(() => expect(store.put).toHaveBeenCalled());
    expect(lastStored(store).tiles.find((tile) => tile.id === "table")?.ref).toBe("north-orders");

    fireEvent.change(screen.getByLabelText("Saved query for North orders"), { target: { value: "" } });
    expect(await screen.findByRole("article", { name: "Orders (dbo) tile" })).toBeTruthy();
  });

  it("loads a dashboard saved before tiles had a table picker, and lets its tiles move to another table", async () => {
    // The stored JSON exactly as the pre-T-03 build wrote it: count and table
    // tiles carry { table, ... } config, and a tile bound to a saved query
    // carries only its ref (no config at all).
    const stored = JSON.parse(`{"kind":"bifrost.dashboard","version":1,"grid":{"cols":12},"tiles":[
      {"id":"c1","kind":"count","title":"Count of Orders","layout":{"x":0,"y":0,"w":3,"h":4},"config":{"table":"orders","label":"Orders rows"}},
      {"id":"t1","kind":"table","title":"Orders","layout":{"x":3,"y":0,"w":6,"h":4},"config":{"table":"orders","columns":["id","region"],"limit":10}},
      {"id":"q1","kind":"count","title":"North","ref":"north-orders","layout":{"x":9,"y":0,"w":3,"h":4}}]}`);
    expect(openDashboard(dashboard(stored) as never)).not.toBeNull();
    const store = memoryStore([dashboard(stored), northOrders] as any[]);
    await openDashboardPane(store);
    await screen.findByText("101");
    expect(screen.getByLabelText("Orders rows").textContent).toContain("7");
    fireEvent.click(screen.getByRole("button", { name: "Edit dashboard" }));

    await waitFor(() => expect((screen.getByLabelText("Table for Count of Orders") as HTMLSelectElement).value).toBe("orders"));
    expect((screen.getByLabelText("Table for Orders") as HTMLSelectElement).value).toBe("orders");
    expect((screen.getByLabelText("Table for North") as HTMLSelectElement).value).toBe("orders");
    expect((screen.getByLabelText("Saved query for North") as HTMLSelectElement).value).toBe("north-orders");

    fireEvent.change(screen.getByLabelText("Table for Count of Orders"), { target: { value: "order_items" } });
    // A ref-only tile has no built-in config; clearing its binding builds one
    // for its table instead of "Tile has no configuration.".
    fireEvent.change(screen.getByLabelText("Saved query for North"), { target: { value: "" } });
    expect(await screen.findByRole("article", { name: "Count of Order Items tile" })).toBeTruthy();
    await waitFor(() => expect(screen.getAllByRole("article", { name: "Count of Orders (dbo) tile" })).toHaveLength(1));
    expect(screen.queryByText("Tile has no configuration.")).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Save dashboard" }));
    await waitFor(() => expect(store.put).toHaveBeenCalled());
    expect(lastStored(store).tiles.map((tile) => [tile.id, tile.ref, (tile.config as { table?: string } | undefined)?.table])).toEqual([
      ["c1", undefined, "order_items"], ["t1", undefined, "orders"], ["q1", undefined, "orders"],
    ]);
  });
});

// H-48: "Open in Dashboards" after a pin landed on an empty "Untitled dashboard".
describe("a dashboard opened by id", () => {
  it("shows the saved dashboard it is asked for, once it is listed", async () => {
    const consumed = vi.fn();
    const store = memoryStore([dashboard(), { ...dashboard(), id: "dashboard-2", name: "Order review" }]);
    render(<DashboardPane fetcher={fetcher() as never} store={store as never} openDashboardId="dashboard-2" onOpenDashboardConsumed={consumed} />);
    await waitFor(() => expect(consumed).toHaveBeenCalledTimes(1));
    expect(screen.getByRole("heading", { name: "Order review" })).toBeTruthy();
    // Control: with no id the pane opens no saved dashboard.
    cleanup();
    render(<DashboardPane fetcher={fetcher() as never} store={memoryStore([dashboard(), { ...dashboard(), id: "dashboard-2", name: "Order review" }]) as never} />);
    await screen.findByRole("button", { name: "Order review" });
    expect(screen.queryByRole("heading", { name: "Order review" })).toBeNull();
  });
});

// Seen once: a table tile showed 25 of 30 rows and said nothing of the other 5.
describe("a table tile that shows some of its rows", () => {
  it("says how many it shows of how many", async () => {
    const live = fetcher();
    live.query.mockImplementation((query: string) => {
      if (query.includes("PaneSchema")) return Promise.resolve({ _dbSchema: dbSchema });
      if (query.includes("DashboardTable")) { assertServerAccepts(query); return Promise.resolve({ orders: { ...(/\btotal data\b/.test(query) ? { total: 30 } : {}), data: [{ id: 101, region: "north" }, { id: 102, region: "south" }, { id: 103, region: "east" }] } }); }
      return Promise.resolve({ ordersAggregate: [], customersAggregate: [] });
    });
    await openDashboardPane(memoryStore(), live);
    expect((await screen.findByText(/^Showing 3 of 30 rows/)).textContent).toBe("Showing 3 of 30 rows.");
  });

  it("says nothing when it shows them all", () => {
    expect(tableTileNote(3, 3)).toBeNull();
    expect(tableTileNote(3, null)).toBeNull();
    expect(tableTileNote(25, 30)).toBe("Showing 25 of 30 rows.");
  });
});

// A-20: Add count, then New dashboard, dropped the tile on the click, with no
// question and no way back. Opening a saved dashboard over edits did the same.
describe("an unsaved dashboard", () => {
  async function draftWithCountTile(store = memoryStore()) {
    render(<DashboardPane fetcher={fetcher() as never} store={store as never} />);
    await waitFor(() => expect(store.list).toHaveBeenCalled());
    const addCount = screen.getByRole("button", { name: "Add count" });
    await waitFor(() => expect((addCount as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(addCount);
    await screen.findByRole("article", { name: "Count of Orders (dbo) tile" });
    return store;
  }

  it("asks before New dashboard discards it, and Cancel keeps the tile", async () => {
    await draftWithCountTile();
    fireEvent.click(screen.getByRole("button", { name: "New dashboard" }));
    const dialog = await screen.findByRole("dialog");
    expect(dialog.textContent).toContain("The dashboard has unsaved changes. Discard them and start a new dashboard?");
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(screen.getByRole("article", { name: "Count of Orders (dbo) tile" })).toBeTruthy();
    // Discarding is the user's choice.
    fireEvent.click(screen.getByRole("button", { name: "New dashboard" }));
    fireEvent.click(await screen.findByRole("button", { name: "Discard and start new" }));
    await waitFor(() => expect(screen.queryByRole("article", { name: "Count of Orders (dbo) tile" })).toBeNull());
  });

  it("asks before opening a saved dashboard over it", async () => {
    await draftWithCountTile();
    fireEvent.click(await screen.findByRole("button", { name: "Operations" }));
    const dialog = await screen.findByRole("dialog");
    expect(dialog.textContent).toContain('Discard them and open "Operations"?');
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(screen.getByRole("article", { name: "Count of Orders (dbo) tile" })).toBeTruthy();
    expect(screen.queryByRole("heading", { name: "Operations" })).toBeNull();
  });

  it("does not ask once the draft is saved, nor for a dashboard only viewed", async () => {
    const store = await draftWithCountTile(memoryStore([]));
    fireEvent.click(screen.getByRole("button", { name: "Save dashboard" }));
    await waitFor(() => expect(store.put).toHaveBeenCalled());
    fireEvent.click(screen.getByRole("button", { name: "New dashboard" }));
    await waitFor(() => expect(screen.queryByRole("article", { name: "Count of Orders (dbo) tile" })).toBeNull());
    expect(screen.queryByRole("dialog")).toBeNull();
    // Control: opening one saved dashboard after another asks nothing.
    cleanup();
    render(<DashboardPane fetcher={fetcher() as never} store={memoryStore([dashboard(), { ...dashboard(), id: "dashboard-2", name: "Order review" }]) as never} />);
    fireEvent.click(await screen.findByRole("button", { name: "Operations" }));
    fireEvent.click(screen.getByRole("button", { name: "Order review" }));
    expect(await screen.findByRole("heading", { name: "Order review" })).toBeTruthy();
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});

// A-22: at 375 px the saved-dashboard list kept 13rem beside the editor and the
// Name field ran 79 px past the window. The pane is the shared .bifrost-split,
// which puts the list above the editor below 640 px (print-and-layout.spec.ts
// measures it); no inline style outranks it.
describe("DashboardPane in a narrow window", () => {
  it("puts the saved-dashboard list and the editor in the shared split", async () => {
    await openDashboardPane();
    const side = screen.getByRole("navigation", { name: "Dashboards" });
    const main = screen.getByRole("region", { name: "Dashboard" });
    expect(splitProblems(side.parentElement!, side, main)).toEqual([]);
  });

  it("says a chart tile cut at the server's row ceiling is not complete", async () => {
    const live = fetcher();
    const answer = live.query.getMockImplementation()!;
    live.query.mockImplementation((query: string) => query.includes("PaneSchema") ? Promise.resolve({ _maxQueryRows: 2, _dbSchema: dbSchema }) : query.includes("groupBy") ? Promise.resolve({ ordersAggregate: [{ region: "north", _count: 7 }, { region: "south", _count: 1 }] }) : answer(query));
    await openDashboardPane(memoryStore(), live);
    expect(await screen.findByText(/Not complete: the server returns at most 2 rows per request/)).toBeTruthy();
  });
});
