// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ChatPinProposal, ChatView } from "@bifrostql/react/chat";
import type { SavedObject } from "@standardbeagle/edit-db";
import type { PaneColumn, PaneTable } from "../lib/pane-schema";
import { AssistantCards, drillColumns, gridColumn, PinCard, ViewCard, type AssistantCardContext } from "./ViewCards";
import { PROFILE_HEADER, profileFetcher } from "./assistant-fetcher";
import { shownView } from "./view-spec";

/** recharts drawn as one button per bar, each clicking with its own point. */
vi.mock("recharts", async () => {
  const React = await import("react");
  const Data = React.createContext<Array<Record<string, unknown>>>([]);
  const Box = ({ children }: { children?: React.ReactNode }) => <div>{children}</div>;
  const Chart = ({ children, data }: { children?: React.ReactNode; data?: Array<Record<string, unknown>> }) => <Data.Provider value={data ?? []}><div>{children}</div></Data.Provider>;
  const Bar = ({ onClick }: { onClick?: (entry: unknown) => void }) => {
    const data = React.useContext(Data);
    return <div>{data.map((entry, index) => <button type="button" key={index} onClick={() => onClick?.({ payload: entry })}>bar {String(entry.category)}</button>)}</div>;
  };
  return { Area: Box, AreaChart: Chart, Bar, BarChart: Chart, CartesianGrid: Box, Legend: Box, Line: Box, LineChart: Chart, Pie: Box, PieChart: Chart, ResponsiveContainer: Box, Sankey: Box, Tooltip: Box, XAxis: Box, YAxis: Box, Cell: Box, ReferenceLine: Box, ComposedChart: Chart, Treemap: Box, Scatter: Box, ScatterChart: Chart, Funnel: Box, FunnelChart: Chart, LabelList: Box, ZAxis: Box };
});

afterEach(cleanup);

/** The C2 fixtures the server's own tests produce (tests/Shared/chat-view-spec): one wire shape, three suites. */
const fixtureFiles = import.meta.glob<string>("../../../../../tests/Shared/chat-view-spec/*.json", { eager: true, query: "?raw", import: "default" });
const fixture = <T,>(name: string): T => {
  const file = Object.keys(fixtureFiles).find((path) => path.endsWith(`/${name}`));
  if (!file) throw new Error(`No fixture ${name}`);
  return JSON.parse(fixtureFiles[file]) as T;
};
const chartView = fixture<ChatView>("chart.view.json");
const gridView = fixture<ChatView>("grid.view.json");
const pivotView = fixture<ChatView>("pivot.view.json");
const dashboardView = fixture<ChatView>("dashboard.view.json");
const pinProposal = fixture<ChatPinProposal>("pin-proposal.json");

const column = (graphQlName: string, paramType: string, extra: Partial<PaneColumn> = {}): PaneColumn => ({ dbName: graphQlName, graphQlName, label: graphQlName, paramType, ...extra });
const table = (graphQlName: string, columns: PaneColumn[]): PaneTable => ({ schema: "main", dbName: graphQlName, graphQlName, label: graphQlName, columns, foreignLabels: {} });
const TABLES: PaneTable[] = [
  table("order_line", [column("id", "Int", { isPrimaryKey: true }), column("order_date", "String"), column("product_id", "Int"), column("line_total", "Float")]),
  table("sales_order", [column("id", "Int", { isPrimaryKey: true }), column("region", "String"), column("quarter", "String"), column("total", "Float")]),
  table("customer", [column("id", "Int", { isPrimaryKey: true }), column("name", "String")]),
];

type Answer = (query: string, variables: Record<string, unknown> | undefined) => unknown;
/** The GraphQL server behind the cards: answers by the root field each query asks for. */
function server(answer: Answer) {
  return {
    query: vi.fn(async (query: string, variables?: Record<string, unknown>, options?: { headers?: Record<string, string> }) => {
      void options;
      if (query.includes("ChartServerFeatures")) return { dateGrain: { enumValues: [] } };
      return answer(query, variables);
    }),
  };
}
type Server = ReturnType<typeof server>;
const callsTo = (fetcher: Server, field: string) => fetcher.query.mock.calls.filter(([query]) => new RegExp(`\\b${field}\\b`).test(String(query)));

