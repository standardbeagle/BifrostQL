// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { PivotPane, pivotMeasureFormat, pivotValueAllowed } from "./PivotPane";
import type { PivotDefinition } from "./pivot-model";
import pivotCss from "./pivot.css?raw";

afterEach(cleanup);

const schema = { _dbSchema: [{ schema: "dbo", dbName: "sales", graphQlName: "sales", columns: [
  { dbName: "region", graphQlName: "region", paramType: "String", dbType: "nvarchar" },
  { dbName: "quarter", graphQlName: "quarter", paramType: "String", dbType: "nvarchar" },
  { dbName: "note", graphQlName: "note", paramType: "String", dbType: "nvarchar" },
  { dbName: "amount", graphQlName: "amount", paramType: "Decimal", dbType: "money", scale: 4 },
] }] };
const matrix = { salesPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1"], rows: [{ region: "north", cells: { Q1: "1234.5667" } }] } };
const store = () => ({ list: vi.fn().mockResolvedValue([]) });
const base: PivotDefinition = { kind: "bifrost.pivot", version: 1, source: { kind: "table", table: "sales" }, rowKeys: ["region"], pivotColumn: "quarter", valueColumn: "amount", aggregate: "sum", totals: false };
const server = () => ({ query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema") ? schema : query.includes("PivotTotals") ? {} : matrix)) });

// H-43: the pivot's Values offered every column to Sum and Average.
describe("pivot values", () => {
  it("sums and averages numbers only, and counts, mins and maxes anything", () => {
    const note = { paramType: "String" };
    const amount = { paramType: "Decimal!" };
    expect(pivotValueAllowed("sum", note)).toBe(false);
    expect(pivotValueAllowed("avg", note)).toBe(false);
    expect(pivotValueAllowed("sum", amount)).toBe(true);
    for (const aggregate of ["count", "min", "max"] as const) expect(pivotValueAllowed(aggregate, note)).toBe(true);
  });

  it("offers only numeric value columns to Sum, and every column to Count", async () => {
    render(<PivotPane fetcher={server() as never} initialDefinition={base} store={store() as never} />);
    const picker = await screen.findByRole("combobox", { name: "Pivot value column" });
    await waitFor(() => expect(within(picker).getAllByRole("option").map((option) => option.textContent)).toContain("Amount"));
    expect(within(picker).queryByRole("option", { name: "Note" })).toBeNull();
    fireEvent.change(screen.getByRole("combobox", { name: /aggregate/i }), { target: { value: "count" } });
    expect(within(screen.getByRole("combobox", { name: "Pivot value column" })).getByRole("option", { name: "Note" })).toBeTruthy();
  });

  it("says why there are no totals for the max of a text column, and asks for none", async () => {
    const live = server();
    render(<PivotPane fetcher={live as never} initialDefinition={{ ...base, valueColumn: "note", aggregate: "max", totals: undefined }} store={store() as never} />);
    expect((await screen.findByText(/Totals could not be computed/)).textContent).toBe("Totals could not be computed: Note is not a number, and totals add numbers.");
    expect(live.query.mock.calls.some(([query]) => String(query).includes("PivotTotals"))).toBe(false);
  });
});

// Seen-once leads on the pivot: four-place money averages, left-aligned number headers.
describe("pivot number display", () => {
  it("shows an average of money at two places, and a sum as the column is", () => {
    expect(pivotMeasureFormat("avg", { dbType: "money", scale: 4 })).toEqual({ dbType: "decimal", scale: 2 });
    expect(pivotMeasureFormat("avg", { dbType: "smallmoney", scale: 4 })).toEqual({ dbType: "decimal", scale: 2 });
    expect(pivotMeasureFormat("sum", { dbType: "money", scale: 4 })).toEqual({ dbType: "money", scale: 4 });
    expect(pivotMeasureFormat("avg", { dbType: "decimal", scale: 3 })).toEqual({ dbType: "decimal", scale: 3 });
    expect(pivotMeasureFormat("count", { dbType: "money", scale: 4 })).toBeNull();
  });

  it("right-aligns the value column headers over their numbers", async () => {
    render(<PivotPane fetcher={server() as never} initialDefinition={base} store={store() as never} />);
    const header = await screen.findByRole("columnheader", { name: "Q1" });
    expect(header.classList.contains("bifrost-pivot-colhead")).toBe(true);
    expect(pivotCss.replace(/\/\*[\s\S]*?\*\//g, "")).toMatch(/\.bifrost-pivot-grid th\.bifrost-pivot-colhead\s*\{\s*text-align:\s*right;?\s*\}/);
  });
});

// H-50's sibling: the Assistant had no way to open a pivot in the Pivot pane.
describe("an opened pivot", () => {
  it("replaces the one on screen and takes the name it comes with", async () => {
    const consumed = vi.fn();
    const { rerender } = render(<PivotPane fetcher={server() as never} initialDefinition={null} store={store() as never} />);
    expect((screen.getByRole("textbox", { name: "Pivot name" }) as HTMLInputElement).value).toBe("Untitled pivot");
    rerender(<PivotPane fetcher={server() as never} initialDefinition={base} initialName="Revenue by region" onInitialDefinitionConsumed={consumed} store={store() as never} />);
    await waitFor(() => expect((screen.getByRole("textbox", { name: "Pivot name" }) as HTMLInputElement).value).toBe("Revenue by region"));
    expect(consumed).toHaveBeenCalled();
    expect(await screen.findByRole("columnheader", { name: "Q1" })).toBeTruthy();
  });
});
