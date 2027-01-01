// @vitest-environment jsdom
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup } from "@testing-library/react";
import { PANE_SCHEMA_QUERY } from "../lib/pane-schema";
import { ChartPane } from "./ChartPane";
import type { ChartDefinition } from "./chart-model";

vi.mock("recharts", async () => {
  const { cloneElement } = await import("react");
  const Box = ({ children }: { children?: React.ReactNode }) => <div>{children}</div>;
  const SankeyBox = ({ children }: { children?: React.ReactNode }) => <div data-testid="sankey">{children}</div>;
  // Bar surfaces its click contract: recharts invokes onClick with the entry
  // whose payload carries the mapped point ({ category, key, ...values }); the
  // mock hands over the first point the BarChart was given.
  const shown = globalThis as unknown as { chartPoints?: Array<Record<string, unknown>> };
  const BarChart = ({ data, children }: { data?: Array<Record<string, unknown>>; children?: React.ReactNode }) => { shown.chartPoints = data; return <div>{children}</div>; };
  const Bar = ({ onClick }: { onClick?: (entry: unknown) => void }) =>
    <button data-testid="bar" onClick={() => onClick?.({ payload: shown.chartPoints?.[0] })} />;
  // XAxis surfaces its tick contract: the interval it was given, and its tick
  // element cloned as recharts clones it, here with a long category. It also
  // lists each point's category, as its ticks would.
  const XAxis = ({ interval, tick }: { interval?: unknown; tick?: React.ReactElement }) => <>
    <svg data-testid="x-axis" data-interval={String(interval)}>{tick && cloneElement(tick, { x: 10, y: 10, payload: { value: "Northern Territory warehouse" } } as never)}</svg>
    <ul aria-label="Categories">{(shown.chartPoints ?? []).map((point, index) => <li key={index}>{String(point.category)}</li>)}</ul>
  </>;
  return { Area: Box, AreaChart: Box, Bar, BarChart, CartesianGrid: Box, Legend: Box, Line: Box, LineChart: Box, Pie: Box, PieChart: Box, ResponsiveContainer: Box, Sankey: SankeyBox, Tooltip: Box, XAxis, YAxis: Box };
});

afterEach(cleanup);

const initial: ChartDefinition = {
  kind: "bifrost.chart", version: 1, source: { kind: "table", table: "orders" }, dimensions: ["region"], measures: [{ op: "count" }], chartType: "line", limit: 100,
};
const schema = { _dbSchema: [{ graphQlName: "orders", columns: [{ graphQlName: "region" }, { graphQlName: "amount" }] }] };

