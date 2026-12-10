import { describe, expect, it } from "vitest";
import { filterPath, throughPath } from "./fk-paths";
import { describeFilter, filtersForTable, isSelected, toggleSelection, type ActiveFilter } from "./filter-context";
import { toPaneTables } from "../lib/pane-schema";

const join = (fieldName: string, column: string, destinationTable: string) => ({ fieldName, sourceColumnNames: [column], destinationTable, destinationColumnNames: ["id"] });
const schema = toPaneTables([
  { graphQlName: "customers", columns: [{ graphQlName: "id" }, { graphQlName: "region" }] },
  { graphQlName: "orders", columns: [{ graphQlName: "id" }, { graphQlName: "customer_id" }], singleJoins: [join("customer", "customer_id", "customers")] },
  { graphQlName: "order_items", columns: [{ graphQlName: "id" }, { graphQlName: "order_id" }], singleJoins: [join("order", "order_id", "orders")] },
  { graphQlName: "shipments", columns: [{ graphQlName: "id" }], singleJoins: [join("item", "item_id", "order_items")] },
  { graphQlName: "products", columns: [{ graphQlName: "id" }] },
  // A self link and a two-table cycle must end the search.
  { graphQlName: "categories", columns: [{ graphQlName: "id" }], singleJoins: [join("parent", "parent_id", "categories"), join("owner", "owner_id", "teams")] },
  { graphQlName: "teams", columns: [{ graphQlName: "id" }], singleJoins: [join("category", "category_id", "categories")] },
]);

describe("filter paths through many-to-one links", () => {
  it("reaches a table one or two links away, by the links' filter fields", () => {
    expect(filterPath(schema, "orders", "customers")).toEqual(["customer"]);
    expect(filterPath(schema, "order_items", "customers")).toEqual(["order", "customer"]);
    expect(throughPath(["order", "customer"], { region: { _eq: "West" } })).toEqual({ order: { customer: { region: { _eq: "West" } } } });
    expect(filterPath(schema, "orders", "orders")).toEqual([]);
  });

  it("has no path to an unrelated table, against a link's direction, or past two links", () => {
    expect(filterPath(schema, "products", "customers")).toBeNull();
    expect(filterPath(schema, "customers", "orders")).toBeNull();
    expect(filterPath(schema, "shipments", "customers")).toBeNull();
  });

  it("ends on cycles", () => {
    expect(filterPath(schema, "categories", "products")).toBeNull();
    expect(filterPath(schema, "teams", "teams")).toEqual([]);
    expect(filterPath(schema, "teams", "categories")).toEqual(["category"]);
  });
});

const west: ActiveFilter = { target: { table: "customers", column: "region" }, op: "_eq", values: ["West"], labels: ["West"], origin: "chart" };
const north: ActiveFilter = { ...west, values: ["North"], labels: ["North"] };

describe("click selections", () => {
  it("selects, then clears on a second click of the same value", () => {
    const once = toggleSelection([], west, false);
    expect(once).toEqual([west]);
    expect(toggleSelection(once, west, false)).toEqual([]);
  });

  it("adds with Ctrl into one _in filter, and takes a value out again", () => {
    const both = toggleSelection([west], north, true);
    expect(both).toEqual([{ ...west, op: "_in", values: ["West", "North"], labels: ["West", "North"] }]);
    expect(isSelected(both, "chart", "region", "North")).toBe(true);
    expect(toggleSelection(both, north, true)).toEqual([{ ...west, op: "_eq", values: ["West"], labels: ["West"] }]);
    // A plain click replaces a multi-selection with the one value.
    expect(toggleSelection(both, north, false)).toEqual([north]);
  });

  it("keeps other tiles' selections", () => {
    const slicer: ActiveFilter = { target: { table: "orders", column: "status" }, op: "_eq", values: ["shipped"], labels: ["Shipped"], origin: "slicer" };
    expect(toggleSelection([slicer], west, false)).toEqual([slicer, west]);
  });
});

describe("the filter context on a tile", () => {
  const status: ActiveFilter = { target: { table: "orders", column: "status" }, op: "_in", values: ["shipped", "pending"], labels: ["Shipped", "Pending"], origin: "slicer" };

  it("filters a tile's own table directly and a linked table through its links, ANDed", () => {
    expect(filtersForTable("order_items", [west, status], schema)).toEqual({
      filter: { and: [{ order: { customer: { region: { _eq: "West" } } } }, { order: { status: { _in: ["shipped", "pending"] } } }] },
      unaffected: [],
    });
    expect(filtersForTable("customers", [west], schema).filter).toEqual({ region: { _eq: "West" } });
  });

  it("leaves a tile no link reaches unfiltered and names what does not reach it", () => {
    expect(filtersForTable("products", [west, status], schema)).toEqual({ filter: undefined, unaffected: [west, status] });
  });

  it("does not filter the tile a selection came from", () => {
    expect(filtersForTable("customers", [west], schema, "chart")).toEqual({ filter: undefined, unaffected: [] });
  });

  it("reads each filter as a chip says it", () => {
    expect(describeFilter(west, schema)).toBe("Region: West");
    expect(describeFilter(status, schema)).toBe("Status: Shipped or Pending");
    expect(describeFilter({ ...west, op: "_between", values: ["2025-01-01", "2025-03-31"], labels: ["2025-01-01", "2025-03-31"] }, schema)).toBe("Region: 2025-01-01 to 2025-03-31");
    expect(describeFilter({ ...west, op: "_contains", values: ["we"], labels: ["we"] }, schema)).toBe('Region contains "we"');
  });
});
