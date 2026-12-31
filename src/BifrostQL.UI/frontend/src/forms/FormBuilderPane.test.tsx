// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { BuilderSchema } from "../lib/builder-bridge";
import { loadFormFieldMetadata } from "./form-field-metadata";
import type { SavedObject } from "@standardbeagle/edit-db";
import { act } from "react";
import { createUnsavedWorkStore, UnsavedWorkProvider } from "../lib/unsaved-work";

const runnerProps = vi.hoisted(() => [] as Array<Record<string, unknown>>);

vi.mock("../lib/builder-bridge", () => ({
  isBuilderBridgeAvailable: () => true,
  getBuilderSchema: vi.fn(async (): Promise<BuilderSchema> => ({
    tables: [{ schema: "dbo", name: "orders", qualified: "dbo.orders", graphQlName: "orders" }],
    columns: [
      { table: "dbo.orders", name: "id", graphQlName: "id", type: "int", nullable: false, isPrimaryKey: true },
      { table: "dbo.orders", name: "notes", graphQlName: "notes", type: "varchar", nullable: true, isPrimaryKey: false },
    ],
    relationships: [],
  })),
}));
vi.mock("@standardbeagle/edit-db", async (importOriginal) => ({
  ...(await importOriginal<Record<string, unknown>>()),
  FormRunnerHost: (props: Record<string, unknown>) => { runnerProps.push(props); return <div data-testid="runner" />; },
}));

const { FormBuilderPane } = await import("./FormBuilderPane");
const { splitProblems } = await import("../split-layout.testkit");

afterEach(() => { cleanup(); runnerProps.length = 0; window.localStorage.clear(); });

/** An in-memory saved-object store, as the server's /_saved-objects keeps them. */
function memoryStore(initial: SavedObject[] = []) {
  const objects = new Map(initial.map((o) => [`${o.type}:${o.id}`, o]));
  return {
    objects,
    list: vi.fn(async (type?: string) => [...objects.values()].filter((o) => !type || o.type === type)),
    get: vi.fn(async (type: string, id: string) => objects.get(`${type}:${id}`) ?? null),
    put: vi.fn(async (object: SavedObject) => { const saved = { ...object, version: object.version + 1 }; objects.set(`${object.type}:${object.id}`, saved); return saved; }),
    remove: vi.fn(async (type: string, id: string) => { objects.delete(`${type}:${id}`); }),
  };
}

describe("FormBuilderPane status line", () => {
  it("drops \"Saved\" once the form is changed", async () => {
    render(<FormBuilderPane store={memoryStore()} />);
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await screen.findByText('Saved "Orders"');
    fireEvent.click(screen.getByRole("button", { name: "Move notes up" }));
    expect(screen.queryByText('Saved "Orders"')).toBeNull();
  });
});

describe("FormBuilderPane run form", () => {
  it("hands the app-metadata overlay's field hints to the runner", async () => {
    const hints = { notes: { widget: "textarea", visible: true, readOnly: true } };
    const loadFieldMetadata = vi.fn(async () => hints);
    render(<FormBuilderPane fetcher={{ query: vi.fn() } as never} loadFieldMetadata={loadFieldMetadata} store={memoryStore()} />);
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    fireEvent.click(screen.getByRole("button", { name: "Run form" }));
    await screen.findByTestId("runner");
    expect(loadFieldMetadata).toHaveBeenCalledWith("dbo.orders");
    expect(runnerProps[runnerProps.length - 1]?.fieldMetadata).toEqual(hints);
  });
});

