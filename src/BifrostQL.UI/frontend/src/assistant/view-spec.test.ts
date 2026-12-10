import { describe, expect, it } from "vitest";
import { clientFilterOf, parseGridSpec } from "./view-spec";

describe("clientFilterOf", () => {
  it("passes a column filter through", () => {
    expect(clientFilterOf({ status: { _eq: "paid" } })).toEqual({ status: { _eq: "paid" } });
  });

  it("turns and/or into the client's _and/_or, keeping the columns beside them", () => {
    expect(clientFilterOf({ total: { _gt: 5 }, or: [{ status: { _eq: "a" } }, { and: [{ status: { _eq: "b" } }, { total: { _lt: 9 } }] }] })).toEqual({
      _and: [{ total: { _gt: 5 } }, { _or: [{ status: { _eq: "a" } }, { _and: [{ status: { _eq: "b" } }, { total: { _lt: 9 } }] }] }],
    });
  });
});

describe("parseGridSpec", () => {
  const grid = { table: "orders", columns: ["id", "status"] };

  it("defaults the page size and the filter type", () => {
    expect(parseGridSpec({ ...grid, filter: { status: { _eq: "x" } } })).toEqual({ ...grid, filter: { status: { _eq: "x" } }, filterType: "TableFilterordersInput", pageSize: 25 });
  });

  it.each([
    ["a sort that is not column_direction", { ...grid, sort: ["status sideways"] }],
    ["a page size past the ceiling", { ...grid, pageSize: 101 }],
    ["no columns", { ...grid, columns: [] }],
    ["an and that is not a list", { ...grid, filter: { and: { status: { _eq: "x" } } } }],
  ])("refuses %s", (_name, spec) => {
    expect(parseGridSpec(spec)).toBeNull();
  });
});
