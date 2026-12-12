// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ChartPane } from "./ChartPane";
import type { ChartDefinitionV2 } from "./chart-model";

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
  return { Area: Box, AreaChart: Chart, Bar, BarChart: Chart, CartesianGrid: Box, Legend: Box, Line: Box, LineChart: Chart, Pie: Box, PieChart: Chart, ResponsiveContainer: Box, Sankey: Box, Tooltip: Box, XAxis: Box, YAxis: Box, Cell: Box };
});

afterEach(cleanup);

const schema = { _dbSchema: [{ graphQlName: "orders", columns: [{ graphQlName: "ordered_at", paramType: "DateTime", supportsDateGrain: true }, { graphQlName: "status", paramType: "String" }, { graphQlName: "total", paramType: "Float" }] }] };
/** Answers each grain with the period starts the server would, so each level has its own bars. */
const answers: Record<string, Array<Record<string, unknown>>> = {
  year: [{ ordered_at: "2024-01-01T00:00:00", _count: 5 }, { ordered_at: "2025-01-01T00:00:00", _count: 9 }],
  quarter: [{ ordered_at: "2025-01-01T00:00:00", _count: 4 }, { ordered_at: "2025-04-01T00:00:00", _count: 5 }],
  month: [{ ordered_at: "2025-04-01T00:00:00", _count: 3 }, { ordered_at: "2025-05-01T00:00:00", _count: 0 }, { ordered_at: "2025-06-01T00:00:00", _count: 2 }],
};
function server() {
  return { query: vi.fn(async (query: string, variables?: Record<string, unknown>) => {
    void variables;
    if (query.includes("PaneSchema")) return schema;
    if (query.includes("ChartServerFeatures")) return { dateGrain: { enumValues: ["year", "quarter", "month", "week", "day", "hour"].map((name) => ({ name })) } };
    const grain = /grain: (\w+)/.exec(query)?.[1] ?? "";
    return { ordersAggregate: answers[grain] ?? [] };
  }) };
}
const byYear: ChartDefinitionV2 = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, dimension: { column: "ordered_at", grain: "year" }, hierarchy: [{ column: "ordered_at", grain: "quarter" }, { column: "ordered_at", grain: "month" }], measures: [{ op: "count" }], chartType: "bar" };
const store = { list: vi.fn().mockResolvedValue([]) };
const aggregateCalls = (fetcher: ReturnType<typeof server>) => fetcher.query.mock.calls.filter(([query]) => String(query).includes("ordersAggregate"));

