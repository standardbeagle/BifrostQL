// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { buildPivotCsv, PivotGrid, PivotPane } from "./PivotPane";
import { parsePivotPayload } from "./pivot-model";
import { parsePivotTotals } from "./matrix-format";
import type { PivotDefinition } from "./pivot-model";

afterEach(cleanup);
// Totals off: these facts count the pivot's own requests; the totals have their own below.
const definition: PivotDefinition = { kind: "bifrost.pivot", version: 1, source: { kind: "table", table: "sales" }, rowKeys: ["region"], pivotColumn: "quarter", valueColumn: "amount", aggregate: "sum", totals: false };
const schema = { _dbSchema: [{ schema: "dbo", dbName: "sales", graphQlName: "sales", columns: [{ dbName: "region", graphQlName: "region" }, { dbName: "quarter", graphQlName: "quarter" }, { dbName: "amount", graphQlName: "amount" }] }] };
const payload = { salesPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1", "Q2", "_null_", ""], nullColumn: "_null_", rows: [{ region: "north", cells: { Q1: 12, Q2: 7, _null_: 1, "": 2 } }, { region: "south", cells: { Q1: 3, Q2: 9, _null_: 0, "": 0 } }] } };
function fetcher(response = payload) { return { query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema") ? schema : response)) }; }
const savedVisualQuery = { id: "north-sales", type: "query", name: "North sales", version: 1, definition: { kind: "bifrost.visual-query", version: 1, state: { tables: [{ table: "dbo.sales", alias: null }], columns: [], joins: [], filter: { op: "leaf", children: null, criterion: { table: "dbo.sales", column: "region", operator: "_eq", value: "north" } }, rowLimit: null } } };

describe("PivotPane", () => {
  it("renders every server cross-tab cell, including null and empty categories", async () => {
    const live = fetcher();
    render(<PivotPane fetcher={live as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByText("12");
    expect(screen.getByText("7")).toBeTruthy(); expect(screen.getByText("3")).toBeTruthy(); expect(screen.getByText("9")).toBeTruthy();
    expect(screen.getByText("(null)")).toBeTruthy(); expect(screen.getByText("(empty)")).toBeTruthy();
    expect(screen.queryByText("_null_")).toBeNull();
    const calls = live.query.mock.calls.map((call) => call[0]);
    expect(calls.some((query) => query.includes("salesPivot("))).toBe(true);
    expect(calls.every((query) => !query.includes("Aggregate"))).toBe(true);
  });

  // 98d864e9's sibling: a sum over a money column arrives as decimal text padded
  // to the scale ("5000.0000"); the cell reads like the grid, not the wire.
  it("shows money sums through the shared number formatter", async () => {
    const money = { salesPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1"], rows: [{ region: "north", cells: { Q1: "5000.0000" } }] } };
    render(<PivotPane fetcher={fetcher(money as never) as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    const shown = new Intl.NumberFormat(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 4 }).format(5000);
    expect(await screen.findByText(shown)).toBeTruthy();
    expect(screen.queryByText("5000.0000")).toBeNull();
  });

  // 213cf469's sibling: nothing re-ran the pivot over data changed elsewhere.
  it("re-runs the pivot on Refresh", async () => {
    const live = fetcher();
    render(<PivotPane fetcher={live as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByText("12");
    const pivots = () => live.query.mock.calls.filter(([q]) => String(q).includes("salesPivot(")).length;
    expect(pivots()).toBe(1);
    fireEvent.click(screen.getByRole("button", { name: "Refresh pivot data" }));
    await waitFor(() => expect(pivots()).toBe(2));
  });

  it("debounces one server re-query when a field moves between wells", async () => {
    vi.useFakeTimers(); const live = fetcher();
    render(<PivotPane fetcher={live as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await vi.advanceTimersByTimeAsync(300);
    expect(live.query).toHaveBeenCalledTimes(2);
    fireEvent.change(screen.getByLabelText("Add pivot row"), { target: { value: "amount" } });
    await vi.advanceTimersByTimeAsync(300);
    expect(live.query).toHaveBeenCalledTimes(3);
    vi.useRealTimers();
  });

  it("keeps the last successful grid visible and gives later cardinality errors actionable guidance", async () => {
    let pivots = 0;
    const live = { query: vi.fn((query: string) => query.includes("PaneSchema") ? Promise.resolve(schema) : ++pivots === 1 ? Promise.resolve(payload) : Promise.reject(new Error("Pivot column 'quarter' has more than 100 distinct values in scope, the most one pivot can have. Add a filter to narrow the pivot column, or pivot on a lower-cardinality column."))) };
    render(<PivotPane fetcher={live as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByText("12");
    fireEvent.change(screen.getByLabelText("Pivot aggregate"), { target: { value: "count" } });
    await screen.findByRole("alert");
    expect(screen.getByRole("alert").textContent).toContain("quarter");
    expect(screen.getByRole("alert").textContent).toContain("filter");
    // The server message (SqlExecutionManager) already carries the advice; the
    // pane appended it again (UI-043).
    expect(screen.getByRole("alert").textContent?.match(/lower-cardinality/g)).toHaveLength(1);
    expect(screen.getByText("12")).toBeTruthy();
  });

  it("resolves a saved query to the equivalent backing-table filter pivot", async () => {
    const direct = fetcher();
    const filteredDefinition: PivotDefinition = { ...definition, source: { kind: "table", table: "sales", filterType: "TableFiltersalesInput", filter: { region: { _eq: "north" } } } };
    render(<PivotPane fetcher={direct as never} initialDefinition={filteredDefinition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByText("12");
    const directCall = direct.query.mock.calls.find((call) => String(call[0]).includes("salesPivot("));
    cleanup();
    const saved = fetcher();
    const savedDefinition: PivotDefinition = { ...definition, source: { kind: "saved-query", table: "", savedQueryRef: "north-sales" } };
    render(<PivotPane fetcher={saved as never} initialDefinition={savedDefinition} store={{ list: vi.fn().mockResolvedValue([savedVisualQuery]) } as never} />);
    await screen.findByText("12");
    const savedCall = (saved.query.mock.calls as unknown as Array<[string, Record<string, unknown>?]>).find((call) => String(call[0]).includes("salesPivot("));
    expect(savedCall?.[0]).toBe(directCall?.[0]);
    expect(savedCall?.[1]).toEqual({ filter: { region: { _eq: "north" } } });
  });

  it("sends multiple row keys in one debounced pivot request", async () => {
    vi.useFakeTimers(); const live = fetcher();
    render(<PivotPane fetcher={live as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await vi.advanceTimersByTimeAsync(300);
    fireEvent.change(screen.getByLabelText("Add pivot row"), { target: { value: "amount" } });
    fireEvent.change(screen.getByLabelText("Add pivot row"), { target: { value: "quarter" } });
    await vi.advanceTimersByTimeAsync(300);
    const pivotCalls = live.query.mock.calls.filter((call) => String(call[0]).includes("salesPivot("));
    expect(pivotCalls).toHaveLength(2);
    expect(pivotCalls[1][0]).toContain("rowKeys: [region, amount]");
    vi.useRealTimers();
  });

  it("exports the entire rendered matrix with the shared exporter", async () => {
    const csv = await buildPivotCsv({ ...payload.salesPivot, truncated: false });
    expect(csv.split("\r\n")).toEqual(["\uFEFFregion,Q1,Q2,(null),(empty)", "north,12,7,1,2", "south,3,9,0,0"]);
  });

  // R2-12 sibling: the aggregate picker read "sum" and "avg"; each option is named.
  it("names each aggregate in its picker, and the chosen one is shown", () => {
    render(<PivotPane fetcher={fetcher() as never} initialDefinition={definition} />);
    const picker = screen.getByLabelText("Pivot aggregate") as HTMLSelectElement;
    expect(Array.from(picker.options).map((option) => [option.value, option.text])).toEqual([["count", "Count"], ["sum", "Sum"], ["avg", "Average"], ["min", "Minimum"], ["max", "Maximum"]]);
    expect(picker.selectedOptions[0].text).toBe("Sum");
  });

  it("saves and reopens an identical definition", async () => {
    const objects: any[] = []; const store = { list: vi.fn().mockResolvedValue(objects), put: vi.fn(async (item) => { const stored = { ...item, version: 1 }; objects.push(stored); return stored; }) };
    render(<PivotPane fetcher={fetcher() as never} initialDefinition={definition} store={store as never} />);
    fireEvent.change(screen.getByLabelText("Pivot name"), { target: { value: "Quarterly sales" } }); fireEvent.click(screen.getByRole("button", { name: "Save pivot" }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0].definition).toEqual(definition);
    await screen.findByRole("option", { name: "Quarterly sales" });
    fireEvent.change(screen.getByLabelText("Pivot aggregate"), { target: { value: "count" } });
    // The changed aggregate is unsaved, so opening asks first (A-20's sibling).
    fireEvent.change(screen.getByLabelText("Open saved pivot"), { target: { value: objects[0].id } });
    fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Discard and open" }));
    await waitFor(() => expect((screen.getByLabelText("Pivot aggregate") as HTMLSelectElement).value).toBe("sum"));
  });

  it("saves a saved-query-source pivot with its resolved backing table when no table was picked", async () => {
    const objects: any[] = [savedVisualQuery];
    const store = { list: vi.fn().mockResolvedValue(objects), put: vi.fn(async (item) => ({ ...item, version: 1 })) };
    const savedDefinition: PivotDefinition = { ...definition, source: { kind: "saved-query", table: "", savedQueryRef: "north-sales" } };
    render(<PivotPane fetcher={fetcher() as never} initialDefinition={savedDefinition} store={store as never} />);
    await screen.findByText("12");
    fireEvent.click(screen.getByRole("button", { name: "Save pivot" }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0].definition.source).toEqual({ kind: "saved-query", table: "sales", savedQueryRef: "north-sales" });
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("shows the server's truncation flag instead of presenting a partial pivot as whole", async () => {
    const truncated = { salesPivot: { ...payload.salesPivot, truncated: true } };
    render(<PivotPane fetcher={fetcher(truncated as never) as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByText("12");
    expect(screen.getByRole("status").textContent).toContain("Showing the first 2 rows");
  });

  it("re-saves an opened pivot in place instead of duplicating it", async () => {
    const objects: any[] = [{ id: "pivot-1", type: "query", name: "Quarterly", version: 4, definition }];
    const store = { list: vi.fn().mockResolvedValue(objects), put: vi.fn(async (item) => ({ ...item, version: item.version + 1 })) };
    render(<PivotPane fetcher={fetcher() as never} store={store as never} />);
    await screen.findByRole("option", { name: "Quarterly" });
    fireEvent.change(screen.getByLabelText("Open saved pivot"), { target: { value: "pivot-1" } });
    fireEvent.click(screen.getByRole("button", { name: "Save pivot" }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0]).toMatchObject({ id: "pivot-1", version: 4 });
  });

  it("shows a sum over a money column as the grid shows money", async () => {
    // Pivot cells used the bare number rule: a money sum read "2,755.8" beside grid cells reading "575.00".
    const moneySchema = { _dbSchema: [{ ...schema._dbSchema[0], columns: [{ dbName: "region", graphQlName: "region" }, { dbName: "quarter", graphQlName: "quarter" }, { dbName: "amount", graphQlName: "amount", dbType: "money", scale: null }] }] };
    const moneyPayload = { salesPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1"], rows: [{ region: "north", cells: { Q1: 2755.8 } }] } };
    const live = { query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema") ? moneySchema : moneyPayload)) };
    render(<PivotPane fetcher={live as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);

    const money = new Intl.NumberFormat(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 4 }).format(2755.8);
    expect(await screen.findByText(money)).toBeTruthy();
    expect(live.query.mock.calls.some(([query]) => /columns \{[^}]*dbType scale/.test(String(query)))).toBe(true);
  });

  it("deletes a saved pivot after an in-app confirm (UI-035)", async () => {
    const objects: any[] = [{ id: "pivot-1", type: "query", name: "Quarterly", version: 4, definition }];
    const store = { list: vi.fn().mockResolvedValue(objects), remove: vi.fn().mockResolvedValue(undefined) };
    render(<PivotPane fetcher={fetcher() as never} store={store as never} />);
    await screen.findByRole("option", { name: "Quarterly" });
    fireEvent.change(screen.getByLabelText("Open saved pivot"), { target: { value: "pivot-1" } });
    fireEvent.click(screen.getByRole("button", { name: "Delete pivot" }));
    fireEvent.click(within(await screen.findByRole("dialog", { name: "Delete pivot?" })).getByRole("button", { name: "Delete" }));
    await waitFor(() => expect(store.remove).toHaveBeenCalledWith("query", "pivot-1"));
    await waitFor(() => expect(screen.queryByRole("option", { name: "Quarterly" })).toBeNull());
  });

  it("does not tell the user to drag when the wells are lists (UI-043)", async () => {
    render(<PivotPane fetcher={fetcher() as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    const fields = screen.getByLabelText("Pivot fields");
    expect(fields.textContent).toMatch(/^Choose fields in Rows, Columns and Values below/);
  });

  // T-02: pivoting orders by customer listed customer ids where the grid shows names.
  describe("a foreign key in the pivot", () => {
    const fkSchema = { _dbSchema: [
      { schema: "dbo", dbName: "orders", graphQlName: "orders", labelColumn: "order_id", primaryKeys: ["order_id"],
        columns: [{ dbName: "order_id", graphQlName: "order_id" }, { dbName: "customer_id", graphQlName: "customer_id", dbType: "int" }, { dbName: "status", graphQlName: "status" }, { dbName: "total", graphQlName: "total" }],
        singleJoins: [{ fieldName: "customer", sourceColumnNames: ["customer_id"], destinationTable: "customers", destinationColumnNames: ["id"] }] },
      { schema: "dbo", dbName: "customers", graphQlName: "customers", labelColumn: "name", primaryKeys: ["id"],
        columns: [{ dbName: "id", graphQlName: "id" }, { dbName: "name", graphQlName: "name" }] },
    ] };
    // Two customers share a name: each keeps its own row, told apart by key.
    const customers = [{ key: 1, label: "Ada" }, { key: 2, label: "Grace" }, { key: 3, label: "Grace" }];
    function fkFetcher(pivot: unknown) {
      return { query: vi.fn(async (query: string, variables?: Record<string, unknown>) => {
        if (query.includes("PaneSchema")) return fkSchema;
        if (query.includes("ForeignLabels")) {
          const wanted = ((variables?.filter as Record<string, { _in: unknown[] }>).id._in).map(String);
          return { customers: { data: customers.filter((row) => wanted.includes(String(row.key))) } };
        }
        return pivot;
      }) };
    }
    const byCustomer: PivotDefinition = { kind: "bifrost.pivot", version: 1, source: { kind: "table", table: "orders" }, rowKeys: ["customer_id"], pivotColumn: "status", valueColumn: "total", aggregate: "sum" };
    const rowsPayload = { ordersPivot: { pivotColumn: "status", rowKeys: ["customer_id"], columns: ["Open"], rows: [{ customer_id: 1, cells: { Open: 5 } }, { customer_id: 2, cells: { Open: 6 } }, { customer_id: 3, cells: { Open: 7 } }, { customer_id: 4, cells: { Open: 8 } }] } };

    it("names each row by its linked row's label and keeps the key on the cell", async () => {
      const live = fkFetcher(rowsPayload);
      const { container } = render(<PivotPane fetcher={live as never} initialDefinition={byCustomer} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
      await screen.findByText("Ada");
      const keys = Array.from(container.querySelectorAll(".bifrost-pivot-grid tbody tr td:first-child"));
      // Customer 4 does not exist (T-07): its key reads marked, never as a real row.
      expect(keys.map((cell) => cell.textContent)).toEqual(["Ada", "Grace (#2)", "Grace (#3)", "4 (no matching Customers row)"]);
      expect(keys.map((cell) => cell.getAttribute("title"))).toEqual(["#1", "#2", "#3", "#4"]);
      const lookup = live.query.mock.calls.find(([query]) => String(query).includes("ForeignLabels"))!;
      expect(lookup[0]).toContain("customers(filter: $filter, limit: $limit) { data { key: id label: name } }");
      expect(lookup[1]).toEqual({ filter: { id: { _in: [1, 2, 3, 4] } }, limit: 4 });
    });

    it("names the pivot column's headers by label, from the header text back to an Int key", async () => {
      const byStatus: PivotDefinition = { ...byCustomer, rowKeys: ["status"], pivotColumn: "customer_id" };
      const payload = { ordersPivot: { pivotColumn: "customer_id", rowKeys: ["status"], columns: ["1", "2", "_null_"], nullColumn: "_null_", rows: [{ status: "Open", cells: { "1": 5, "2": 6, _null_: 1 } }] } };
      const live = fkFetcher(payload);
      const { container } = render(<PivotPane fetcher={live as never} initialDefinition={byStatus} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
      await screen.findByText("Ada");
      expect(Array.from(container.querySelectorAll(".bifrost-pivot-grid thead tr:nth-child(2) th")).map((th) => th.textContent)).toEqual(["Status", "Ada", "Grace", "(null)"]);
      const lookup = live.query.mock.calls.find(([query]) => String(query).includes("ForeignLabels"))!;
      expect(lookup[1]).toEqual({ filter: { id: { _in: [1, 2] } }, limit: 2 });
    });

    it("exports the labels it shows", async () => {
      const csv = await buildPivotCsv({ ...rowsPayload.ordersPivot, truncated: false, labels: { customer_id: new Map([["1", "Ada"]]) } }, (column) => column === "customer_id" ? "Customer" : column);
      expect(csv.split("\r\n")).toEqual(["\uFEFFCustomer,Open", "Ada,5", "2,6", "3,7", "4,8"]);
    });

    // T-07: a target labelled by its own key had no lookup, so customer 4,
    // which does not exist, read as a bare 4 like the rest.
    it("marks a key no row has when the target is labelled by its key, and leaves the others bare", async () => {
      const keySchema = { _dbSchema: fkSchema._dbSchema.map((table) => table.graphQlName === "customers" ? { ...table, labelColumn: "id" } : table) };
      const live = { query: vi.fn(async (query: string, variables?: Record<string, unknown>) => {
        if (query.includes("PaneSchema")) return keySchema;
        if (query.includes("ForeignLabels")) {
          const wanted = ((variables?.filter as Record<string, { _in: unknown[] }>).id._in).map(String);
          return { customers: { data: customers.filter((row) => wanted.includes(String(row.key))).map((row) => ({ key: row.key, label: row.key })) } };
        }
        return rowsPayload;
      }) };
      const { container } = render(<PivotPane fetcher={live as never} initialDefinition={byCustomer} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
      await screen.findByText("4 (no matching Customers row)");
      const keys = Array.from(container.querySelectorAll(".bifrost-pivot-grid tbody tr td:first-child"));
      expect(keys.map((cell) => cell.textContent)).toEqual(["1", "2", "3", "4 (no matching Customers row)"]);
      const lookup = live.query.mock.calls.find(([query]) => String(query).includes("ForeignLabels"))!;
      expect(lookup[0]).toContain("data { key: id label: id }");
    });

    it("shows the keys when the label lookup fails", async () => {
      const live = fkFetcher(rowsPayload);
      live.query.mockImplementation(async (query: string) => {
        if (query.includes("PaneSchema")) return fkSchema;
        if (query.includes("ForeignLabels")) throw new Error("customers is not readable");
        return rowsPayload;
      });
      const { container } = render(<PivotPane fetcher={live as never} initialDefinition={byCustomer} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
      await waitFor(() => expect(live.query.mock.calls.some(([query]) => String(query).includes("ForeignLabels"))).toBe(true));
      await waitFor(() => expect(Array.from(container.querySelectorAll(".bifrost-pivot-grid tbody tr td:first-child")).map((cell) => cell.textContent)).toEqual(["1", "2", "3", "4"]));
      expect(screen.queryByRole("alert")).toBeNull();
    });
  });
});

describe("PivotPane matrix: totals, formatting and drill-through", () => {
  const withTotals: PivotDefinition = { ...definition, totals: undefined, aggregate: "avg" };
  const matrix = { salesPivot: { pivotColumn: "quarter", rowKeys: ["region"], columns: ["Q1", "Q2"], rows: [{ region: "north", cells: { Q1: 10, Q2: 30 } }, { region: "south", cells: { Q1: 50, Q2: null } }] } };
  // Server averages over the rows, never the cells' sums (north's cells sum to 40).
  const totals = { _rowTotals: [{ region: "north", _avg: { amount: 17 } }, { region: "south", _avg: { amount: 50 } }], _columnTotals: [{ quarter: "Q1", _avg: { amount: 33 } }, { quarter: "Q2", _avg: { amount: 30 } }], _grandTotal: [{ _avg: { amount: 31.25 } }] };
  const server = () => ({ query: vi.fn((query: string) => Promise.resolve(query.includes("PaneSchema") ? schema : query.includes("PivotTotals") ? totals : matrix)) });

  it("shows each row's, each column's and the grand total from the server's aggregates", async () => {
    const live = server();
    const { container } = render(<PivotPane fetcher={live as never} initialDefinition={withTotals} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await waitFor(() => expect(container.querySelector("tfoot")).not.toBeNull());
    const rows = Array.from(container.querySelectorAll(".bifrost-pivot-grid tbody tr")).map((row) => Array.from(row.children).map((cell) => cell.textContent));
    expect(rows).toEqual([["north", "10", "30", "17"], ["south", "50", "", "50"]]);
    expect(Array.from(container.querySelectorAll("tfoot tr > *")).map((cell) => cell.textContent)).toEqual(["Total", "33", "30", "31.25"]);
    const totalsQuery = live.query.mock.calls.map(([q]) => String(q)).find((q) => q.includes("PivotTotals"));
    expect(totalsQuery).toContain("_rowTotals: salesAggregate(limit: 2, groupBy: [region]) { region _avg { amount } }");
  });

  it("colours each body cell on the scale and keeps its number", async () => {
    const { container } = render(<PivotPane fetcher={server() as never} initialDefinition={{ ...withTotals, format: "scale" }} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    await screen.findByText("50");
    const cell = (text: string) => Array.from(container.querySelectorAll<HTMLElement>("tbody td.bifrost-pivot-cell")).find((td) => td.textContent === text)!;
    expect(cell("10").style.background).toBe("var(--chart-seq-1)");
    expect(cell("50").style.background).toBe("var(--chart-seq-5)");
    expect(cell("50").style.color).toBe("var(--chart-seq-5-ink)");
    expect((screen.getByLabelText("Pivot cell formatting") as HTMLSelectElement).value).toBe("scale");
  });

  it("opens the grid on the rows a cell counts", async () => {
    const onDrill = vi.fn();
    render(<PivotPane fetcher={server() as never} initialDefinition={withTotals} onDrill={onDrill} store={{ list: vi.fn().mockResolvedValue([]) } as never} />);
    fireEvent.click(await screen.findByRole("button", { name: "Show rows for north, Q2: 30" }));
    expect(onDrill).toHaveBeenCalledWith("sales", [{ column: "region", operator: "_eq", value: "north" }, { column: "quarter", operator: "_eq", value: "Q2" }]);
  });

  it("writes the totals into the CSV", async () => {
    const csv = await buildPivotCsv({ ...matrix.salesPivot, truncated: false }, (column) => column, parsePivotTotals({ _rowTotals: [{ region: "north", _sum: { amount: 17 } }, { region: "south", _sum: { amount: 50 } }], _columnTotals: [{ quarter: "Q1", _sum: { amount: 33 } }, { quarter: "Q2", _sum: { amount: 30 } }], _grandTotal: [{ _sum: { amount: 31.25 } }] }, { ...withTotals, rowKeys: ["region"], pivotColumn: "quarter", valueColumn: "amount", aggregate: "sum" }));
    expect(csv.startsWith("\uFEFF")).toBe(true);
    expect(csv.trim().split(/\r?\n/)).toEqual(["region,Q1,Q2,Total", "north,10,30,17", "south,50,,50", "Total,33,30,31.25"]);
  });
});

// The Keys fixture (A-09): rows Label (NULL, "", 'NULL', '(blank)'), columns
// Yr, Count. NULL and "" both read as nothing: two nameless rows.
describe("pivot groups for NULL, empty and marker-like keys", () => {
  const keys = parsePivotPayload({
    pivotColumn: "label", rowKeys: ["part"], columns: ["(null)", "_null_", ""], nullColumn: "_null_",
    rows: [
      { part: null, cells: { "(null)": 1, _null_: 2, "": 3 } },
      { part: "", cells: { "(null)": 4, _null_: 5, "": 6 } },
      { part: "NULL", cells: { "(null)": 7, _null_: 8, "": 9 } },
      { part: "(blank)", cells: { "(null)": 10, _null_: 11, "": 12 } },
    ],
  });

  it("names every row and column key apart", () => {
    const { container } = render(<PivotGrid result={keys} />);
    const rowHeads = Array.from(container.querySelectorAll(".bifrost-pivot-grid tbody tr")).map((row) => row.querySelector("td")?.textContent);
    expect(rowHeads).toEqual(["(null)", "(empty)", "'NULL'", "'(blank)'"]);
    const colHeads = Array.from(container.querySelectorAll(".bifrost-pivot-grid thead tr:nth-child(2) th")).map((th) => th.textContent);
    expect(colHeads).toEqual(["part", "'(null)'", "(null)", "(empty)"]);
  });

  it("drills each cell to its own keys: _null_ for NULL, _eq for the empty string and the text '(null)'", () => {
    const onDrill = vi.fn();
    render(<PivotGrid result={keys} onDrill={onDrill} />);
    fireEvent.click(screen.getByRole("button", { name: "Show rows for empty string, the text '(null)': 4" }));
    fireEvent.click(screen.getByRole("button", { name: "Show rows for no value (NULL), no value (NULL): 2" }));
    fireEvent.click(screen.getByRole("button", { name: "Show rows for the text 'NULL', empty string: 9" }));
    expect(onDrill.mock.calls).toEqual([
      [[{ column: "part", operator: "_eq", value: "" }, { column: "label", operator: "_eq", value: "(null)" }]],
      [[{ column: "part", operator: "_null", value: true }, { column: "label", operator: "_null", value: true }]],
      [[{ column: "part", operator: "_eq", value: "NULL" }, { column: "label", operator: "_eq", value: "" }]],
    ]);
  });

  it("puts the NULL column's total under the NULL column, not under the text '(null)'", () => {
    const definition: PivotDefinition = { kind: "bifrost.pivot", version: 1, source: { kind: "table", table: "qa_keys" }, rowKeys: ["part"], pivotColumn: "label", valueColumn: "n", aggregate: "count" };
    const totals = parsePivotTotals({
      _rowTotals: [{ part: null, _count: 6 }, { part: "", _count: 15 }, { part: "NULL", _count: 24 }, { part: "(blank)", _count: 33 }],
      _columnTotals: [{ label: "(null)", _count: 22 }, { label: null, _count: 26 }, { label: "", _count: 30 }],
      _grandTotal: [{ _count: 78 }],
    }, definition);
    const { container } = render(<PivotGrid result={keys} totals={totals} />);
    const totalRow = Array.from(container.querySelectorAll("tfoot td")).map((cell) => cell.textContent);
    expect(totalRow).toEqual(["22", "26", "30", "78"]);
    const rowTotals = Array.from(container.querySelectorAll("tbody td.bifrost-pivot-total")).map((cell) => cell.textContent);
    expect(rowTotals).toEqual(["6", "15", "24", "33"]);
  });
});

// A-20's sibling: Open saved pivot replaced an edited pivot on the click.
describe("an unsaved pivot", () => {
  it("asks before Open saved pivot discards it", async () => {
    const objects: any[] = [{ id: "pivot-1", type: "query", name: "Quarterly", version: 4, definition }];
    render(<PivotPane fetcher={fetcher() as never} initialDefinition={definition} store={{ list: vi.fn().mockResolvedValue(objects) } as never} />);
    await screen.findByRole("option", { name: "Quarterly" });
    fireEvent.change(screen.getByLabelText("Pivot name"), { target: { value: "My edits" } });
    fireEvent.change(screen.getByLabelText("Open saved pivot"), { target: { value: "pivot-1" } });
    const dialog = await screen.findByRole("dialog");
    expect(dialog.textContent).toContain('The pivot has unsaved changes. Discard them and open "Quarterly"?');
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect((screen.getByLabelText("Pivot name") as HTMLInputElement).value).toBe("My edits");
    fireEvent.change(screen.getByLabelText("Open saved pivot"), { target: { value: "pivot-1" } });
    fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Discard and open" }));
    await waitFor(() => expect((screen.getByLabelText("Pivot name") as HTMLInputElement).value).toBe("Quarterly"));
  });
});

describe("PivotPane rows, filter and status", () => {
  const store = () => ({ list: vi.fn().mockResolvedValue([]), put: vi.fn(async (item) => ({ ...item, version: 1 })) });

  it("does not offer the Columns field as a row, and says why a dropped one is refused", async () => {
    render(<PivotPane fetcher={fetcher() as never} initialDefinition={definition} store={store() as never} />);
    await screen.findByText("12");
    const picker = screen.getByLabelText("Add pivot row");
    expect(within(picker).queryByRole("option", { name: "Quarter" })).toBeNull();
    expect(within(picker).getByRole("option", { name: "Amount" })).toBeTruthy();
    fireEvent.drop(screen.getByRole("group", { name: "Pivot rows" }), { dataTransfer: { getData: () => "quarter" } });
    expect(screen.getByText("Quarter is the Columns field, so it can't also be a row.")).toBeTruthy();
  });

  it("shows a table source's filter and removes it", async () => {
    const live = fetcher();
    render(<PivotPane fetcher={live as never} initialDefinition={{ ...definition, source: { kind: "table", table: "sales", filter: { region: { _eq: "north" } }, filterType: "TableFiltersalesInput" } }} store={store() as never} />);
    await screen.findByText("12");
    expect(screen.getByRole("region", { name: "Pivot filters" }).textContent).toContain("Region: north");
    fireEvent.click(screen.getByRole("button", { name: "Remove filter Region: north" }));
    await waitFor(() => expect(String(live.query.mock.calls[live.query.mock.calls.length - 1][0])).not.toContain("$filter"));
    expect(screen.queryByRole("region", { name: "Pivot filters" })).toBeNull();
  });

  it("drops \"Saved\" once the pivot is changed", async () => {
    render(<PivotPane fetcher={fetcher() as never} initialDefinition={definition} store={store() as never} />);
    fireEvent.change(screen.getByLabelText("Pivot name"), { target: { value: "Quarterly" } });
    fireEvent.click(screen.getByRole("button", { name: "Save pivot" }));
    await screen.findByText('Saved "Quarterly".');
    fireEvent.change(screen.getByLabelText("Pivot aggregate"), { target: { value: "count" } });
    expect(screen.queryByText('Saved "Quarterly".')).toBeNull();
  });
});
