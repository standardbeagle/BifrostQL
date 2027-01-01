// @vitest-environment jsdom
/**
 * Component tests for the saved-query surface of the designer pane — the
 * persistence path, where the non-destructive invariants can actually break:
 * rename must keep the id and store the definition it was given, delete must
 * only remove on a confirmed prompt, a drifted design must not be writable back
 * to the store, and an open request must not silently discard unsaved edits.
 */

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import type { SavedObject } from "@standardbeagle/edit-db";
import type { BuilderSchema } from "../lib/builder-bridge";
import {
  addTable,
  addJoin,
  toggleColumnShow,
  emptyDesignerState,
  type DesignerState,
} from "./designer-state";
import { serializeQuery } from "./saved-query";
import { splitProblems } from "../split-layout.testkit";

const bridge = vi.hoisted(() => ({
  isBuilderBridgeAvailable: vi.fn(() => true),
  getBuilderSchema: vi.fn(),
  buildSql: vi.fn(),
  buildAndExec: vi.fn(),
}));
const store = vi.hoisted(() => ({
  put: vi.fn(),
  remove: vi.fn(),
  list: vi.fn(),
  get: vi.fn(),
}));

vi.mock("../lib/builder-bridge", () => bridge);
vi.mock("./saved-query-store", () => ({
  savedQueryStore: store,
  SAVED_QUERY_TYPE: "query",
  newQueryId: () => "new-id",
  listSavedQueries: () => store.list("query"),
}));

// Imported after the mocks so the pane picks them up.
const { QueryBuilderPane } = await import("./QueryBuilderPane");
const { QueryBuilderWorkspace } = await import("./QueryBuilderWorkspace");

/**
 * UI-040: save/rename/delete/discard asked through window.prompt and
 * window.confirm. They ask through in-app dialogs now; these helpers answer
 * them, and every test that answers one also asserts the browser's own dialog
 * was never called.
 */
async function answerPrompt(title: string, value: string, submit: string) {
  const dialog = await screen.findByRole("dialog", { name: title });
  fireEvent.change(within(dialog).getByLabelText("Query name"), { target: { value } });
  fireEvent.click(within(dialog).getByRole("button", { name: submit }));
}
async function answerConfirm(title: string, choice: string) {
  const dialog = await screen.findByRole("dialog", { name: title });
  fireEvent.click(within(dialog).getByRole("button", { name: choice }));
}
function forbidNativeDialogs() {
  const native = { prompt: vi.fn(() => null), confirm: vi.fn(() => true) };
  vi.stubGlobal("prompt", native.prompt);
  vi.stubGlobal("confirm", native.confirm);
  return native;
}

/** Two tables; `orders.total` is the column the drift cases drop. */
function schema(): BuilderSchema {
  return {
    tables: [
      { schema: "dbo", name: "customers", qualified: "dbo.customers", graphQlName: "customers" },
      { schema: "dbo", name: "orders", qualified: "dbo.orders", graphQlName: "orders" },
    ],
    columns: [
      { table: "dbo.customers", name: "id", graphQlName: "id", type: "int", nullable: false, isPrimaryKey: true },
      { table: "dbo.customers", name: "name", graphQlName: "name", type: "varchar", nullable: true, isPrimaryKey: false },
      { table: "dbo.orders", name: "id", graphQlName: "id", type: "int", nullable: false, isPrimaryKey: true },
      { table: "dbo.orders", name: "customer_id", graphQlName: "customer_id", type: "int", nullable: true, isPrimaryKey: false },
      { table: "dbo.orders", name: "total", graphQlName: "total", type: "decimal", nullable: true, isPrimaryKey: false },
    ],
    relationships: [],
  };
}

function withoutOrdersTotal(): BuilderSchema {
  const live = schema();
  live.columns = live.columns.filter((c) => !(c.table === "dbo.orders" && c.name === "total"));
  return live;
}