const productRows = (count: number) => Array.from({ length: count }, (_, index) => ({ product_id: index + 1, _sum: { line_total: 1000 - index } }));
/** A grid read (`order_line(...)`) answered with one row. */
const gridAnswer = { order_line: { data: [{ id: 1, order_date: "2025-05-01", product_id: 7, line_total: 10 }], total: 1, offset: 0, next: null } };

function memoryStore(initial: SavedObject[] = []) {
  const objects = [...initial];
  return {
    objects,
    list: vi.fn(async (type: string) => objects.filter((object) => object.type === type)),
    put: vi.fn(async (object: SavedObject) => {
      const saved = { ...object, version: object.version + 1 };
      const index = objects.findIndex((existing) => existing.id === object.id);
      if (index >= 0) objects[index] = saved; else objects.push(saved);
      return saved;
    }),
    get: vi.fn(),
    delete: vi.fn(),
  };
}

function renderCard(node: React.ReactNode, base: Server, extra: Partial<AssistantCardContext> = {}) {
  const context: AssistantCardContext = {
    fetcher: profileFetcher(base as never, "sales"),
    tables: TABLES,
    database: "shop.db",
    profileLabel: "Sales assistant",
    cacheScope: "assistant:sales",
    store: memoryStore() as never,
    ...extra,
  };
  return render(<AssistantCards.Provider value={context}>{node}</AssistantCards.Provider>);
}

const everyCallNamesTheProfile = (fetcher: Server) => {
  expect(fetcher.query.mock.calls.length).toBeGreaterThan(0);
  for (const [, , options] of fetcher.query.mock.calls) expect(options?.headers?.[PROFILE_HEADER]).toBe("sales");
};

