import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { loadForms, type SavedForm } from "./forms-storage";
import type { FormDefinition } from "./form-state";

// In-memory localStorage shim — same approach as connection/session.test.ts
// (Vitest runs in the node env, so no DOM Storage is present).
function memStorage(): Storage {
  const m = new Map<string, string>();
  return {
    getItem: (k) => (m.has(k) ? m.get(k)! : null),
    setItem: (k, v) => void m.set(k, String(v)),
    removeItem: (k) => void m.delete(k),
    clear: () => m.clear(),
    key: (i) => [...m.keys()][i] ?? null,
    get length() { return m.size; },
  } as Storage;
}

const g = globalThis as unknown as { localStorage?: Storage };
beforeEach(() => { g.localStorage = memStorage(); });
afterEach(() => { delete g.localStorage; });

const def: FormDefinition = {
  table: "dbo.users",
  title: "Users",
  columns: 1,
  fields: [{ column: "id", label: "Id", control: "number", readOnly: true, required: false, include: true }],
};

/** What an older build wrote: the stored list, as the migration reads it. */
function seed(entries: Array<{ id: string; name: string; definition: FormDefinition }>, updatedAt = "t"): SavedForm[] {
  const list = entries.map((e) => ({ ...e, updatedAt }));
  localStorage.setItem("bifrostql_saved_forms", JSON.stringify(list));
  return list;
}

describe("forms-storage", () => {
  it("returns an empty list when nothing is stored", () => {
    expect(loadForms()).toEqual([]);
  });

  it("round-trips a stored form", () => {
    const after = seed([{ id: "f1", name: "Customers", definition: def }], "2026-01-01T00:00:00Z");
    expect(loadForms()).toEqual(after);
  });

  it("drops malformed entries on load", () => {
    localStorage.setItem(
      "bifrostql_saved_forms",
      JSON.stringify([{ id: "ok", name: "Ok", updatedAt: "t", definition: def }, { junk: true }, 42]),
    );
    const loaded = loadForms();
    expect(loaded).toHaveLength(1);
    expect((loaded[0] as SavedForm).id).toBe("ok");
  });

  it("drops entries with malformed definitions", () => {
    localStorage.setItem(
      "bifrostql_saved_forms",
      JSON.stringify([
        { id: "ok", name: "Ok", updatedAt: "t", definition: def },
        { id: "no-fields", name: "Bad", updatedAt: "t", definition: { table: "dbo.users", title: "Bad" } },
        { id: "no-table", name: "Bad", updatedAt: "t", definition: { title: "Bad", columns: 1, fields: [] } },
      ]),
    );

    expect(loadForms().map((f) => f.id)).toEqual(["ok"]);
  });

  it("sanitizes loaded definitions and fields", () => {
    localStorage.setItem(
      "bifrostql_saved_forms",
      JSON.stringify([
        {
          id: "form",
          name: "Form",
          updatedAt: "t",
          definition: {
            table: "dbo.users",
            title: "Users",
            columns: 99,
            fields: [
              {
                column: "id",
                label: 42,
                control: "script",
                readOnly: "yes",
                required: 1,
                include: "yes",
              },
              {
                column: "bio",
                label: "Bio",
                control: "textarea",
                readOnly: true,
                required: true,
                include: false,
              },
              { label: "Missing column", control: "text" },
            ],
          },
        },
      ]),
    );

    expect(loadForms()).toEqual([
      {
        id: "form",
        name: "Form",
        updatedAt: "t",
        definition: {
          table: "dbo.users",
          title: "Users",
          columns: 4,
          fields: [
            {
              column: "id",
              label: "id",
              control: "text",
              readOnly: false,
              required: false,
              include: true,
            },
            {
              column: "bio",
              label: "Bio",
              control: "textarea",
              readOnly: true,
              required: true,
              include: false,
            },
          ],
        },
      },
    ]);
  });

  // Subforms were dropped by the load-side sanitizer, so a saved form reopened
  // after a reload had lost its Related records section.
  it("round-trips subforms through save and reload", () => {
    const withSubforms: FormDefinition = {
      ...def,
      subforms: [
        {
          relationship: "dbo.orders:customer_id",
          childTable: "dbo.orders",
          parentColumns: ["id"],
          childColumns: ["customer_id"],
          label: "Orders",
          mode: "stacked",
        },
        {
          relationship: "dbo.order_lines:tenant_id,user_id",
          childTable: "dbo.order_lines",
          parentColumns: ["tenant_id", "id"],
          childColumns: ["tenant_id", "user_id"],
          label: "Order Lines",
          mode: "grid",
        },
      ],
    };
    const saved = seed([{ id: "f1", name: "Customers", definition: withSubforms }]);
    const loaded = loadForms();
    expect(loaded).toEqual(saved);
    expect(loaded[0].definition.subforms).toEqual(withSubforms.subforms);
  });

  it("drops malformed subforms and keeps the valid ones", () => {
    const good = {
      relationship: "dbo.orders:customer_id",
      childTable: "dbo.orders",
      parentColumns: ["id"],
      childColumns: ["customer_id"],
      label: "Orders",
      mode: "grid",
    };
    localStorage.setItem(
      "bifrostql_saved_forms",
      JSON.stringify([
        {
          id: "form",
          name: "Form",
          updatedAt: "t",
          definition: {
            ...def,
            subforms: [
              good,
              null,
              "junk",
              { ...good, relationship: 7 },
              { ...good, childTable: undefined },
              { ...good, parentColumns: [] },
              { ...good, childColumns: "customer_id" },
              { ...good, parentColumns: ["id", 3], childColumns: ["a", "b"] },
              { ...good, parentColumns: ["a", "b"], childColumns: ["a"] },
              { ...good, relationship: "x", label: 42, mode: "carousel" },
            ],
          },
        },
        { id: "not-array", name: "Form", updatedAt: "t", definition: { ...def, subforms: { 0: good } } },
      ]),
    );

    const [form, notArray] = loadForms();
    expect(form.definition.subforms).toEqual([
      good,
      { ...good, relationship: "x", label: "dbo.orders", mode: "grid" },
    ]);
    expect(notArray.definition.subforms).toBeUndefined();
    expect(notArray.definition.fields).toEqual(def.fields);
  });

  it("tolerates non-JSON garbage", () => {
    localStorage.setItem("bifrostql_saved_forms", "{not json");
    expect(loadForms()).toEqual([]);
  });
});