function fetcher() {
  return { query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema") ? schema : { ordersAggregate: [{ region: "north", _count: 2 }] })) };
}

describe("ChartPane", () => {
  it("loads the declared _dbSchema shape and renders schema-derived picker choices", async () => {
    const liveFetcher = fetcher();
    render(<ChartPane fetcher={liveFetcher as never} initialDefinition={initial} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);

    await screen.findByRole("option", { name: "Orders" });
    expect(liveFetcher.query.mock.calls[0][0]).toBe(PANE_SCHEMA_QUERY);
    // Column labels, not GraphQL names; the option values stay the names.
    expect((screen.getByRole("option", { name: "Region" }) as HTMLOptionElement).value).toBe("region");
    expect(screen.getByRole("option", { name: "Amount" })).toBeTruthy();
    expect(screen.queryByRole("option", { name: "region" })).toBeNull();
  });

  // 213cf469's sibling: the chart ran its aggregate once per definition, so a
  // change made elsewhere never reached it without editing the chart.
  it("re-runs the aggregate on Refresh", async () => {
    const liveFetcher = fetcher();
    render(<ChartPane fetcher={liveFetcher as never} initialDefinition={initial} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    const aggregateCalls = () => liveFetcher.query.mock.calls.filter(([q]) => String(q).includes("Aggregate")).length;
    await waitFor(() => expect(aggregateCalls()).toBe(1));

    fireEvent.click(screen.getByRole("button", { name: "Refresh chart data" }));
    await waitFor(() => expect(aggregateCalls()).toBe(2));
  });

  it("shows the flow-to picker only for sankey, groups by both dimensions, and renders the sankey", async () => {
    const liveFetcher = {
      query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema")
        ? { _dbSchema: [{ graphQlName: "search_conversions", columns: [{ graphQlName: "searched_category" }, { graphQlName: "purchased_category" }] }] }
        : { search_conversionsAggregate: [{ searched_category: "Electronics", purchased_category: "Books", _count: 13 }] })),
    };
    render(<ChartPane fetcher={liveFetcher as never} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByRole("option", { name: "Search Conversions" });

    expect(screen.queryByLabelText("Sankey target dimension")).toBeNull();
    fireEvent.change(screen.getByLabelText("Chart type"), { target: { value: "sankey" } });
    fireEvent.change(screen.getByLabelText("Chart table"), { target: { value: "search_conversions" } });
    fireEvent.change(screen.getByLabelText("Chart dimension"), { target: { value: "searched_category" } });
    fireEvent.change(screen.getByLabelText("Sankey target dimension"), { target: { value: "purchased_category" } });

    await screen.findByTestId("sankey");
    const aggregate = liveFetcher.query.mock.calls.map((call) => call[0]).find((q: string) => q.includes("Aggregate"));
    expect(aggregate).toContain("groupBy: [searched_category, purchased_category]");
  });

  it("drills a clicked bar through onDrill as the dimension's grid filter", async () => {
    // The reverse of Visualize: a chart element click hands the shell the
    // table plus grid-shaped filters, so exploration and visualization
    // navigate BOTH ways.
    const onDrill = vi.fn();
    render(<ChartPane fetcher={fetcher() as never} initialDefinition={{ ...initial, chartType: "bar" }} onDrill={onDrill} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);

    fireEvent.click(await screen.findByTestId("bar"));

    expect(onDrill).toHaveBeenCalledWith("orders", [{ column: "region", operator: "_eq", value: "north" }]);
  });

  // T-05: recharts' default interval culled overlapping category labels, so a
  // dashboard tile named two of six bars. Every category keeps a tick, and a
  // label too long for the axis keeps its full name in a <title>.
  it("keeps a tick for every category and titles a shortened label", async () => {
    render(<ChartPane fetcher={fetcher() as never} initialDefinition={{ ...initial, chartType: "bar" }} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    const axis = await screen.findByTestId("x-axis");
    expect(axis.getAttribute("data-interval")).toBe("0");
    const tick = axis.querySelector("text");
    expect(tick?.querySelector("title")?.textContent ?? tick?.textContent).toBe("Northern Territory warehouse");
  });

  it("saves and visibly reloads the exact chart definition through query saved objects", async () => {
    const saved: any[] = [];
    const store = {
      list: vi.fn().mockImplementation(async () => saved),
      put: vi.fn().mockImplementation(async (object) => { const result = { ...object, version: 1 }; saved.push(result); return result; }),
    };
    render(<ChartPane fetcher={fetcher() as never} initialDefinition={initial} store={store as never} />);

    fireEvent.change(screen.getByLabelText("Chart name"), { target: { value: "Regional revenue" } });
    fireEvent.click(screen.getByRole("button", { name: "Save chart" }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0]).toMatchObject({ type: "query", name: "Regional revenue", definition: initial });
    await screen.findByRole("option", { name: "Regional revenue" });

    fireEvent.change(screen.getByLabelText("Chart type"), { target: { value: "bar" } });
    expect((screen.getByLabelText("Chart type") as HTMLSelectElement).value).toBe("bar");
    // The changed type is unsaved: opening the saved chart asks first (A-20's sibling).
    fireEvent.change(screen.getByLabelText("Open saved chart"), { target: { value: saved[0].id } });
    fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Discard and open" }));
    await waitFor(() => expect((screen.getByLabelText("Chart type") as HTMLSelectElement).value).toBe("line"));
    expect((screen.getByLabelText("Chart dimension") as HTMLSelectElement).value).toBe("region");
  });

  it("re-saves an opened chart in place instead of duplicating it", async () => {
    const saved: any[] = [{ id: "chart-1", type: "query", name: "Regional", version: 3, definition: initial }];
    const store = {
      list: vi.fn().mockImplementation(async () => saved),
      put: vi.fn().mockImplementation(async (object) => ({ ...object, version: (object.version ?? 0) + 1 })),
    };
    render(<ChartPane fetcher={fetcher() as never} store={store as never} />);
    await screen.findByRole("option", { name: "Regional" });
    fireEvent.change(screen.getByLabelText("Open saved chart"), { target: { value: "chart-1" } });
    fireEvent.change(screen.getByLabelText("Chart type"), { target: { value: "bar" } });
    fireEvent.click(screen.getByRole("button", { name: "Save chart" }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0]).toMatchObject({ id: "chart-1", version: 3 });
  });

  it("drops a Visualize-seeded filter when the table changes", async () => {
    const seeded: ChartDefinition = { ...initial, source: { kind: "table", table: "orders", filter: { region: { _eq: "north" } }, filterType: "TableFilterordersInput" } };
    const live = { query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema")
      ? { _dbSchema: [...schema._dbSchema, { graphQlName: "customers", columns: [{ graphQlName: "city" }] }] }
      : { ordersAggregate: [], customersAggregate: [{ city: "Oslo", _count: 1 }] })) };
    render(<ChartPane fetcher={live as never} initialDefinition={seeded} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByRole("option", { name: "Customers" });
    fireEvent.change(screen.getByLabelText("Chart table"), { target: { value: "customers" } });
    fireEvent.change(screen.getByLabelText("Chart dimension"), { target: { value: "city" } });
    await waitFor(() => expect(live.query.mock.calls.some(([q]) => String(q).includes("customersAggregate"))).toBe(true));
    const call = (live.query.mock.calls as unknown as Array<[string, Record<string, unknown>?]>).find(([q]) => String(q).includes("customersAggregate"))!;
    expect(call[0]).not.toContain("TableFilterordersInput");
    expect(call[1]?.filter).toBeUndefined();
  });

  // UI-035: an incomplete chart left the previous chart on screen, a Sum with
  // no column drew a "sum:undefined" series, and Save said only "Invalid chart
  // definition.".
  it("clears the previous chart and says what is missing when the chart becomes incomplete", async () => {
    const { container } = render(<ChartPane fetcher={fetcher() as never} initialDefinition={initial} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await waitFor(() => expect(container.querySelector(".bifrost-chart-preview")).not.toBeNull());

    fireEvent.change(screen.getByLabelText("Chart type"), { target: { value: "sankey" } });

    expect((await screen.findByText(/Choose a Flow to column/)).getAttribute("role")).toBe("status");
    expect(container.querySelector(".bifrost-chart-preview")).toBeNull();
  });

  it("refuses to save an incomplete measure and names the missing column", async () => {
    const store = { list: vi.fn().mockResolvedValue([]), put: vi.fn() };
    const { container } = render(<ChartPane fetcher={fetcher() as never} initialDefinition={initial} store={store as never} />);
    await waitFor(() => expect(container.querySelector(".bifrost-chart-preview")).not.toBeNull());

    fireEvent.change(screen.getByLabelText("Measure operation"), { target: { value: "sum" } });
    expect(await screen.findByText("Choose a column for the Sum measure.")).toBeTruthy();
    expect(container.querySelector(".bifrost-chart-preview")).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Save chart" }));
    expect((await screen.findByRole("alert")).textContent).toBe("The chart can't be saved yet. Choose a column for the Sum measure.");
    expect(store.put).not.toHaveBeenCalled();
  });

  it("deletes a saved chart after an in-app confirm", async () => {
    const saved: any[] = [{ id: "chart-1", type: "query", name: "Regional", version: 3, definition: initial }];
    const store = { list: vi.fn().mockImplementation(async () => saved), remove: vi.fn().mockResolvedValue(undefined) };
    render(<ChartPane fetcher={fetcher() as never} store={store as never} />);
    await screen.findByRole("option", { name: "Regional" });
    fireEvent.change(screen.getByLabelText("Open saved chart"), { target: { value: "chart-1" } });

    fireEvent.click(screen.getByRole("button", { name: "Delete chart" }));
    const dialog = await screen.findByRole("dialog", { name: "Delete chart?" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    await waitFor(() => expect(store.remove).toHaveBeenCalledWith("query", "chart-1"));
    await waitFor(() => expect(screen.queryByRole("option", { name: "Regional" })).toBeNull());
  });

  // R1-24: saving a new chart under a name already saved added a second entry
  // with the same name ("Price by product" twice in the open list).
  it("asks before a new chart takes a saved chart's name, and replaces that one", async () => {
    const saved: any[] = [{ id: "chart-1", type: "query", name: "Regional", version: 3, definition: initial }];
    const store = { list: vi.fn().mockImplementation(async () => saved), put: vi.fn(async (object: any) => ({ ...object, version: object.version + 1 })) };
    const { container } = render(<ChartPane fetcher={fetcher() as never} initialDefinition={initial} store={store as never} />);
    await screen.findByRole("option", { name: "Regional" });
    await waitFor(() => expect(container.querySelector(".bifrost-chart-preview")).not.toBeNull());
    fireEvent.change(screen.getByLabelText("Chart name"), { target: { value: "regional " } });

    // Declined: nothing is written.
    fireEvent.click(screen.getByRole("button", { name: "Save chart" }));
    fireEvent.click(within(await screen.findByRole("dialog", { name: 'Replace "Regional"?' })).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(store.put).not.toHaveBeenCalled();

    // Replaced: written over the saved chart's id and version, one entry left.
    fireEvent.click(screen.getByRole("button", { name: "Save chart" }));
    fireEvent.click(within(await screen.findByRole("dialog", { name: 'Replace "Regional"?' })).getByRole("button", { name: "Replace" }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0]).toMatchObject({ id: "chart-1", version: 3 });
    await waitFor(() => expect(screen.getAllByRole("option", { name: /regional/i })).toHaveLength(1));
  });

  it("shows a schema load failure instead of empty pickers", async () => {
    const live = { query: vi.fn(() => Promise.reject(new Error("schema offline"))) };
    render(<ChartPane fetcher={live as never} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    expect((await screen.findByRole("alert")).textContent).toContain("schema offline");
  });

  // T-02's sibling: a chart on a foreign key drew one bar per customer id.
  it("names a foreign-key category by its linked row's label, and drills to the key", async () => {
    const fkSchema = { _dbSchema: [
      { graphQlName: "orders", primaryKeys: ["id"], labelColumn: "id", columns: [{ graphQlName: "id" }, { graphQlName: "customer_id", dbType: "int" }], singleJoins: [{ fieldName: "customer", sourceColumnNames: ["customer_id"], destinationTable: "customers", destinationColumnNames: ["id"] }] },
      { graphQlName: "customers", primaryKeys: ["id"], labelColumn: "name", columns: [{ graphQlName: "id" }, { graphQlName: "name" }] },
    ] };
    const query = vi.fn(async (text: string, variables?: Record<string, unknown>) => {
      if (text.includes("PaneSchema")) return fkSchema;
      if (text.includes("ForeignLabels")) {
        expect(variables).toEqual({ filter: { id: { _in: [7, 9] } }, limit: 2 });
        return { customers: { data: [{ key: 7, label: "Ada Lovelace" }, { key: 9, label: "Grace Hopper" }] } };
      }
      return { ordersAggregate: [{ customer_id: 7, _count: 2 }, { customer_id: 9, _count: 1 }, { customer_id: null, _count: 1 }] };
    });
    const onDrill = vi.fn();
    render(<ChartPane fetcher={{ query } as never} initialDefinition={{ ...initial, dimensions: ["customer_id"], chartType: "bar" }} onDrill={onDrill} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByText("Ada Lovelace");
    expect(within(screen.getByRole("list", { name: "Categories" })).getAllByRole("listitem").map((item) => item.textContent)).toEqual(["Ada Lovelace", "Grace Hopper", "(null)"]);
    fireEvent.click(screen.getByTestId("bar"));
    expect(onDrill).toHaveBeenCalledWith("orders", [{ column: "customer_id", operator: "_eq", value: "7" }]);
    // The schema answers first, so the aggregate runs once.
    expect(query.mock.calls.filter(([text]) => String(text).includes("Aggregate"))).toHaveLength(1);
  });

  // A chart over a timestamp grouped by each distinct instant: past 100 of them
  // it said "Too many categories" before the client could bucket them by month.
  it("charts a timestamp with more than 100 distinct instants by month, bucketed by the server", async () => {
    const timeSchema = { _dbSchema: [{ graphQlName: "orders", columns: [{ graphQlName: "placed_at", dbType: "datetime2", supportsDateGrain: true }, { graphQlName: "amount" }] }] };
    // 150 distinct instants through 2025: what a groupBy on the column returns (cap+1 of them).
    const instants = Array.from({ length: 150 }, (_, i) => ({ placed_at: new Date(Date.UTC(2025, 0, 1) + i * 2 * 86_400_000 + i * 60_000).toISOString().slice(0, 19), _count: 1 }));
    const query = vi.fn(async (text: string) => {
      if (text.includes("PaneSchema")) return timeSchema;
      if (text.includes("grain: year")) return { ordersAggregate: [{ placed_at: "2025-01-01T00:00:00", _count: 150 }] };
      if (text.includes("grain: month")) return { ordersAggregate: Array.from({ length: 10 }, (_, m) => ({ placed_at: `2025-${String(m + 1).padStart(2, "0")}-01T00:00:00`, _count: 15 })) };
      return { ordersAggregate: instants.slice(0, 101) };
    });
    const onDrill = vi.fn();
    render(<ChartPane fetcher={{ query } as never} initialDefinition={{ ...initial, dimensions: ["placed_at"], chartType: "bar" }} onDrill={onDrill} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    const month = (m: number) => new Intl.DateTimeFormat(undefined, { month: "short", year: "numeric", timeZone: "UTC" }).format(new Date(Date.UTC(2025, m, 1)));
    await screen.findByText(month(0));
    expect(screen.queryByText(/Too many categories/)).toBeNull();
    expect(within(screen.getByRole("list", { name: "Categories" })).getAllByRole("listitem").map((item) => item.textContent)).toEqual(Array.from({ length: 10 }, (_, m) => month(m)));
    // The chart never asked for one group per instant.
    expect(query.mock.calls.some(([text]) => String(text).includes("groupBy:"))).toBe(false);
    fireEvent.click(screen.getByTestId("bar"));
    expect(onDrill).toHaveBeenCalledWith("orders", [{ column: "placed_at", operator: "_between", value: ["2025-01-01T00:00:00", "2025-01-31T23:59:59.999"] }]);
  });
});

// A-20's sibling: New chart dropped the chart being built on the click.
describe("an unsaved chart", () => {
  it("asks before New chart discards it, and keeps it on Cancel", async () => {
    render(<ChartPane fetcher={fetcher() as never} initialDefinition={initial} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    fireEvent.change(await screen.findByLabelText("Chart type"), { target: { value: "bar" } });
    fireEvent.click(screen.getByRole("button", { name: "New chart" }));
    const dialog = await screen.findByRole("dialog");
    expect(dialog.textContent).toContain("The chart has unsaved changes. Discard them and start a new chart?");
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect((screen.getByLabelText("Chart type") as HTMLSelectElement).value).toBe("bar");
  });

  it("starts a new chart at once when nothing changed", async () => {
    render(<ChartPane fetcher={fetcher() as never} initialDefinition={initial} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByLabelText("Chart type");
    fireEvent.click(screen.getByRole("button", { name: "New chart" }));
    expect(screen.queryByRole("dialog")).toBeNull();
    await waitFor(() => expect((screen.getByLabelText("Chart name") as HTMLInputElement).value).toBe("Untitled chart"));
  });
});

// The KPI/gauge Target box turned text it could not read ("1e", which the
// browser reports as "" with validity.badInput) into no target, silently. It is
// the refusing decimal box now: it keeps 50 and says why; "" is a real blank.
describe("chart target", () => {
  it("keeps the last target for text that is not a number, takes a decimal, and clears on a real blank", async () => {
    const kpi = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, dimension: { column: "region" }, measures: [{ op: "count" }], chartType: "kpi", target: 50 } as unknown as ChartDefinition;
    render(<ChartPane fetcher={fetcher() as never} initialDefinition={kpi} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    const target = await screen.findByRole("spinbutton", { name: "Chart target" }) as HTMLInputElement;
    expect(target.value).toBe("50");
    Object.defineProperty(target, "validity", { configurable: true, value: { badInput: true } });
    fireEvent.change(target, { target: { value: "" } });
    expect(target.getAttribute("aria-invalid")).toBe("true");
    expect(screen.getByRole("alert").textContent).toBe("Target must be a number, or blank. Keeping 50.");
    fireEvent.blur(target);
    expect(target.value).toBe("50");
    Object.defineProperty(target, "validity", { configurable: true, value: { badInput: false } });
    fireEvent.change(target, { target: { value: "12.5" } });
    expect(target.getAttribute("aria-invalid")).toBeNull();
    expect(target.value).toBe("12.5");
    fireEvent.change(target, { target: { value: "" } });
    expect(target.getAttribute("aria-invalid")).toBeNull();
    expect(screen.queryByRole("alert")).toBeNull();
  });
});

// The grid's Visualize (and a saved chart) carries a filter the panel never showed.
describe("a chart's filter", () => {
  const filtered: ChartDefinition = { ...initial, source: { kind: "table", table: "orders", filter: { and: [{ region: { _eq: "north" } }, { amount: { _gt: 10 } }] }, filterType: "TableFilterordersInput" } };
  const filters = () => (screen.getByRole("region", { name: "Chart filters" }).textContent ?? "");

  it("is shown, and each part can be removed from the chart", async () => {
    const live = fetcher();
    render(<ChartPane fetcher={live as never} initialDefinition={filtered} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByRole("option", { name: "Orders" });
    expect(filters()).toContain("Region: north");
    expect(filters()).toContain("Amount is over 10");
    const last = () => [...(live.query.mock.calls as unknown as Array<[string, { filter?: unknown }?]>)].reverse().find(([query]) => query.includes("ordersAggregate"))!;

    fireEvent.click(screen.getByRole("button", { name: "Remove filter Amount is over 10" }));
    await waitFor(() => expect(last()[1]?.filter).toEqual({ region: { _eq: "north" } }));
    fireEvent.click(screen.getByRole("button", { name: "Remove filter Region: north" }));
    await waitFor(() => expect(last()[0]).not.toContain("$filter"));
    expect(screen.queryByRole("region", { name: "Chart filters" })).toBeNull();
  });
});

describe("the chart's status line", () => {
  it("drops \"Saved\" once the chart is changed", async () => {
    const store = { list: vi.fn().mockResolvedValue([]), put: vi.fn(async (object: any) => ({ ...object, version: 1 })) };
    render(<ChartPane fetcher={fetcher() as never} initialDefinition={initial} store={store as never} />);
    fireEvent.change(screen.getByLabelText("Chart name"), { target: { value: "Regional" } });
    fireEvent.click(screen.getByRole("button", { name: "Save chart" }));
    await screen.findByText('Saved "Regional".');
    fireEvent.change(screen.getByLabelText("Chart type"), { target: { value: "bar" } });
    expect(screen.queryByText('Saved "Regional".')).toBeNull();
  });
});