describe("view cards", () => {
  it("a chart card reads its groups with the spec's filter as a variable, under the profile, and says where they come from", async () => {
    const fetcher = server((query) => query.includes("order_lineAggregate") ? { order_lineAggregate: productRows(2) } : {});
    renderCard(<ViewCard view={chartView} />, fetcher);
    await screen.findByRole("button", { name: "bar 1" });
    const [[query, variables]] = callsTo(fetcher, "order_lineAggregate");
    expect(query).toBe("query ChartAggregate($filter: TableFilterorder_lineInput) { order_lineAggregate(limit: 11, filter: $filter, groupBy: [product_id], orderBy: [{ measure: sum, column: line_total, direction: desc }]) { product_id _sum { line_total } } }");
    expect(variables).toEqual({ filter: { order_date: { _between: ["2025-04-01", "2025-06-30"] } } });
    everyCallNamesTheProfile(fetcher);
    const card = screen.getByRole("article", { name: "Revenue by product, Q2 2025" });
    expect(card.querySelector("footer")?.textContent).toBe("Live from shop.db, as Sales assistant");
  });

  it("a top-N chart with more groups than N says so and asks for a narrower question", async () => {
    const fetcher = server((query) => query.includes("order_lineAggregate") ? { order_lineAggregate: productRows(11) } : {});
    renderCard(<ViewCard view={chartView} />, fetcher);
    expect((await screen.findByText(/Showing the top 10 groups; more groups exist\./)).textContent).toContain("Ask a narrower question");
    expect(screen.getAllByRole("button", { name: /^bar / })).toHaveLength(10);
  });

  it("a chart with more groups than a chart can draw asks to refine, and draws nothing", async () => {
    const { topN: _topN, orderBy: _orderBy, ...unranked } = chartView.spec as Record<string, unknown>;
    const fetcher = server((query) => query.includes("order_lineAggregate") ? { order_lineAggregate: productRows(101) } : {});
    renderCard(<ViewCard view={{ ...chartView, spec: unranked }} />, fetcher);
    expect((await screen.findByRole("alert")).textContent).toMatch(/Refine/);
    expect(screen.queryByRole("button", { name: /^bar / })).toBeNull();
  });

  it("clicking a bar opens the rows behind it in a grid, filtered with _eq on the bar's key under the spec's own filter", async () => {
    const fetcher = server((query) => query.includes("order_lineAggregate") ? { order_lineAggregate: productRows(2) } : /\border_line\b/.test(query) ? gridAnswer : {});
    renderCard(<ViewCard view={chartView} />, fetcher);
    fireEvent.click(await screen.findByRole("button", { name: "bar 2" }));
    const drill = await screen.findByRole("region", { name: "Rows for 2" });
    await within(drill).findByText("2025-05-01");
    const [, variables] = callsTo(fetcher, "order_line").slice(-1)[0];
    expect(JSON.stringify(variables)).toContain('"product_id":{"_eq":2}');
    expect(JSON.stringify(variables)).toContain('"order_date":{"_gte":"2025-04-01","_lte":"2025-06-30"}');
    everyCallNamesTheProfile(fetcher);
  });

  it("a grid card reads one page of its table with its filter and sort, under the profile", async () => {
    const fetcher = server((query) => /\border_line\b/.test(query) ? gridAnswer : {});
    renderCard(<ViewCard view={gridView} />, fetcher);
    await screen.findByText("2025-05-01");
    const [query, variables] = callsTo(fetcher, "order_line")[0];
    expect(query).toMatch(/order_line\(/);
    expect(query).toMatch(/\bline_total\b/);
    expect(variables).toEqual({ filter: { product_id: { _eq: 7 } } });
    expect(query).toContain("sort: [order_date_desc]");
    expect(query).toContain("limit: 25");
    everyCallNamesTheProfile(fetcher);
    expect(screen.getByRole("article", { name: "Order lines for product 7" }).querySelector("footer")?.textContent).toBe("Live from shop.db, as Sales assistant");
  });

  it("a pivot card asks the server for the cross-tab and draws it", async () => {
    const fetcher = server((query) => query.includes("sales_orderPivot")
      ? { sales_orderPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1", "Q2"], rows: [{ region: "West", cells: { Q1: 1200, Q2: null } }], truncated: false } }
      : {});
    renderCard(<ViewCard view={pivotView} />, fetcher);
    await screen.findByText("West");
    const [[query, variables]] = callsTo(fetcher, "sales_orderPivot");
    expect(query).toBe("query Pivot { sales_orderPivot(rowKeys: [region], pivotColumn: quarter, valueColumn: total, aggregate: sum) }");
    expect(variables).toEqual({});
    everyCallNamesTheProfile(fetcher);
  });

  const salesAnswer: Answer = (query, variables) => {
    if (query.includes("sales_orderAggregate")) return { sales_orderAggregate: [{ region: "West", _sum: { total: 10 } }, { region: "East", _sum: { total: 4 } }] };
    if (/\bsales_order\b/.test(query)) {
      const west = JSON.stringify(variables ?? {}).includes('"West"');
      return { sales_order: { data: west ? [{ id: 1, region: "West" }] : [{ id: 1, region: "West" }, { id: 2, region: "East" }], total: west ? 1 : 2, offset: 0, next: null } };
    }
    if (/\bcustomer\b/.test(query)) return { customer: { data: [{ id: 1, name: "Ada" }], total: 1, offset: 0, next: null } };
    return {};
  };

  it("a dashboard card draws every tile live, under the profile", async () => {
    const fetcher = server(salesAnswer);
    renderCard(<ViewCard view={dashboardView} />, fetcher);
    const card = screen.getByRole("article", { name: "Q2 review" });
    await within(card).findByRole("button", { name: "bar West" });
    await within(card).findByText("Ada");
    const [[query, variables]] = callsTo(fetcher, "sales_orderAggregate");
    expect(query).toContain("sales_orderAggregate(");
    expect(query).toContain("groupBy: [region]");
    expect(variables).toEqual({});
    expect(callsTo(fetcher, "customer")).not.toHaveLength(0);
    everyCallNamesTheProfile(fetcher);
    expect(card.querySelector(":scope > footer")?.textContent).toBe("Live from shop.db, as Sales assistant");
  });

  it("a bar click in a dashboard card re-queries the other tile on that table with _eq", async () => {
    const fetcher = server(salesAnswer);
    const tiles = (dashboardView.spec as { tiles: Array<Record<string, unknown>> }).tiles;
    const sameTable = { ...dashboardView, spec: { title: "Q2 review", tiles: [tiles[0], { ...tiles[1], title: "Orders", spec: { table: "sales_order", columns: ["id", "region"], pageSize: 25 } }] } };
    renderCard(<ViewCard view={sameTable} />, fetcher);
    const card = screen.getByRole("article", { name: "Q2 review" });
    const orders = await within(card).findByRole("article", { name: "Orders tile" });
    await within(orders).findByText("East");
    const before = callsTo(fetcher, "sales_order").length;
    fireEvent.click(within(card).getByRole("button", { name: "bar West" }));
    await waitFor(() => expect(within(orders).queryByText("East")).toBeNull());
    const after = callsTo(fetcher, "sales_order").slice(before);
    expect(after.length).toBeGreaterThan(0);
    expect(JSON.stringify(after.slice(-1)[0][1])).toContain('"region":{"_eq":"West"}');
    expect(callsTo(fetcher, "sales_orderAggregate")).toHaveLength(1);
    everyCallNamesTheProfile(fetcher);
  });

  it("a tampered spec renders the refusal card and queries nothing", () => {
    const fetcher = server(() => ({}));
    const tampered = { ...chartView, spec: { ...(chartView.spec as Record<string, unknown>), source: { kind: "table", table: "x){" } } };
    renderCard(<ViewCard view={tampered} />, fetcher);
    expect(screen.getByRole("alert").textContent).toContain("This view could not be shown.");
    expect(document.body.textContent).not.toContain("x){");
    expect(fetcher.query).not.toHaveBeenCalled();
  });

  it.each([
    ["a grid table", { ...gridView, spec: { ...(gridView.spec as Record<string, unknown>), table: "x){" } }],
    ["a grid filter type of another table", { ...gridView, spec: { ...(gridView.spec as Record<string, unknown>), filterType: "TableFiltercustomerInput" } }],
    ["a dashboard tile", { ...dashboardView, spec: { title: "x", tiles: [{ id: "t", kind: "table", title: "t", spec: { table: "x){", columns: ["id"] }, layout: { x: 0, y: 0, w: 6, h: 4 } }] } }],
    ["a filter key", { ...gridView, spec: { ...(gridView.spec as Record<string, unknown>), filter: { "id) { secret }": { _eq: 1 } } } }],
  ])("refuses %s that is not a GraphQL name", (_name, view) => {
    expect(shownView(view as ChatView)).toBeNull();
  });
});

describe("the pin card", () => {
  it("saves a normal dashboard whose tile spec equals the view's, only on the user's click", async () => {
    const store = memoryStore();
    renderCard(<PinCard pin={pinProposal} view={chartView} />, server(() => ({})), { store: store as never });
    expect(screen.getByRole("heading").textContent).toBe("Pin “Top products” to “Q2 review”?");
    expect(store.put).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Pin to “Q2 review”" }));
    expect((await screen.findByRole("status")).textContent).toBe("Pinned. “Q2 review” is in the Dashboards pane.");
    expect(store.put).toHaveBeenCalledTimes(1);
    const saved = store.objects[0];
    expect(saved).toMatchObject({ type: "dashboard", name: "Q2 review" });
    const definition = saved.definition as { kind: string; tiles: Array<{ kind: string; title: string; config: unknown }> };
    expect(definition.kind).toBe("bifrost.dashboard");
    expect(definition.tiles).toHaveLength(1);
    expect(definition.tiles[0]).toMatchObject({ kind: "chart", title: "Top products" });
    expect(definition.tiles[0].config).toEqual(chartView.spec);
  });

  it("appends to the dashboard of that name, below its tiles", async () => {
    const store = memoryStore();
    renderCard(<PinCard pin={pinProposal} view={chartView} />, server(() => ({})), { store: store as never });
    fireEvent.click(screen.getByRole("button", { name: "Pin to “Q2 review”" }));
    await screen.findByRole("status");
    cleanup();
    renderCard(<PinCard pin={{ ...pinProposal, dashboard: "q2 REVIEW", title: "Lines" }} view={gridView} />, server(() => ({})), { store: store as never });
    fireEvent.click(screen.getByRole("button", { name: "Pin to “q2 REVIEW”" }));
    await screen.findByRole("status");
    expect(store.objects).toHaveLength(1);
    const tiles = (store.objects[0].definition as { tiles: Array<{ kind: string; layout: { y: number }; config: Record<string, unknown> }> }).tiles;
    expect(tiles.map((tile) => tile.kind)).toEqual(["chart", "table"]);
    expect(tiles[1].layout.y).toBe(6);
    expect(tiles[1].config).toMatchObject({ table: "order_line", columns: ["id", "order_date", "product_id", "line_total"], filter: { product_id: { _eq: 7 } } });
  });

  it("Not now saves nothing", () => {
    const store = memoryStore();
    renderCard(<PinCard pin={pinProposal} view={chartView} />, server(() => ({})), { store: store as never });
    fireEvent.click(screen.getByRole("button", { name: "Not now" }));
    expect(screen.getByRole("status").textContent).toBe("Not pinned.");
    expect(store.put).not.toHaveBeenCalled();
  });

  it("refuses a pin whose view was tampered with, and offers no button", () => {
    const tampered = { ...chartView, spec: { ...(chartView.spec as Record<string, unknown>), source: { kind: "table", table: "x){" } } };
    renderCard(<PinCard pin={pinProposal} view={tampered} />, server(() => ({})));
    expect(screen.getByRole("alert").textContent).toContain("This view could not be shown.");
    expect(screen.queryByRole("button", { name: /Pin to/ })).toBeNull();
  });
});

// H-46: "Show rows" under "Sum of total" showed the table's first eight columns, Total not among them.
describe("drill-through columns", () => {
  const wide = table("sales_order", [
    column("id", "Int", { isPrimaryKey: true }),
    ...["a", "b", "c", "d", "e", "f", "g", "h"].map((name) => column(name, "String")),
    column("photo", "String", { dbType: "varbinary" }),
    column("total", "Float"),
  ]);

  it("shows the keys and the measured and grouped columns first, past the first eight", () => {
    const shown = drillColumns(wide, ["region_missing", "h", "total"]);
    expect(shown.slice(0, 3)).toEqual(["id", "h", "total"]);
    expect(shown).toHaveLength(8);
    expect(shown).not.toContain("photo");
  });

  it("keeps every wanted column even past eight", () => {
    const shown = drillColumns(wide, ["a", "b", "c", "d", "e", "f", "g", "h", "total"]);
    expect(shown).toEqual(["id", "a", "b", "c", "d", "e", "f", "g", "h", "total"]);
  });

  it("selects a foreign key's link label with the key", () => {
    const orders = { ...table("order_line", [column("id", "Int", { isPrimaryKey: true }), column("customer_id", "Int")]), foreignLabels: { customer_id: { field: "customer", labelColumn: "name" } } };
    expect(gridColumn(orders, "customer_id").selection).toEqual(["customer_id", { name: "customer", fields: ["name"] }]);
    // Control: a plain column selects itself.
    expect(gridColumn(orders, "id").selection).toBeUndefined();
  });

  it("brings the rows behind a bar into view", async () => {
    const scrolled = vi.fn();
    const original = Element.prototype.scrollIntoView;
    Element.prototype.scrollIntoView = scrolled;
    try {
      const fetcher = server((query) => query.includes("order_lineAggregate") ? { order_lineAggregate: productRows(2) } : /\border_line\b/.test(query) ? gridAnswer : {});
      renderCard(<ViewCard view={chartView} />, fetcher);
      fireEvent.click(await screen.findByRole("button", { name: "bar 2" }));
      const drill = await screen.findByRole("region", { name: "Rows for 2" });
      await waitFor(() => expect(scrolled.mock.contexts).toContain(drill));
    } finally {
      Element.prototype.scrollIntoView = original;
    }
  });

  it("reads a NULL cell as (null), and a foreign key by its linked row", async () => {
    const tables = [{ ...TABLES[0], foreignLabels: { product_id: { field: "product", labelColumn: "name" } } }, ...TABLES.slice(1)];
    const fetcher = server((query) => /\border_line\b/.test(query)
      ? { order_line: { data: [{ id: 1, order_date: null, product_id: 7, product: { name: "Peat" }, line_total: 10 }], total: 1, offset: 0, next: null } }
      : {});
    renderCard(<ViewCard view={gridView} />, fetcher, { tables });
    expect(await screen.findByText("Peat")).toBeTruthy();
    expect(screen.getByText("(null)")).toBeTruthy();
    const [query] = callsTo(fetcher, "order_line")[0];
    expect(query).toMatch(/\bproduct \{\s*name\s*\}/);
    expect(query).toMatch(/\bproduct_id\b/);
  });

  it("keeps a NULL cell, an empty-string cell and marker-like text apart: (null), (empty), 'NULL'", async () => {
    const row = (id: number, orderDate: string | null) => ({ id, order_date: orderDate, product_id: 7, line_total: 10 });
    const fetcher = server((query) => /\border_line\b/.test(query)
      ? { order_line: { data: [row(1, null), row(2, ""), row(3, "NULL"), row(4, "(null)"), row(5, "2025-05-01")], total: 5, offset: 0, next: null } }
      : {});
    renderCard(<ViewCard view={gridView} />, fetcher);
    await screen.findByText("2025-05-01");
    const dates = screen.getAllByRole("row").slice(1).map((tr) => within(tr).getAllByRole("cell")[1]);
    expect(dates.map((cell) => cell.textContent)).toEqual(["(null)", "(empty)", "'NULL'", "'(null)'", "2025-05-01"]);
    // The two markers are drawn as markers; text, even marker-like text, is not.
    expect(dates.map((cell) => cell.querySelector(".assistant-grid__null") !== null)).toEqual([true, true, false, false, false]);
  });
});

// H-50 and H-48: the Assistant's ways out kept neither the card's title nor the saved dashboard.
describe("open in another pane", () => {
  it("opens a chart card in Charts under the card's title", async () => {
    const onOpenChart = vi.fn();
    const fetcher = server((query) => query.includes("order_lineAggregate") ? { order_lineAggregate: productRows(2) } : {});
    renderCard(<ViewCard view={chartView} />, fetcher, { onOpenChart });
    fireEvent.click(await screen.findByRole("button", { name: "Open in Charts" }));
    expect(onOpenChart).toHaveBeenCalledWith(chartView.spec, "Revenue by product, Q2 2025");
  });

  it("opens a pivot card in Pivot under the card's title", async () => {
    const onOpenPivot = vi.fn();
    const fetcher = server((query) => query.includes("sales_orderPivot")
      ? { sales_orderPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1"], rows: [{ region: "West", cells: { Q1: 1200 } }], truncated: false } }
      : {});
    renderCard(<ViewCard view={pivotView} />, fetcher, { onOpenPivot });
    fireEvent.click(await screen.findByRole("button", { name: "Open in Pivot" }));
    expect(onOpenPivot).toHaveBeenCalledWith(expect.objectContaining({ valueColumn: "total", aggregate: "sum" }), "Revenue by region and quarter");
  });

  it("opens the dashboard a pin saved to, by its id", async () => {
    const onOpenDashboards = vi.fn();
    const store = memoryStore();
    renderCard(<PinCard pin={pinProposal} view={chartView} />, server(() => ({})), { store: store as never, onOpenDashboards });
    fireEvent.click(screen.getByRole("button", { name: "Pin to “Q2 review”" }));
    fireEvent.click(await screen.findByRole("button", { name: "Open in Dashboards" }));
    expect(onOpenDashboards).toHaveBeenCalledWith(store.objects[0].id);
  });

  it("opens the dashboard a dashboard card saved, by its id", async () => {
    const onOpenDashboards = vi.fn();
    const store = memoryStore();
    renderCard(<ViewCard view={dashboardView} />, server(() => ({})), { store: store as never, onOpenDashboards });
    fireEvent.click(screen.getByRole("button", { name: "Save to Dashboards" }));
    fireEvent.click(await screen.findByRole("button", { name: "Open in Dashboards" }));
    expect(store.objects).toHaveLength(1);
    expect(onOpenDashboards).toHaveBeenCalledWith(store.objects[0].id);
  });
});
