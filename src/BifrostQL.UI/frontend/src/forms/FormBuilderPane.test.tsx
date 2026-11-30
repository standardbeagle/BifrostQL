// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import type { BuilderSchema } from "../lib/builder-bridge";
import { loadFormFieldMetadata } from "./form-field-metadata";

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

afterEach(() => { cleanup(); runnerProps.length = 0; });

describe("FormBuilderPane run form", () => {
  it("hands the app-metadata overlay's field hints to the runner", async () => {
    const hints = { notes: { widget: "textarea", visible: true, readOnly: true } };
    const loadFieldMetadata = vi.fn(async () => hints);
    render(<FormBuilderPane fetcher={{ query: vi.fn() } as never} loadFieldMetadata={loadFieldMetadata} />);
    fireEvent.change(await screen.findByRole("combobox"), { target: { value: "dbo.orders" } });
    fireEvent.click(screen.getByRole("button", { name: "Run form" }));
    await screen.findByTestId("runner");
    expect(loadFieldMetadata).toHaveBeenCalledWith("dbo.orders");
    expect(runnerProps[runnerProps.length - 1]?.fieldMetadata).toEqual(hints);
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
