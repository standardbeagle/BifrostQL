// @vitest-environment jsdom
import { cleanup, render, screen, within } from "@testing-library/react";
import type { ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ChartData, ChartMeasure, ChartPoint } from "../chart-model";
import { plotKey } from "../derived-measures";
import { ChartPreview } from "../ChartPreview";
import { kpiSummary } from "./KpiCard";
import { gaugeScale } from "./GaugeChart";
import { squarify } from "./TreemapChart";
import { waterfallSteps } from "./WaterfallChart";
import { scatterPoints } from "./ScatterChart";
import { cellColors } from "../../pivot/matrix-format";

// Recharts draws nothing in jsdom; the mock surfaces what each series is given.
vi.mock("recharts", async () => {
  const Box = ({ children }: { children?: ReactNode }) => <div>{children}</div>;
  const Chart = (kind: string) => ({ children, stackOffset }: { children?: ReactNode; stackOffset?: string }) => <div data-chart={kind} data-stack-offset={stackOffset}>{children}</div>;
  const Series = (kind: string) => ({ name, stackId, yAxisId, dataKey, fill, stroke, children }: { name?: string; stackId?: string; yAxisId?: string; dataKey?: string; fill?: string; stroke?: string; children?: ReactNode }) =>
    <><span data-testid="series" data-kind={kind} data-stack={stackId ?? ""} data-axis={yAxisId} data-key={dataKey} data-color={fill ?? stroke}>{name}</span>{children}</>;
  const Axis = ({ yAxisId, orientation }: { yAxisId?: string; orientation?: string }) => <i data-testid="axis" data-axis={yAxisId} data-orientation={orientation ?? ""} />;
  return {
    Area: Series("area"), AreaChart: Chart("area"), Bar: Series("bar"), BarChart: Chart("bar"), ComposedChart: Chart("composed"), Line: Series("line"), LineChart: Chart("line"),
    CartesianGrid: Box, Cell: ({ fill }: { fill?: string }) => <b data-testid="cell" data-color={fill} />, Legend: Box, Tooltip: Box, XAxis: Box, YAxis: Axis, ZAxis: Box, ReferenceLine: Box, ResponsiveContainer: Box, Scatter: Series("scatter"), ScatterChart: Chart("scatter"),
    Pie: Box, PieChart: Box, Sankey: Box,
  };
});

afterEach(cleanup);

const point = (category: string, values: Record<string, number | null>, extra: Partial<ChartPoint> = {}): ChartPoint => ({ category, values, ...extra });
const quarter = (year: number, q: number) => {
  const first = (q - 1) * 3 + 1;
  const last = new Date(Date.UTC(year, first + 2, 0)).getUTCDate();
  return { range: [`${year}-${String(first).padStart(2, "0")}-01T00:00:00`, `${year}-${String(first + 2).padStart(2, "0")}-${last}T23:59:59.999`] as [string, string] };
};
const revenue: ChartMeasure = { op: "sum", column: "total" };