/** customers ⟕ orders, showing customers.name and orders.total. */
function designedState(): DesignerState {
  let s = addTable(emptyDesignerState, "dbo.customers");
  s = addTable(s, "dbo.orders");
  s = addJoin(s, {
    leftTable: "dbo.customers",
    leftColumns: ["id"],
    rightTable: "dbo.orders",
    rightColumns: ["customer_id"],
    type: "inner",
  });
  s = toggleColumnShow(s, "dbo.customers", "name");
  s = toggleColumnShow(s, "dbo.orders", "total");
  return s;
}

function savedQuery(definition: unknown = serializeQuery(designedState())): SavedObject {
  return {
    id: "q-1",
    type: "query",
    name: "Orders by customer",
    definition,
    version: 3,
  } as SavedObject;
}

function button(name: RegExp | string): HTMLButtonElement {
  return screen.getByRole("button", { name }) as HTMLButtonElement;
}

/** Renders the pane with a query already open, as the shell does. */
async function openPane(query: SavedObject, live: BuilderSchema = schema()) {
  bridge.getBuilderSchema.mockResolvedValue(live);
  const onOpenHandled = vi.fn();
  const view = render(<QueryBuilderPane openRequest={query} onOpenHandled={onOpenHandled} />);
  await screen.findByText(query.name);
  return { ...view, onOpenHandled };
}

