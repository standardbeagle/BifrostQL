// @vitest-environment jsdom
/**
 * The server clamps every read to its `max-query-rows`, so under a ceiling of
 * 100 or less the one-past-the-cap row these panes ask for never comes: a cut
 * answer read as a whole one. The schema read carries the ceiling
 * (`_maxQueryRows`, as the grid's does), and each surface says so.
 */
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { ChartPane } from "./ChartPane";
import { runAtTimeGrain, type ChartDefinition } from "./chart-model";
import { PivotPane } from "../pivot/PivotPane";
import type { PivotDefinition } from "../pivot/pivot-model";
import { SlicerTile } from "../dashboards/slicers/SlicerTile";
import { PANE_SCHEMA_QUERY, toPaneTables } from "../lib/pane-schema";

vi.mock("recharts", () => {
  const Box = ({ children }: { children?: ReactNode }) => <div>{children}</div>;
  return { Area: Box, AreaChart: Box, Bar: Box, BarChart: Box, CartesianGrid: Box, Legend: Box, Line: Box, LineChart: Box, Pie: Box, PieChart: Box, ResponsiveContainer: Box, Sankey: Box, Tooltip: Box, XAxis: Box, YAxis: Box, Cell: Box };
});
afterEach(cleanup);

const columns = ["region", "quarter", "amount"].map((name) => ({ dbName: name, graphQlName: name }));
const schema = { _maxQueryRows: 3, _dbSchema: [{ schema: "dbo", dbName: "sales", graphQlName: "sales", columns }] };
const three = [{ region: "a", _count: 1 }, { region: "b", _count: 2 }, { region: "c", _count: 3 }];
const noStore = () => ({ list: vi.fn().mockResolvedValue([]) }) as never;

describe("under a server row ceiling", () => {
  it("reads the ceiling with the pane schema", () => {
    expect(PANE_SCHEMA_QUERY).toContain("_maxQueryRows");
  });

  const chart = (extra: Partial<ChartDefinition> = {}) => ({ kind: "bifrost.chart", version: 2, source: { kind: "table", table: "sales" }, dimension: { column: "region" }, measures: [{ op: "count" }], chartType: "bar", ...extra }) as ChartDefinition;
  const chartFetcher = (rows: unknown[]) => ({ query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema") ? schema : { salesAggregate: rows })) });

  it("says a chart cut at the ceiling is not complete", async () => {
    render(<ChartPane fetcher={chartFetcher(three) as never} initialDefinition={chart()} store={noStore()} />);
    expect(await screen.findByText(/Not complete: the server returns at most 3 rows per request/)).toBeTruthy();
  });

  it("says nothing when the groups came back under the ceiling", async () => {
    const live = chartFetcher(three.slice(0, 2));
    render(<ChartPane fetcher={live as never} initialDefinition={chart()} store={noStore()} />);
    await waitFor(() => expect(screen.queryByText("Loading the chart…")).toBeNull());
    expect(screen.queryByText(/Not complete/)).toBeNull();
  });

  it("stops a date chart at the last grain the ceiling did not cut", async () => {
    const at = (...dates: string[]) => dates.map((placed) => ({ placed }));
    const rows = { year: at("2025-01-01"), month: at("2025-01-01", "2025-02-01", "2025-03-01"), day: at("2025-01-01") } as Record<string, Array<Record<string, unknown>>>;
    const chosen = await runAtTimeGrain("placed", async (grain) => rows[grain], 3);
    expect(chosen.grain).toBe("year");
  });

  it("says a slicer's value list was cut, and offers its search", async () => {
    const [table] = toPaneTables([{ dbName: "sales", graphQlName: "sales", columns: [{ dbName: "region", graphQlName: "region", paramType: "String" }] }], 3);
    const live = { query: vi.fn(async () => ({ salesAggregate: three })) };
    render(<SlicerTile fetcher={live as never} config={{ target: { table: "sales", column: "region" }, control: "dropdown" }} table={table} orderByCount={false} onChange={() => {}} />);
    expect(await screen.findByText("2+ values: type to search.")).toBeTruthy();
  });

  it("says a pivot's totals are partly missing", async () => {
    const definition: PivotDefinition = { kind: "bifrost.pivot", version: 1, source: { kind: "table", table: "sales" }, rowKeys: ["region"], pivotColumn: "quarter", valueColumn: "amount", aggregate: "count" };
    const matrix = { salesPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1", "Q2", "Q3", "Q4"], rows: [{ region: "north", cells: { Q1: 1, Q2: 1, Q3: 1, Q4: 1 } }] } };
    const totals = { _rowTotals: [{ region: "north", _count: 4 }], _columnTotals: ["Q1", "Q2", "Q3"].map((quarter) => ({ quarter, _count: 1 })), _grandTotal: [{ _count: 4 }] };
    const live = { query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema") ? schema : query.includes("PivotTotals") ? totals : matrix)) };
    render(<PivotPane fetcher={live as never} initialDefinition={definition} store={noStore()} />);
    expect(await screen.findByText(/Some totals may be missing: the server returns at most 3 rows per request/)).toBeTruthy();
  });
});