// UI-041: the builder stayed in the accessibility tree and tab order behind
// the runner overlay; its "Related records" heading skipped a level; the
// field order buttons were named only by their arrow glyphs.
describe("FormBuilderPane accessibility", () => {
  it("makes the builder inert while the runner covers it, and live again on close", async () => {
    render(<FormBuilderPane fetcher={{ query: vi.fn() } as never} loadFieldMetadata={vi.fn(async () => undefined)} store={memoryStore()} />);
    const table = await screen.findByRole("combobox");
    fireEvent.change(table, { target: { value: "dbo.orders" } });
    fireEvent.click(screen.getByRole("button", { name: "Run form" }));
    await screen.findByTestId("runner");
    const layer = table.closest("[inert]");
    expect(layer).not.toBeNull();
    expect(layer?.getAttribute("aria-hidden")).toBe("true");
    expect(layer?.contains(screen.getByTestId("runner"))).toBe(false);

    (runnerProps[runnerProps.length - 1]?.onClose as () => void)();
    await waitFor(() => expect(screen.queryByTestId("runner")).toBeNull());
    expect(table.closest("[inert]")).toBeNull();
  });

  it("names the field order buttons by column", async () => {
    render(<FormBuilderPane fetcher={{ query: vi.fn() } as never} store={memoryStore()} />);
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    expect(screen.getByRole("button", { name: "Move notes up" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Move notes down" })).toBeTruthy();
  });

  it("puts Related records at heading level 2", async () => {
    const bridge = await import("../lib/builder-bridge");
    vi.mocked(bridge.getBuilderSchema).mockResolvedValueOnce({
      tables: [
        { schema: "dbo", name: "orders", qualified: "dbo.orders", graphQlName: "orders" },
        { schema: "dbo", name: "lines", qualified: "dbo.lines", graphQlName: "lines" },
      ],
      columns: [
        { table: "dbo.orders", name: "id", graphQlName: "id", type: "int", nullable: false, isPrimaryKey: true },
        { table: "dbo.lines", name: "id", graphQlName: "id", type: "int", nullable: false, isPrimaryKey: true },
        { table: "dbo.lines", name: "order_id", graphQlName: "order_id", type: "int", nullable: false, isPrimaryKey: false },
      ],
      relationships: [{ leftTable: "dbo.lines", leftColumns: ["order_id"], rightTable: "dbo.orders", rightColumns: ["id"] }],
    });
    render(<FormBuilderPane fetcher={{ query: vi.fn() } as never} store={memoryStore()} />);
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    expect((await screen.findByRole("heading", { name: "Related records" })).tagName).toBe("H2");
  });
});

// e87bc1ad's sibling: bifrostui --vault moves saved objects to the vault
// folder, but forms were written to this WebView's localStorage, outside it
// and invisible to the form runner's saved-object list.
// A-05: at 375 px the field editor kept its 560 px basis beside the preview,
// and the order arrows sat past the pane's clip. The editor and preview are a
// .bifrost-split, which stacks in a narrow window.
describe("FormBuilderPane in a narrow window", () => {
  it("puts the field editor and preview in the shared split, the editor's width only in its variable", async () => {
    render(<FormBuilderPane store={memoryStore()} />);
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    const side = screen.getByRole("button", { name: "Move notes up" }).closest<HTMLElement>(".bifrost-split__side")!;
    expect(side).not.toBeNull();
    const row = side.parentElement!;
    const main = row.querySelector<HTMLElement>(":scope > .bifrost-split__main")!;
    expect(splitProblems(row, side, main)).toEqual([]);
    expect(side.style.getPropertyValue("--bifrost-split-size")).toBe("560px");
    expect(main.querySelector("h2")?.textContent).toBe("Orders");
  });
});

describe("FormBuilderPane saved forms", () => {
  it("saves a form to the saved-object store, not localStorage", async () => {
    const store = memoryStore();
    render(<FormBuilderPane store={store} />);
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));

    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0]).toMatchObject({ type: "form", name: "Orders", definition: { table: "dbo.orders" } });
    expect(window.localStorage.getItem("bifrostql_saved_forms")).toBeNull();
  });

  it("lists the forms the store holds", async () => {
    const definition = { table: "dbo.orders", title: "Order entry", columns: 1, fields: [{ column: "id", label: "Id", control: "number", readOnly: true, required: false, include: true }] };
    const store = memoryStore([{ id: "f1", type: "form", name: "Order entry", definition, version: 3 }]);
    render(<FormBuilderPane store={store} />);
    expect(await screen.findByRole("option", { name: "Order entry" })).toBeTruthy();
  });
});

