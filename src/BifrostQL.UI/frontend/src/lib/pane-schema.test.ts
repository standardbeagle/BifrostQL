import { describe, expect, it } from "vitest";
import { paneCellValue, toPaneTables } from "./pane-schema";

// One table name in two schemas humanized to the same label, so every pane's
// table picker (Charts, Pivot, Reports, the dashboard tiles) offered two
// identical "Orders" options, and new dashboard tiles were titled alike.
describe("toPaneTables labels", () => {
  const table = (schema: string, dbName: string, graphQlName: string) => ({ schema, dbName, graphQlName, columns: [{ dbName: "id", graphQlName: "id" }] });

  it("names the schema of a table whose label another schema's table shares", () => {
    const labels = toPaneTables([table("dbo", "orders", "orders"), table("sales", "orders", "sales_orders"), table("dbo", "order items", "order_items")]).map((item) => item.label);
    expect(labels).toEqual(["Orders (dbo)", "Orders (sales)", "Order Items"]);
    expect(new Set(labels).size).toBe(labels.length);
  });

  it("keeps the plain label when no other table shares it", () => {
    expect(toPaneTables([table("dbo", "orders", "orders"), table("sales", "invoices", "sales_invoices")]).map((item) => item.label)).toEqual(["Orders", "Invoices"]);
  });

  it("shows a table by its title metadata", () => {
    const posts = { ...table("site", "wp_posts", "wp_posts"), metadata: [{ key: "title", value: "Posts" }] };
    expect(toPaneTables([posts, table("site", "wp_options", "wp_options")]).map((item) => item.label)).toEqual(["Posts", "Wp Options"]);
  });
});

// A numeric 0 reads "(none)"; the text '0' is a key that names no row.
describe('a foreign key of 0 in a pane', () => {
  const pane = (paramType: string) => toPaneTables([
    { graphQlName: 'posts', columns: [{ graphQlName: 'parent', paramType }], singleJoins: [{ fieldName: 'codes', sourceColumnNames: ['parent'], destinationTable: 'codes', destinationColumnNames: ['code'] }] },
    { graphQlName: 'codes', primaryKeys: ['code'], columns: [{ graphQlName: 'code', paramType }] },
  ])[0].foreignLabels;

  it('is marked by the type of the column that holds it', () => {
    expect(paneCellValue({ parent: '0', codes: null }, 'parent', pane('String'))).toBe('0 (no matching Codes row)');
    expect(paneCellValue({ parent: '0', codes: null }, 'parent', pane('BigInt'))).toBe('0 (none)');
    expect(paneCellValue({ parent: 0, codes: null }, 'parent', pane('Int'))).toBe('0 (none)');
  });
});