describe("KPI card", () => {
  const data: ChartData = { kind: "cartesian", points: [
    point("Q1 2025", { "sum:total": 1000 }, quarter(2025, 1)),
    point("Q2 2025", { "sum:total": 880 }, quarter(2025, 2)),
    point("Q3 2025", { "sum:total": 400 }, quarter(2025, 3)),
  ] };

  it("headlines the last complete period and its change from the one before, keeping the running period apart", () => {
    // 2025-08-15: Q3 is still running, so Q2 is the last complete quarter.
    const summary = kpiSummary(data, revenue, new Date(2025, 7, 15, 12));
    expect(summary.value).toBe(880);
    expect(summary.period).toBe("Q2 2025");
    expect(summary.previous).toEqual({ period: "Q1 2025", value: 1000, change: -0.12 });
    expect(summary.toDate).toEqual({ period: "Q3 2025", value: 400 });
    expect(summary.trend).toEqual([1000, 880, 400]);
  });

  // A DATE column's range is date text: its last day compared as text with a date-time read as past.
  it("counts a date-only period as running until its last day is over", () => {
    const dated: ChartData = { kind: "cartesian", points: [
      { category: "Q3 2026", values: { "sum:total": 1000 }, range: ["2026-07-01", "2026-09-30"] },
      { category: "Q4 2026", values: { "sum:total": 903 }, range: ["2026-10-01", "2026-12-31"] },
    ] };
    const lastDay = kpiSummary(dated, revenue, new Date(2026, 11, 31, 14));
    expect(lastDay.period).toBe("Q3 2026");
    expect(lastDay.toDate).toEqual({ period: "Q4 2026", value: 903 });
    const after = kpiSummary(dated, revenue, new Date(2027, 0, 1, 0));
    expect(after.period).toBe("Q4 2026");
    expect(after.toDate).toBeUndefined();
  });

  it("compares with nothing across a missing period", () => {
    const gapped: ChartData = { kind: "cartesian", points: [data.points[0], data.points[2]] };
    const summary = kpiSummary(gapped, revenue, new Date(2026, 0, 1));
    expect(summary.value).toBe(400);
    expect(summary.previous?.change).toBeNull();
  });

  it("headlines the server's grand total when there is no time axis", () => {
    expect(kpiSummary({ kind: "cartesian", points: [], totals: { "sum:total": 4321 } }, revenue, new Date()).value).toBe(4321);
  });

  it("says the value, the change and the target in words a screen reader reads", () => {
    render(<ChartPreview type="kpi" data={{ kind: "cartesian", points: data.points.slice(0, 2) }} measures={[revenue]} definition={{ kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, measures: [revenue], chartType: "kpi", target: 1100 }} />);
    const card = screen.getByRole("group", { name: "Sum of Total: 880 in Q2 2025" });
    expect(card.textContent).toContain("Down 12% vs Q1 2025");
    expect(card.textContent).toContain("Target 1,100 · 80% of target");
    expect(within(card).getByRole("img", { name: "Trend of Sum of Total, 2 periods" })).toBeTruthy();
  });
});

describe("gauge", () => {
  it("scales from 0 to a round number past the value and the target, and reads them out", () => {
    expect(gaugeScale(730, 1000)).toEqual({ min: 0, max: 1500 });
    expect(gaugeScale(730, undefined)).toEqual({ min: 0, max: 1000 });
    render(<ChartPreview type="gauge" data={{ kind: "cartesian", points: [], totals: { count: 730 } }} measures={[{ op: "count" }]} definition={{ kind: "bifrost.chart", version: 2, source: { kind: "table", table: "orders" }, measures: [{ op: "count" }], chartType: "gauge", target: 1000 }} />);
    expect(screen.getByRole("img", { name: "Count: 730 of target 1,000 (73%), on a scale from 0 to 1,500" })).toBeTruthy();
  });
});

describe("funnel", () => {
  it("orders stages largest first and labels each with its share of the first", () => {
    const data: ChartData = { kind: "cartesian", points: [point("Shipped", { count: 40 }), point("Ordered", { count: 100 }), point("Paid", { count: 70 })] };
    render(<ChartPreview type="funnel" data={data} measures={[{ op: "count" }]} />);
    const funnel = screen.getByRole("img", { name: "Funnel of Count: Ordered 100, Paid 70, Shipped 40" });
    expect(funnel.textContent).toContain("70 · 70%");
    expect(funnel.textContent).toContain("40 · 40%");
  });
});

describe("treemap", () => {
  it("gives each value an area in proportion to it, filling the box", () => {
    const rects = squarify([60, 30, 10], 100, 50);
    const areas = rects.sort((a, b) => a.index - b.index).map((rect) => Math.round(rect.w * rect.h));
    expect(areas).toEqual([3000, 1500, 500]);
    for (const rect of rects) { expect(rect.x + rect.w).toBeLessThanOrEqual(100.0001); expect(rect.y + rect.h).toBeLessThanOrEqual(50.0001); }
  });

  it("draws positive groups and lists the ones with no area", () => {
    const data: ChartData = { kind: "cartesian", points: [point("Paper", { "sum:total": 50 }), point("Pens", { "sum:total": 150 }), point("Returns", { "sum:total": -20 })] };
    render(<ChartPreview type="treemap" data={data} measures={[revenue]} />);
    expect(screen.getByRole("img", { name: "Treemap of Sum of Total: Pens 150, Paper 50" })).toBeTruthy();
    expect(screen.getByText(/No area \(zero, empty or negative\): Returns/)).toBeTruthy();
  });
});