// UI-051: Disconnect asks before it drops a form design that is not saved.
describe("FormBuilderPane unsaved work", () => {
  it("reports an unsaved design, clears on Save, and reports again on an edit", async () => {
    const { createUnsavedWorkStore, UnsavedWorkProvider } = await import("../lib/unsaved-work");
    const unsaved = createUnsavedWorkStore();
    const store = memoryStore();
    render(<UnsavedWorkProvider store={unsaved}><FormBuilderPane store={store} /></UnsavedWorkProvider>);
    const picker = await screen.findByRole("combobox");
    expect(unsaved.pending()).toEqual([]);

    fireEvent.change(picker, { target: { value: "dbo.orders" } });
    await waitFor(() => expect(unsaved.pending()).toEqual(["form builder design"]));

    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(unsaved.pending()).toEqual([]));

    fireEvent.click(screen.getByRole("button", { name: "Move notes up" }));
    await waitFor(() => expect(unsaved.pending()).toEqual(["form builder design"]));
  });
});

describe("loadFormFieldMetadata", () => {
  const respond = (status: number, body: unknown) => vi.fn(async () => ({ ok: status < 400, status, json: async () => body }) as Response);

  it("reads the bound table's field hints from /_app-metadata", async () => {
    const fetchImpl = respond(200, { entities: { "dbo.orders": { fields: { notes: { widget: "textarea", visible: false, readOnly: true, group: "x" } } } } });
    await expect(loadFormFieldMetadata("dbo.orders", fetchImpl)).resolves.toEqual({ notes: { widget: "textarea", visible: false, readOnly: true } });
    expect(fetchImpl).toHaveBeenCalledWith("/_app-metadata", expect.anything());
  });

  it("is undefined when the host serves no overlay or has no entry for the table", async () => {
    await expect(loadFormFieldMetadata("dbo.orders", respond(404, null))).resolves.toBeUndefined();
    await expect(loadFormFieldMetadata("dbo.orders", respond(200, { entities: { "dbo.other": { fields: {} } } }))).resolves.toBeUndefined();
    await expect(loadFormFieldMetadata("dbo.orders", vi.fn(async () => { throw new Error("offline"); }))).resolves.toBeUndefined();
  });
});

describe("FormBuilderPane unsaved form entry", () => {
  async function runForm() {
    const unsaved = createUnsavedWorkStore();
    const store = memoryStore();
    const loadFieldMetadata = vi.fn(async () => undefined);
    const fetcher = { query: vi.fn() } as never;
    const pane = (current: typeof fetcher | undefined) => (
      <UnsavedWorkProvider store={unsaved}>
        <FormBuilderPane fetcher={current} loadFieldMetadata={loadFieldMetadata} store={store} />
      </UnsavedWorkProvider>
    );
    const view = render(pane(fetcher));
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    fireEvent.click(screen.getByRole("button", { name: "Run form" }));
    await screen.findByTestId("runner");
    const report = (dirty: boolean) => act(() => { (runnerProps[runnerProps.length - 1]?.onUnsavedChange as (d: boolean) => void)(dirty); });
    return { unsaved, report, withFetcher: (current: typeof fetcher | undefined) => view.rerender(pane(current)) };
  }

  it("reports the running form's unsaved values to the shell", async () => {
    const { unsaved, report } = await runForm();
    report(true);
    expect(unsaved.pending()).toContain("record form entry");
    report(false);
    expect(unsaved.pending()).not.toContain("record form entry");
  });

  // A transport or profile switch leaves the pane without a fetcher for a
  // render, which unmounted the runner and its typed values.
  it("keeps a form with unsaved values running while the fetcher is replaced", async () => {
    const { report, withFetcher } = await runForm();
    report(true);
    withFetcher(undefined);
    expect(screen.queryByTestId("runner")).not.toBeNull();
    report(false);
    expect(screen.queryByTestId("runner")).toBeNull();
  });
});
