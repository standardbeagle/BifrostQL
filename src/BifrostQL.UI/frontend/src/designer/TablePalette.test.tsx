// @vitest-environment jsdom
/**
 * Seen in the bug hunt: the Query builder's table list had no search, so a database with many
 * tables was a long scroll to the one wanted.
 */
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import type { BuilderSchema, BuilderTable } from "../lib/builder-bridge";
import { TablePalette } from "./TablePalette";

afterEach(cleanup);

const table = (schema: string, name: string): BuilderTable => ({ schema, name, qualified: `${schema}.${name}`, graphQlName: name });
const schema = {
  tables: [table("dbo", "order_lines"), table("sales", "customers"), table("dbo", "products"), table("archive", "old_orders")],
  columns: [],
  relationships: [],
} as unknown as BuilderSchema;

const listed = () => within(screen.getByRole("list", { name: "Tables" })).queryAllByRole("button").map((b) => b.getAttribute("aria-label"));

describe("TablePalette search", () => {
  it("narrows the list by the label it shows and by the database name", () => {
    render(<TablePalette schema={schema} onAddTable={vi.fn()} />);
    expect(listed()).toHaveLength(4);

    fireEvent.change(screen.getByRole("searchbox", { name: "Search tables" }), { target: { value: "ORDER" } });
    expect(listed()).toEqual(["Add Order Lines", "Add Old Orders"]);

    fireEvent.change(screen.getByRole("searchbox", { name: "Search tables" }), { target: { value: "sales." } });
    expect(listed()).toEqual(["Add Customers"]);
  });

  it("says when nothing matches, and Add still places the table the row names", () => {
    const onAdd = vi.fn();
    render(<TablePalette schema={schema} onAddTable={onAdd} />);
    const search = screen.getByRole("searchbox", { name: "Search tables" });

    fireEvent.change(search, { target: { value: "invoices" } });
    expect(screen.getByRole("status").textContent).toContain("No table matches");

    fireEvent.change(search, { target: { value: "prod" } });
    fireEvent.click(screen.getByRole("button", { name: "Add Products" }));
    expect(onAdd).toHaveBeenCalledWith("dbo.products");
  });
});
