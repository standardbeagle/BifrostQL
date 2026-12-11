// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ChartPreview, CHART_VISUALS } from "./ChartPreview";
import { ChartPane } from "./ChartPane";
import { CHART_TYPES, IMPLEMENTED_CHART_TYPES, type ChartData, type ChartDefinitionV2 } from "./chart-model";

vi.mock("recharts", async () => {
  const Box = ({ children }: { children?: React.ReactNode }) => <div>{children}</div>;
  // Pie and Cell surface what recharts would paint: one slice per Cell, with its fill.
  const Pie = ({ children }: { children?: React.ReactNode }) => <ul aria-label="Slices">{children}</ul>;
  const Cell = ({ fill }: { fill?: string }) => <li data-fill={fill} />;
  const Bar = ({ fill, name }: { fill?: string; name?: string }) => <span data-testid="series" data-fill={fill}>{name}</span>;
  return { Area: Box, AreaChart: Box, Bar, BarChart: Box, CartesianGrid: Box, Cell, ComposedChart: Box, Legend: Box, Line: Box, LineChart: Box, Pie, PieChart: Box, ReferenceLine: Box, ResponsiveContainer: Box, Sankey: Box, Scatter: Box, ScatterChart: Box, Tooltip: Box, XAxis: Box, YAxis: Box, ZAxis: Box };
});

afterEach(cleanup);

const points = (...categories: string[]): ChartData => ({ kind: "cartesian", points: categories.map((category, index) => ({ category, values: { count: index + 1 } })) });

describe("ChartPreview", () => {
  // The pie painted every slice in the first palette colour, so its legend
  // could not tell slices apart.
  it("paints each pie slice its own categorical colour, in order, and the ninth onward the other colour", () => {
    render(<ChartPreview type="pie" data={points("north", "south", "east", "a", "b", "c", "d", "e", "ninth")} measures={[{ op: "count" }]} />);
    const fills = within(screen.getByRole("list", { name: "Slices" })).getAllByRole("listitem").map((slice) => slice.getAttribute("data-fill"));
    expect(fills.slice(0, 3)).toEqual(["var(--chart-cat-1)", "var(--chart-cat-2)", "var(--chart-cat-3)"]);
    expect(new Set(fills.slice(0, 8)).size).toBe(8);
    expect(fills[8]).toBe("var(--chart-other)");
  });

  it("colours each measure's series from the chart palette in order", () => {
    render(<ChartPreview type="bar" data={points("north")} measures={[{ op: "count" }, { op: "sum", column: "amount" }]} />);
    expect(screen.getAllByTestId("series").map((series) => [series.textContent, series.getAttribute("data-fill")])).toEqual([["Count", "var(--chart-cat-1)"], ["Sum of Amount", "var(--chart-cat-2)"]]);
  });

  it("has a visual for every chart type, and draws every one of them", () => {
    expect(Object.keys(CHART_VISUALS).sort()).toEqual([...CHART_TYPES].sort());
    expect([...IMPLEMENTED_CHART_TYPES].sort()).toEqual([...CHART_TYPES].sort());
    for (const type of CHART_TYPES) {
      const { container, unmount } = render(<ChartPreview type={type} data={points("north")} measures={[{ op: "count" }, { op: "sum", column: "amount" }]} />);
      expect(container.textContent ?? "", type).not.toMatch(/can't draw/);
      unmount();
    }
  });
});

describe("ChartPane on a server with date grains", () => {
  const schema = { _dbSchema: [{ graphQlName: "orders", columns: [{ graphQlName: "placed_at", dbType: "datetime2", supportsDateGrain: true }, { graphQlName: "region" }, { graphQlName: "customer_id" }] }] };
  const quarters = { ordersAggregate: [{ placed_at: "2025-01-01T00:00:00", _count: 3 }, { placed_at: "2025-04-01T00:00:00", _count: 5 }] };
  const server = (grains: string[] | null) => vi.fn(async (text: string) => {
    if (text.includes("PaneSchema")) return schema;
    if (text.includes("ChartServerFeatures")) return { dateGrain: grains && { enumValues: grains.map((name) => ({ name })) } };
    return quarters;
  });
  const initial: ChartDefinitionV2 = { kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, dimension: { column: "placed_at" }, measures: [{ op: "count" }], chartType: "bar" };
  const store = () => ({ list: vi.fn().mockResolvedValue([]) }) as never;

  it("offers the server's grains for a date column, and groups by the chosen one", async () => {
    const query = server(["year", "quarter", "month"]);
    render(<ChartPane fetcher={{ query } as never} initialDefinition={initial} store={store()} />);
    const grain = await screen.findByLabelText("Date grain");
    expect(within(grain).getAllByRole("option").map((option) => option.textContent)).toEqual(["Automatic", "Year", "Quarter", "Month"]);
    fireEvent.change(grain, { target: { value: "quarter" } });
    await waitFor(() => expect(query.mock.calls.some(([text]) => String(text).includes("groupByGrain: [{ column: placed_at, grain: quarter }]"))).toBe(true));
    // The table view names each period and is a keyboard route to its rows.
    fireEvent.click(screen.getByRole("button", { name: "Data table" }));
    const table = await screen.findByRole("table", { name: "Untitled chart" });
    expect(within(table).getAllByRole("rowheader").map((cell) => cell.textContent)).toEqual(["Q1 2025", "Q2 2025"]);
    expect(within(table).getAllByRole("cell").map((cell) => cell.textContent).filter(Boolean)).toContain("5");
  });

  it("offers no grain on a server without them, or on a column the server cannot bucket, nor Distinct count", async () => {
    const old = server(null);
    render(<ChartPane fetcher={{ query: old } as never} initialDefinition={initial} store={store()} />);
    await screen.findByRole("option", { name: "Placed At" });
    // The chart has drawn, so the capability probe has been answered.
    await waitFor(() => expect(old.mock.calls.some(([text]) => String(text).includes("ordersAggregate"))).toBe(true));
    expect(old.mock.calls.some(([text]) => String(text).includes("ChartServerFeatures"))).toBe(true);
    expect(screen.queryByLabelText("Date grain")).toBeNull();
    expect(within(screen.getByLabelText("Measure operation")).queryByRole("option", { name: "Distinct count" })).toBeNull();
    cleanup();
    const query = server(["year"]);
    render(<ChartPane fetcher={{ query } as never} initialDefinition={{ ...initial, dimension: { column: "region" } }} store={store()} />);
    // Control: the same server does offer Distinct count, so the grain's absence is the column's.
    await waitFor(() => expect(within(screen.getByLabelText("Measure operation")).queryByRole("option", { name: "Distinct count" })).not.toBeNull());
    expect(screen.queryByLabelText("Date grain")).toBeNull();
  });

  it("drills from the data table with the keyboard", async () => {
    const onDrill = vi.fn();
    render(<ChartPane fetcher={{ query: server(["quarter"]) } as never} initialDefinition={{ ...initial, dimension: { column: "placed_at", grain: "quarter" } }} onDrill={onDrill} store={store()} />);
    fireEvent.click(screen.getByRole("button", { name: "Data table" }));
    const show = await screen.findByRole("button", { name: "Show rows for Q2 2025" });
    show.focus();
    fireEvent.click(show);
    expect(onDrill).toHaveBeenCalledWith("orders", [{ column: "placed_at", operator: "_between", value: ["2025-04-01T00:00:00", "2025-06-30T23:59:59.999"] }]);
  });
});