describe("chart drill-down", () => {
  it("drills year → quarter on a click and shows where it is", async () => {
    const fetcher = server();
    render(<ChartPane fetcher={fetcher as never} initialDefinition={byYear} store={store as never} />);
    fireEvent.click(await screen.findByRole("button", { name: "bar 2025" }));
    await screen.findByRole("button", { name: "bar Q2 2025" });
    const crumbs = screen.getByRole("navigation", { name: "Drill levels" });
    expect(within(crumbs).getAllByRole("listitem").map((item) => item.textContent)).toEqual(["All years", "2025"]);
    // The quarter query covered only 2025.
    const [query, variables] = aggregateCalls(fetcher).slice(-1)[0];
    expect(query).toContain("groupByGrain: [{ column: ordered_at, grain: quarter }]");
    expect(variables).toEqual({ filter: { ordered_at: { _between: ["2025-01-01T00:00:00", "2025-12-31T23:59:59.999"] } } });
  });

  it("drills from the keyboard through the data table, and Drill up goes back", async () => {
    const fetcher = server();
    render(<ChartPane fetcher={fetcher as never} initialDefinition={byYear} store={store as never} />);
    await screen.findByRole("button", { name: "bar 2025" });
    fireEvent.click(screen.getByRole("button", { name: "Data table" }));
    fireEvent.click(screen.getByRole("button", { name: "Drill down into 2025" }));
    fireEvent.click(await screen.findByRole("button", { name: "Drill down into Q2 2025" }));
    await screen.findByRole("button", { name: "bar May 2025" });
    const crumbs = screen.getByRole("navigation", { name: "Drill levels" });
    expect(crumbs.querySelector("ol")?.textContent).toBe("All years2025Q2 2025");
    expect(within(crumbs).getByText("Q2 2025").getAttribute("aria-current")).toBe("location");
    // At the last level there is nothing below: no drill buttons, Next level disabled.
    expect(screen.queryByRole("button", { name: /Drill down into/ })).toBeNull();
    expect((within(crumbs).getByRole("button", { name: "Next level" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(within(crumbs).getByRole("button", { name: "Drill up" }));
    await screen.findByRole("button", { name: "bar Q1 2025" });
    fireEvent.click(within(screen.getByRole("navigation", { name: "Drill levels" })).getByRole("button", { name: "All years" }));
    await screen.findByRole("button", { name: "bar 2024" });
  });

  it("at the last level a click shows the rows under every drill step", async () => {
    const onDrill = vi.fn();
    render(<ChartPane fetcher={server() as never} initialDefinition={{ ...byYear, hierarchy: [{ column: "ordered_at", grain: "quarter" }] }} store={store as never} onDrill={onDrill} />);
    fireEvent.click(await screen.findByRole("button", { name: "bar 2025" }));
    fireEvent.click(await screen.findByRole("button", { name: "bar Q2 2025" }));
    expect(onDrill).toHaveBeenCalledWith("orders", [{ column: "ordered_at", operator: "_between", value: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] }]);
  });

  it("builds a calendar hierarchy from the date grain", async () => {
    render(<ChartPane fetcher={server() as never} initialDefinition={{ ...byYear, hierarchy: undefined }} store={store as never} />);
    fireEvent.click(await screen.findByRole("button", { name: "Drill by calendar" }));
    const crumbs = await screen.findByRole("navigation", { name: "Drill levels" });
    expect(within(crumbs).getByText("Showing year")).toBeTruthy();
    expect((screen.getByRole("combobox", { name: "Drill level 4 date grain" }) as HTMLSelectElement).value).toBe("day");
  });
});

describe("chart order and top N", () => {
  it("orders the groups by a measure and keeps the top N, asking for one more", async () => {
    const fetcher = server();
    const byStatus: ChartDefinitionV2 = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, dimension: { column: "status" }, measures: [{ op: "sum", column: "total" }], chartType: "bar" };
    fetcher.query.mockImplementation(async (query: string) => {
      if (query.includes("PaneSchema")) return schema;
      if (query.includes("ChartServerFeatures")) return { dateGrain: { enumValues: [{ name: "year" }] } };
      return { ordersAggregate: [{ status: "shipped", _sum: { total: 90 } }, { status: "pending", _sum: { total: 40 } }, { status: "new", _sum: { total: 5 } }] };
    });
    render(<ChartPane fetcher={fetcher as never} initialDefinition={byStatus} store={store as never} />);
    fireEvent.change(await screen.findByRole("combobox", { name: "Sort groups by" }), { target: { value: "0:desc" } });
    fireEvent.change(screen.getByRole("spinbutton", { name: "Top N groups" }), { target: { value: "2" } });
    await waitFor(() => expect(String(aggregateCalls(fetcher).slice(-1)[0][0])).toContain("ordersAggregate(limit: 3, groupBy: [status], orderBy: [{ measure: sum, column: total, direction: desc }])"));
    expect(await screen.findByText(/Showing the top 2 groups; more groups exist/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "bar pending" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "bar new" })).toBeNull();
    fireEvent.change(screen.getByRole("combobox", { name: "Sort groups by" }), { target: { value: "0:asc" } });
    await waitFor(() => expect(String(aggregateCalls(fetcher).slice(-1)[0][0])).toContain("direction: asc"));
  });
});

// Top N turned "0", "2.5" or "500" into nothing: the chart dropped its cap and
// showed every group, and the box said nothing. It is the whole-number box now.
describe("chart top N refuses what it cannot use", () => {
  it("keeps the top 2 for text that is not a whole number from 1 to 100, and says so", async () => {
    const fetcher = server();
    const byStatus: ChartDefinitionV2 = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, dimension: { column: "status" }, measures: [{ op: "sum", column: "total" }], chartType: "bar" };
    fetcher.query.mockImplementation(async (query: string) => {
      if (query.includes("PaneSchema")) return schema;
      if (query.includes("ChartServerFeatures")) return { dateGrain: { enumValues: [{ name: "year" }] } };
      return { ordersAggregate: [{ status: "shipped", _sum: { total: 90 } }, { status: "pending", _sum: { total: 40 } }, { status: "new", _sum: { total: 5 } }] };
    });
    render(<ChartPane fetcher={fetcher as never} initialDefinition={byStatus} store={store as never} />);
    fireEvent.change(await screen.findByRole("combobox", { name: "Sort groups by" }), { target: { value: "0:desc" } });
    const topN = screen.getByRole("spinbutton", { name: "Top N groups" }) as HTMLInputElement;
    fireEvent.change(topN, { target: { value: "2" } });
    await waitFor(() => expect(String(aggregateCalls(fetcher).slice(-1)[0][0])).toContain("limit: 3,"));
    const runs = aggregateCalls(fetcher).length;
    for (const bad of ["0", "2.5", "500"]) {
      fireEvent.change(topN, { target: { value: bad } });
      expect(topN.getAttribute("aria-invalid"), bad).toBe("true");
      expect(screen.getByRole("alert").textContent).toBe("Top must be a whole number from 1 to 100, or blank. Keeping 2.");
    }
    fireEvent.blur(topN);
    expect(topN.value).toBe("2");
    await screen.findByText(/Showing the top 2 groups/);
    expect(aggregateCalls(fetcher).slice(runs).every(([query]) => String(query).includes("limit: 3,"))).toBe(true);
  });
});