beforeEach(() => {
  vi.clearAllMocks();
  store.put.mockImplementation(async (o: SavedObject) => ({ ...o, version: o.version + 1 }));
  store.remove.mockResolvedValue(undefined);
  store.list.mockResolvedValue([]);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("criteria grid", () => {
  function leaves(node: any, out: Array<{ column: string; operator: string }> = []) {
    if (!node) return out;
    if (node.op === "leaf" && node.criterion) out.push(node.criterion);
    for (const child of node.children ?? []) leaves(child, out);
    return out;
  }

  it("keeps an operator picked in an empty cell before the value is typed", async () => {
    await openPane(savedQuery());
    bridge.buildSql.mockResolvedValue({ sql: "SELECT 1" });

    // The natural order: choose the operator first, then type the value.
    fireEvent.change(screen.getByLabelText("total operator 0"), { target: { value: "_gt" } });
    expect((screen.getByLabelText("total operator 0") as HTMLSelectElement).value).toBe("_gt");
    fireEvent.change(screen.getByLabelText("total value 0"), { target: { value: "5" } });

    fireEvent.click(button("View SQL"));
    await waitFor(() => expect(bridge.buildSql).toHaveBeenCalledTimes(1));
    const spec = bridge.buildSql.mock.calls[0][0];
    const total = leaves(spec.filter).filter((c) => c.column === "total");
    expect(total.map((c) => c.operator)).toEqual(["_gt"]);
  });
});

describe("rename", () => {
  it("keeps the id and stores the definition unchanged", async () => {
    const query = savedQuery();
    await openPane(query);
    const native = forbidNativeDialogs();

    fireEvent.click(button(/rename/i));
    await answerPrompt("Rename query", "Renamed query", "Rename");

    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    const written = store.put.mock.calls[0][0] as SavedObject;
    expect(written.id).toBe("q-1"); // the SAME id — a rename is not a new object
    expect(written.name).toBe("Renamed query");
    expect(written.version).toBe(3); // optimistic-concurrency echo
    expect(written.definition).toEqual(query.definition); // definition untouched
    expect(native.prompt).not.toHaveBeenCalled();
  });

  it("does not write a drifted definition back repaired or rewritten", async () => {
    // The persistence path is where the "never rewrites the definition" invariant
    // can actually break: a rename of a query whose column was dropped must store
    // exactly the bytes it read, not a re-derived (self-healed) definition.
    const query = savedQuery();
    const before = JSON.stringify(query.definition);
    await openPane(query, withoutOrdersTotal());
    forbidNativeDialogs();

    fireEvent.click(button(/rename/i));
    await answerPrompt("Rename query", "Still broken", "Rename");

    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    const written = store.put.mock.calls[0][0] as SavedObject;
    expect(JSON.stringify(written.definition)).toBe(before);
  });
});

describe("delete", () => {
  it("removes the saved query only when the confirmation is accepted", async () => {
    await openPane(savedQuery());
    const native = forbidNativeDialogs();

    fireEvent.click(button(/delete/i));
    await answerConfirm("Delete saved query?", "Delete");

    await waitFor(() => expect(store.remove).toHaveBeenCalledWith("query", "q-1"));
    expect(native.confirm).not.toHaveBeenCalled();
  });

  it("never removes anything when the confirmation is declined", async () => {
    await openPane(savedQuery());
    const native = forbidNativeDialogs();

    fireEvent.click(button(/delete/i));
    await answerConfirm("Delete saved query?", "Cancel");

    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(store.remove).not.toHaveBeenCalled();
    expect(native.confirm).not.toHaveBeenCalled();
  });
});

describe("removing tables", () => {
  it("detaches the saved query once the last table is removed, so Save cannot overwrite it", async () => {
    bridge.getBuilderSchema.mockResolvedValue(schema());
    const onActiveChange = vi.fn();
    render(<QueryBuilderPane openRequest={savedQuery()} onActiveChange={onActiveChange} />);
    await screen.findByText("Orders by customer");

    fireEvent.click(button("Remove Customers"));
    expect(screen.queryByText("Orders by customer")).not.toBeNull();
    fireEvent.click(button("Remove Orders"));

    expect(screen.queryByText("Orders by customer")).toBeNull();
    expect(onActiveChange).toHaveBeenLastCalledWith(null);
    expect(button("Save").disabled).toBe(true);
    expect(button(/delete/i).disabled).toBe(true);

    fireEvent.click(button("Add Customers"));
    fireEvent.click(button("Save"));
    await screen.findByRole("dialog", { name: "Save query as" });
    expect(store.put).not.toHaveBeenCalled();
  });

  it("drops a join offer that names a removed table", async () => {
    const live = schema();
    live.columns.push({ table: "dbo.orders", name: "billed_to", graphQlName: "billed_to", type: "int", nullable: true, isPrimaryKey: false });
    live.relationships = ["customer_id", "billed_to"].map((column) => ({
      leftTable: "dbo.orders", leftColumns: [column], rightTable: "dbo.customers", rightColumns: ["id"],
    }));
    bridge.getBuilderSchema.mockResolvedValue(live);
    render(<QueryBuilderPane />);

    fireEvent.click(await screen.findByRole("button", { name: "Add Customers" }));
    fireEvent.click(button("Add Orders"));
    expect(screen.queryByText("Multiple join paths — pick one:")).not.toBeNull();
    fireEvent.click(button("Remove Orders"));

    expect(screen.queryByText("Multiple join paths — pick one:")).toBeNull();
  });
});

describe("degraded mode", () => {
  it("blocks every action that would run or store a drifted design", async () => {
    await openPane(savedQuery(), withoutOrdersTotal());

    expect((await screen.findByRole("alert")).textContent).toContain("dbo.orders.total");
    expect(button(/^save$/i).disabled).toBe(true);
    expect(button(/save as/i).disabled).toBe(true);
    expect(button(/view sql/i).disabled).toBe(true);
    expect(button(/^run$/i).disabled).toBe(true);
  });

  it("opens degraded even when the stored definition carries an empty fingerprint", async () => {
    // A definition from an older build whose persisted fingerprint under-reports
    // the design's references: the state still references the dropped column, so
    // the drift verdict must come from the state, not the stored side-copy.
    const stale = { ...serializeQuery(designedState()), fingerprint: { tables: [], columns: [] } };
    await openPane(savedQuery(stale), withoutOrdersTotal());

    expect((await screen.findByRole("alert")).textContent).toContain("dbo.orders.total");
    expect(button(/^save$/i).disabled).toBe(true);
  });
});

describe("open request", () => {
  it("is consumed one-shot so a remount cannot replay it", async () => {
    const { onOpenHandled } = await openPane(savedQuery());

    expect(onOpenHandled).toHaveBeenCalledTimes(1);
  });

  it("reports a definition it cannot open instead of crashing the pane", async () => {
    // A column with no criteria array: designer-state reads c.criteria inside a
    // render-time memo, and there is no ErrorBoundary — this must be reported.
    const malformed = {
      kind: "bifrost.visual-query",
      version: 1,
      state: {
        tables: [{ table: "dbo.orders", alias: null }],
        columns: [{ tableRef: "dbo.orders", column: "total", show: true, sort: "none" }],
        joins: [],
      },
    };
    bridge.getBuilderSchema.mockResolvedValue(schema());
    render(<QueryBuilderPane openRequest={savedQuery(malformed)} />);

    expect((await screen.findByRole("alert")).textContent).toContain(
      "is not a saved visual query this version can open",
    );
  });

  it("confirms before discarding unsaved edits, and keeps them when declined", async () => {
    bridge.getBuilderSchema.mockResolvedValue(schema());
    const { rerender } = render(<QueryBuilderPane />);
    // Unsaved work on the canvas: add a table from the palette.
    fireEvent.click(await screen.findByRole("button", { name: "Add Customers" }));
    await screen.findByLabelText(/unsaved changes/i);

    const native = forbidNativeDialogs();
    rerender(<QueryBuilderPane openRequest={savedQuery()} />);

    await answerConfirm("Discard unsaved changes?", "Cancel");
    // Declined: the canvas keeps the unsaved design, and no query is now open.
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(screen.getByText("Untitled query")).toBeTruthy();
    expect(native.confirm).not.toHaveBeenCalled();
  });
});

// UI-051: Disconnect asks before it drops a design with unsaved changes; the
// pane reports its own dirty flag into the shell's unsaved-work seam.
describe("unsaved work", () => {
  it("reports the design while it has unsaved changes", async () => {
    const { createUnsavedWorkStore, UnsavedWorkProvider } = await import("../lib/unsaved-work");
    const unsaved = createUnsavedWorkStore();
    bridge.getBuilderSchema.mockResolvedValue(schema());
    render(<UnsavedWorkProvider store={unsaved}><QueryBuilderPane /></UnsavedWorkProvider>);
    const add = await screen.findByRole("button", { name: "Add Customers" });
    expect(unsaved.pending()).toEqual([]);

    fireEvent.click(add);
    await screen.findByLabelText(/unsaved changes/i);
    expect(unsaved.pending()).toEqual(["query builder design"]);
  });
});

describe("edit-as-query seed", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    bridge.isBuilderBridgeAvailable.mockReturnValue(true);
  });
  afterEach(cleanup);

  it("seeds a fresh design on the named table and consumes the seed once", async () => {
    bridge.getBuilderSchema.mockResolvedValue(schema());
    const onSeedHandled = vi.fn();
    render(<QueryBuilderPane seedTable="dbo.orders" onSeedHandled={onSeedHandled} />);

    // The table lands on the canvas (palette + canvas both show it; assert at least one).
    await waitFor(() => expect(screen.getAllByText(/orders/).length).toBeGreaterThan(0));
    await waitFor(() => expect(onSeedHandled).toHaveBeenCalledTimes(1));
  });

  // Dirty means changed, not "has tables": an untouched seeded design holds
  // nothing to discard, so a second seed must not ask.
  it("does not ask to discard an untouched seeded design", async () => {
    bridge.getBuilderSchema.mockResolvedValue(schema());
    const confirm = vi.fn(() => false);
    vi.stubGlobal("confirm", confirm);
    const { rerender } = render(<QueryBuilderPane seedTable="dbo.orders" onSeedHandled={() => {}} />);
    await waitFor(() => expect(screen.getAllByText(/orders/i).length).toBeGreaterThan(0));
    expect(screen.queryByLabelText(/unsaved changes/i)).toBeNull();

    rerender(<QueryBuilderPane seedTable="dbo.customers" onSeedHandled={() => {}} />);
    await waitFor(() => expect(screen.getAllByText(/customers/i).length).toBeGreaterThan(1));
    expect(confirm).not.toHaveBeenCalled();
    expect(screen.queryByRole("dialog")).toBeNull();
    vi.unstubAllGlobals();
  });

  /** dbo.orders (GraphQL dbo_orders) plus sales.orders (sales_orders): one bare name, neither GraphQL name equal to it. */
  function twoSchemas(): BuilderSchema {
    const base = schema();
    return {
      ...base,
      tables: [...base.tables.map((t) => (t.qualified === "dbo.orders" ? { ...t, graphQlName: "dbo_orders" } : t)), { schema: "sales", name: "orders", qualified: "sales.orders", graphQlName: "sales_orders" }],
      columns: [...base.columns, { table: "sales.orders", name: "id", graphQlName: "id", type: "int", nullable: false, isPrimaryKey: true }],
    };
  }

  it("seeds by GraphQL name, landing on the second schema's same-named table", async () => {
    // The grid knows a table by its GraphQL name; the bare DB name "orders"
    // would seed dbo.orders for a click on sales.orders.
    bridge.getBuilderSchema.mockResolvedValue(twoSchemas());
    const onSeedHandled = vi.fn();
    render(<QueryBuilderPane seedTable="sales_orders" onSeedHandled={onSeedHandled} />);
    await waitFor(() => expect(onSeedHandled).toHaveBeenCalledTimes(1));
    expect(screen.getByRole("button", { name: "Remove Orders (sales)" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Remove Orders (dbo)" })).toBeNull();
  });

  it("refuses a bare DB name that exists in two schemas", async () => {
    bridge.getBuilderSchema.mockResolvedValue(twoSchemas());
    const onSeedHandled = vi.fn();
    render(<QueryBuilderPane seedTable="orders" onSeedHandled={onSeedHandled} />);
    await waitFor(() => expect(onSeedHandled).toHaveBeenCalledTimes(1));
    expect(screen.getByText(/'orders' was not found in the query builder schema/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Remove Orders (dbo)" })).toBeNull();
  });

  it("refuses a bare name two schemas share, like an unknown table, and seeds the qualified one", async () => {
    // dbo.orders is listed first, so a first-match lookup would silently seed it.
    bridge.getBuilderSchema.mockResolvedValue(twoSchemas());
    const bareHandled = vi.fn();
    render(<QueryBuilderPane seedTable="orders" onSeedHandled={bareHandled} />);
    await waitFor(() =>
      expect(screen.getByText(/'orders' was not found in the query builder schema/)).toBeTruthy());
    expect(bareHandled).toHaveBeenCalledTimes(1);
    cleanup();

    bridge.getBuilderSchema.mockResolvedValue(twoSchemas());
    const qualifiedHandled = vi.fn();
    render(<QueryBuilderPane seedTable="sales.orders" onSeedHandled={qualifiedHandled} />);
    await waitFor(() => expect(qualifiedHandled).toHaveBeenCalledTimes(1));
    expect(screen.queryByText(/was not found in the query builder schema/)).toBeNull();
  });

  it("reports an unknown table as an explicit error, never a silent no-op", async () => {
    bridge.getBuilderSchema.mockResolvedValue(schema());
    const onSeedHandled = vi.fn();
    render(<QueryBuilderPane seedTable="no_such_table" onSeedHandled={onSeedHandled} />);

    await waitFor(() =>
      expect(screen.getByText(/'no_such_table' was not found in the query builder schema/)).toBeTruthy());
    expect(onSeedHandled).toHaveBeenCalledTimes(1);
  });
});

describe("row limit", () => {
  it("sends the typed row limit with Run, and clears it back to the server cap", async () => {
    // Regression: the designer state carried rowLimit but the pane had no control for
    // it, so every Run asked for the server cap and no smaller window was reachable.
    bridge.buildAndExec.mockResolvedValue({ sql: "SELECT 1", columns: [], rows: [], rowsAffected: -1, truncated: false });
    await openPane(savedQuery());

    const input = screen.getByLabelText("Row limit") as HTMLInputElement;
    fireEvent.change(input, { target: { value: "25" } });
    fireEvent.click(button("Run"));
    await waitFor(() => expect(bridge.buildAndExec).toHaveBeenCalledTimes(1));
    expect(bridge.buildAndExec.mock.calls[0][0].rowLimit).toBe(25);

    fireEvent.change(input, { target: { value: "" } });
    fireEvent.click(button("Run"));
    await waitFor(() => expect(bridge.buildAndExec).toHaveBeenCalledTimes(2));
    expect(bridge.buildAndExec.mock.calls[1][0].rowLimit).toBeNull();
  });
});

// A-17: "0" in the row limit cleared it, and Run then asked for the server cap
// (LIMIT 1001) instead of the 2 rows the design had; "1.5" became 1.
describe("row limit refuses what it cannot run", () => {
  it.each(["0", "-1", "1.5"])("keeps the last valid limit for %s, on blur and on Run", async (bad) => {
    bridge.buildAndExec.mockResolvedValue({ sql: "SELECT 1", columns: [], rows: [], rowsAffected: -1, truncated: false });
    await openPane(savedQuery());
    const input = screen.getByLabelText("Row limit") as HTMLInputElement;
    fireEvent.change(input, { target: { value: "2" } });

    fireEvent.change(input, { target: { value: bad } });
    expect(input.getAttribute("aria-invalid")).toBe("true");
    expect(screen.getByRole("alert").textContent).toBe("Row limit must be a whole number of at least 1, or blank. Keeping 2.");
    fireEvent.click(button("Run"));
    await waitFor(() => expect(bridge.buildAndExec).toHaveBeenCalledTimes(1));
    expect(bridge.buildAndExec.mock.calls[0][0].rowLimit).toBe(2);

    fireEvent.blur(input);
    expect(input.value).toBe("2");
    expect(input.getAttribute("aria-invalid")).toBeNull();
  });
});

// The builder's result count read "1 row(s)" after the SQL console's moved to
// rowCount (A-24 sibling).
describe("builder result count", () => {
  it.each([[1, "1 row"], [2, "2 rows"]])("words %i result rows as %s", async (n, text) => {
    bridge.buildAndExec.mockResolvedValue({ sql: "SELECT 1", columns: [{ name: "id", type: "int" }], rows: Array.from({ length: n }, (_, i) => [i]), rowsAffected: -1, truncated: false });
    await openPane(savedQuery());
    fireEvent.click(button("Run"));
    const toolbar = document.querySelector<HTMLElement>(".bifrost-qbe-toolbar")!;
    await waitFor(() => expect(toolbar.textContent).toContain(text));
    expect(toolbar.textContent).not.toContain("row(s)");
  });
});

// A-04: at 375 px the palette's Add button lay past the pane's clip, the
// palette a fixed 220 px beside the canvas. The palette and canvas are a
// .bifrost-split, which stacks in a narrow window.
describe("query builder in a narrow window", () => {
  it("puts the palette and canvas in the shared split, with no inline width to outrank it", async () => {
    await openPane(savedQuery());
    const side = document.querySelector<HTMLElement>(".qbe-palette")!;
    const main = document.querySelector<HTMLElement>(".qbe-canvas")!.closest<HTMLElement>(".bifrost-split__main")!;
    expect(splitProblems(side.parentElement!, side, main)).toEqual([]);
    expect(side.style.getPropertyValue("--bifrost-split-size")).toBe("220px");
    expect(within(side).getByRole("button", { name: "Add Customers" })).toBeTruthy();
  });
});

// At 375 px the saved-query list (200 px) sat beside the builder in a plain flex
// row App.tsx drew, leaving the builder 175 px. The row is a .bifrost-split, so
// below 640 px the list goes above the builder (narrow-builder-panes.spec.ts
// measures it in a 375 px window; jsdom has no layout).
describe("query builder workspace in a 375 px window", () => {
  it("puts the saved-query list and the builder in the shared split, list as the side", async () => {
    bridge.getBuilderSchema.mockResolvedValue(schema());
    render(<QueryBuilderWorkspace activeId={null} reloadToken={0} onOpenSaved={() => {}} />);
    await screen.findByRole("button", { name: "Add Customers" });
    const side = screen.getByRole("navigation", { name: "Saved queries" }).parentElement!;
    const main = document.querySelector<HTMLElement>(".qbe")!;
    expect(splitProblems(side.parentElement!, side, main)).toEqual([]);
  });

  it("keeps the builder the main column while its schema loads", () => {
    bridge.getBuilderSchema.mockReturnValue(new Promise(() => {}));
    render(<QueryBuilderWorkspace activeId={null} reloadToken={0} onOpenSaved={() => {}} />);
    const side = screen.getByRole("navigation", { name: "Saved queries" }).parentElement!;
    const main = screen.getByText("Loading schema…");
    expect(splitProblems(side.parentElement!, side, main)).toEqual([]);
  });
});

// UI-039: the builder named its controls with database tokens and let the
// canvas collapse under the grid.
describe("query builder labels and canvas", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    bridge.isBuilderBridgeAvailable.mockReturnValue(true);
  });
  afterEach(cleanup);

  it("names the palette's Add buttons by table name, adding the schema only when two schemas share it", async () => {
    bridge.getBuilderSchema.mockResolvedValue({
      ...schema(),
      tables: [...schema().tables, { schema: "sales", name: "orders", qualified: "sales.orders", graphQlName: "sales_orders" }],
    });
    render(<QueryBuilderPane />);
    expect(await screen.findByRole("button", { name: "Add Customers" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Add Orders (dbo)" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Add Orders (sales)" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: /^Add dbo\./ })).toBeNull();
  });

  it("shows criteria operators as words, keeping the filter token as the value", async () => {
    await openPane(savedQuery());
    const picker = screen.getAllByRole("combobox").find((el) => /operator/.test(el.getAttribute("aria-label") ?? "")) as HTMLSelectElement;
    const options = [...picker.options];
    expect(options.map((o) => o.value)).toContain("_eq");
    expect(options.find((o) => o.value === "_eq")?.textContent).toBe("= equals");
    expect(options.find((o) => o.value === "_neq")?.textContent).toBe("≠ not equal");
    expect(options.some((o) => /^_/.test(o.textContent ?? ""))).toBe(false);
  });

  it("keeps the canvas from shrinking under the joins and criteria grid, and draws a readable PK badge", async () => {
    await openPane(savedQuery());
    const canvas = document.querySelector<HTMLElement>(".qbe-canvas")!;
    expect(canvas.style.flexShrink).toBe("0");
    const badge = [...canvas.querySelectorAll<HTMLElement>("span")].find((el) => el.textContent === "PK")!;
    expect(parseFloat(badge.style.fontSize)).toBeGreaterThanOrEqual(11);
    expect(badge.style.color).toBe("var(--status-warning-text)");
  });
});

// R1-23: after the design changed (a table added, a criterion typed), the SQL
// preview and result grid still showed the previous run, with only the unsaved
// dot to say anything had changed.
describe("run output", () => {
  afterEach(cleanup);

  it("marks the shown SQL and rows stale once the design changes, until it runs again", async () => {
    await openPane(savedQuery());
    bridge.buildAndExec.mockResolvedValue({ sql: "SELECT name, total FROM run1", columns: [{ name: "name", type: "varchar" }], rows: [["Ada"]], rowsAffected: 0, truncated: false });
    const output = () => screen.getByTestId("builder-output");

    fireEvent.click(button(/^Run/));
    await screen.findByText("SELECT name, total FROM run1");
    expect(output().hasAttribute("data-stale")).toBe(false);
    expect(screen.queryByText(/design changed since this ran/)).toBeNull();

    fireEvent.change(screen.getByLabelText("total operator 0"), { target: { value: "_gt" } });
    fireEvent.change(screen.getByLabelText("total value 0"), { target: { value: "5" } });
    expect(await screen.findByText(/design changed since this ran/)).toBeTruthy();
    expect(output().getAttribute("data-stale")).toBe("true");

    fireEvent.click(button(/^Run/));
    await waitFor(() => expect(screen.queryByText(/design changed since this ran/)).toBeNull());
    expect(output().hasAttribute("data-stale")).toBe(false);
    expect(bridge.buildAndExec).toHaveBeenCalledTimes(2);
  });
});

// R2-07: after a saved query was edited, the footer still read "Saved "Orders
// with customers"." beside the unsaved dot, and the join line read
// "dbo.orders.(customer_id) = dbo.customers.(id)".
describe("saved status and join line", () => {
  it("drops the Saved status once the design is edited", async () => {
    await openPane(savedQuery());
    fireEvent.change(screen.getByLabelText("total operator 0"), { target: { value: "_gt" } });
    fireEvent.change(screen.getByLabelText("total value 0"), { target: { value: "5" } });
    fireEvent.click(button(/^Save$/));
    expect(await screen.findByText('Saved "Orders by customer".')).toBeTruthy();
    expect(screen.queryByRole("img", { name: "Unsaved changes" })).toBeNull();

    fireEvent.change(screen.getByLabelText("total value 0"), { target: { value: "6" } });
    expect(await screen.findByRole("img", { name: "Unsaved changes" })).toBeTruthy();
    expect(screen.queryByText('Saved "Orders by customer".')).toBeNull();
  });

  it("names each side of a join by its table label and column", async () => {
    await openPane(savedQuery());
    expect(screen.getByText("Customers.id = Orders.customer_id")).toBeTruthy();
    expect(screen.queryByText(/dbo\.(orders|customers)\./)).toBeNull();
  });

  it("names the join paths to pick from the same way", async () => {
    const live = schema();
    live.columns.push({ table: "dbo.orders", name: "billed_to", graphQlName: "billed_to", type: "int", nullable: true, isPrimaryKey: false });
    live.relationships = [
      { leftTable: "dbo.orders", leftColumns: ["customer_id"], rightTable: "dbo.customers", rightColumns: ["id"] },
      { leftTable: "dbo.orders", leftColumns: ["billed_to"], rightTable: "dbo.customers", rightColumns: ["id"] },
    ];
    bridge.getBuilderSchema.mockResolvedValue(live);
    render(<QueryBuilderPane />);
    fireEvent.click(await screen.findByRole("button", { name: "Add Customers" }));
    fireEvent.click(await screen.findByRole("button", { name: "Add Orders" }));

    const choices = await screen.findByText("Multiple join paths — pick one:");
    const alert = choices.closest("[role=alert]") as HTMLElement;
    expect(within(alert).getByRole("button", { name: "Orders.customer_id = Customers.id" })).toBeTruthy();
    expect(within(alert).getByRole("button", { name: "Orders.billed_to = Customers.id" })).toBeTruthy();
  });
});

/**
 * A-08 (regresses H-53): a schema reload from another pane left the builder on the
 * tables it read when first opened. It reads them again on `bifrost:schema-reloaded`,
 * in place: the open design stays, and its drift verdict follows the new schema.
 */
describe("after a schema reload", () => {
  it("reads the tables again, keeps the open design, and lists a table made since", async () => {
    const { SCHEMA_RELOADED_EVENT } = await import("../lib/schema-reload");
    await openPane(savedQuery(), withoutOrdersTotal());
    expect((await screen.findByRole("alert")).textContent).toContain("dbo.orders.total");
    fireEvent.change(screen.getByPlaceholderText("Search tables"), { target: { value: "qa_" } });
    expect(screen.getByRole("status").textContent).toContain("No table matches");

    // The column comes back, and a table is made, in the SQL pane; then a reload.
    const live = schema();
    live.tables.push({ schema: "dbo", name: "qa_second", qualified: "dbo.qa_second", graphQlName: "qa_second" });
    live.columns.push({ table: "dbo.qa_second", name: "id", graphQlName: "id", type: "int", nullable: false, isPrimaryKey: true });
    bridge.getBuilderSchema.mockResolvedValue(live);
    fireEvent(window, new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 3 } }));

    await waitFor(() => expect(screen.queryByRole("alert")).toBeNull());
    expect(bridge.getBuilderSchema).toHaveBeenCalledTimes(2);
    expect(screen.getByText("Orders by customer")).toBeTruthy();
    expect(button(/^run$/i).disabled).toBe(false);
    expect(screen.queryByText(/No table matches/)).toBeNull();
    expect(within(screen.getByRole("list", { name: "Tables" })).getAllByRole("listitem").map((item) => item.textContent)).toEqual([expect.stringMatching(/qa.?second/i)]);
  });
});