describe("waterfall", () => {
  it("steps from the running total and ends on the total", () => {
    const result = waterfallSteps({ kind: "cartesian", points: [point("Jan", { "sum:total": 100 }), point("Feb", { "sum:total": -30 }), point("Mar", { "sum:total": 50 })] }, revenue);
    if ("refused" in result) throw new Error(result.refused);
    expect(result.steps.map((step) => [step.category, step.span, step.kind])).toEqual([["Jan", [0, 100], "up"], ["Feb", [70, 100], "down"], ["Mar", [70, 120], "up"], ["Total", [0, 120], "total"]]);
  });

  it("refuses a top-N cut or a measure that cannot be added up", () => {
    expect(waterfallSteps({ kind: "cartesian", points: [], truncated: true }, revenue)).toEqual({ refused: expect.stringMatching(/top groups/) });
    expect(waterfallSteps({ kind: "cartesian", points: [] }, { op: "avg", column: "total" })).toEqual({ refused: expect.stringMatching(/count or a sum/) });
    render(<ChartPreview type="waterfall" data={{ kind: "cartesian", points: [point("Jan", { "avg:total": 3 })] }} measures={[{ op: "avg", column: "total" }]} />);
    expect(screen.getByRole("status").textContent).toMatch(/count or a sum/);
  });

  // One dashboard, one meaning: a rise is painted on the arm the pivot's
  // colour scale gives a positive cell, a fall on the arm of a negative one.
  it("paints a rise and a fall on the diverging arms a positive and a negative pivot cell take", () => {
    render(<ChartPreview type="waterfall" data={{ kind: "cartesian", points: [point("Jan", { "sum:total": 100 }), point("Feb", { "sum:total": -30 })] }} measures={[revenue]} />);
    const [rise, fall, total] = screen.getAllByTestId("cell").map((cell) => cell.getAttribute("data-color"));
    const scale = { min: -100, max: 100, diverging: true };
    const arm = (color: string | null | undefined) => /--chart-div-(pos|neg)-/.exec(color ?? "")?.[1];
    expect(arm(rise)).toBe("pos");
    expect(arm(rise)).toBe(arm(cellColors(100, scale)?.background));
    expect(arm(fall)).toBe("neg");
    expect(arm(fall)).toBe(arm(cellColors(-30, scale)?.background));
    expect(total).toBe("var(--chart-other)");
  });
});

describe("scatter", () => {
  it("places each group by its first two measures and sizes it by the third", () => {
    const measures: ChartMeasure[] = [{ op: "count" }, revenue, { op: "avg", column: "total" }];
    const data: ChartData = { kind: "cartesian", points: [point("West", { count: 3, "sum:total": 90, "avg:total": 30 }), point("East", { count: 2, "sum:total": null, "avg:total": 5 })] };
    expect(scatterPoints({ data, measures })).toEqual([{ category: "West", key: undefined, range: undefined, x: 3, y: 90, z: 30 }]);
  });
});

describe("stacked and combo charts", () => {
  const stacked: ChartData = { kind: "cartesian", points: [point("2025", { s0: 5, s1: 7 })], series: [{ key: "s0", label: "North", value: "N" }, { key: "s1", label: "South", value: "S" }] };

  it("draws one stacked segment per series value, coloured in order", () => {
    render(<ChartPreview type="bar-stacked" data={stacked} measures={[{ op: "count" }]} dimensions={["year", "region"]} />);
    expect(screen.getAllByTestId("series").map((s) => [s.textContent, s.dataset.key, s.dataset.stack, s.dataset.color])).toEqual([["North", "s0", "stack", "var(--chart-cat-1)"], ["South", "s1", "stack", "var(--chart-cat-2)"]]);
  });

  it("stacks to 100% for a 100% stacked bar", () => {
    const { container } = render(<ChartPreview type="bar-100" data={stacked} measures={[{ op: "count" }]} />);
    expect(container.querySelector("[data-chart='bar']")?.getAttribute("data-stack-offset")).toBe("expand");
  });

  it("draws a combo's measures as bars or a line, a running total on the right axis", () => {
    const running: ChartMeasure = { ...revenue, as: "line", axis: "right", derived: { kind: "running-total" } };
    render(<ChartPreview type="combo" data={{ kind: "cartesian", points: [point("Jan", { "sum:total": 5, [plotKey(running)]: 5 })] }} measures={[revenue, running]} />);
    expect(screen.getAllByTestId("series").map((s) => [s.dataset.kind, s.textContent, s.dataset.axis, s.dataset.key])).toEqual([["bar", "Sum of Total", "left", "sum:total"], ["line", "Running total of Sum of Total", "right", "sum:total|running-total"]]);
    expect(screen.getAllByTestId("axis").map((a) => a.dataset.orientation)).toEqual(["", "right"]);
  });
});