// The Keys fixture (A-09/A-10/A-11): a label column holding SQL NULL, the
// empty string, and texts that read like markers.
describe("chart groups for NULL, empty and marker-like keys", () => {
  const keys = [
    { label: "Colon", _count: 1 }, { label: "", _count: 1 }, { label: null, _count: 1 },
    { label: "NULL", _count: 1 }, { label: "(blank)", _count: 1 }, { label: "(null)", _count: 1 },
  ];
  const byLabel: ChartDefinitionV2 = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "qa_keys" }, dimension: { column: "label" }, measures: [{ op: "count" }], chartType: "bar", orderBy: { measure: 0, direction: "asc" } };
  function keysServer() {
    return { query: vi.fn(async (query: string) => {
      if (query.includes("PaneSchema")) return { _dbSchema: [{ graphQlName: "qa_keys", columns: [{ graphQlName: "label", paramType: "String" }, { graphQlName: "n", paramType: "Int" }] }] };
      if (query.includes("ChartServerFeatures")) return { dateGrain: { enumValues: [] } };
      return { qa_keysAggregate: keys };
    }) };
  }

  it("names each group apart, and says NULL and the empty string in each Show rows name", async () => {
    render(<ChartPane fetcher={keysServer() as never} initialDefinition={byLabel} store={store as never} onDrill={vi.fn()} />);
    await screen.findByRole("button", { name: "bar Colon" });
    fireEvent.click(screen.getByRole("button", { name: "Data table" }));
    const names = screen.getAllByRole("button", { name: /^Show rows for / }).map((button) => button.getAttribute("aria-label"));
    expect(names).toEqual([
      "Show rows for Colon", "Show rows for empty string", "Show rows for no value (NULL)",
      "Show rows for the text 'NULL'", "Show rows for the text '(blank)'", "Show rows for the text '(null)'",
    ]);
    const headers = screen.getAllByRole("rowheader").map((cell) => cell.textContent);
    expect(headers).toEqual(["Colon", "(empty)", "(null)", "'NULL'", "'(blank)'", "'(null)'"]);
  });

  it("drills the empty group to the empty string, NULL to _null, and the text '(null)' to that text", async () => {
    const onDrill = vi.fn();
    render(<ChartPane fetcher={keysServer() as never} initialDefinition={byLabel} store={store as never} onDrill={onDrill} />);
    await screen.findByRole("button", { name: "bar Colon" });
    fireEvent.click(screen.getByRole("button", { name: "Data table" }));
    fireEvent.click(screen.getByRole("button", { name: "Show rows for empty string" }));
    fireEvent.click(screen.getByRole("button", { name: "Show rows for no value (NULL)" }));
    fireEvent.click(screen.getByRole("button", { name: "Show rows for the text '(null)'" }));
    // A click on the bar itself drills the same way.
    fireEvent.click(screen.getByRole("button", { name: "bar '(null)'" }));
    expect(onDrill.mock.calls).toEqual([
      ["qa_keys", [{ column: "label", operator: "_eq", value: "" }]],
      ["qa_keys", [{ column: "label", operator: "_null", value: true }]],
      ["qa_keys", [{ column: "label", operator: "_eq", value: "(null)" }]],
      ["qa_keys", [{ column: "label", operator: "_eq", value: "(null)" }]],
    ]);
  });
});
