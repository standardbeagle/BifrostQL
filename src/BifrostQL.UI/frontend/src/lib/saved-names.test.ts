import { describe, expect, it, vi } from "vitest";
import { chooseSaveSlot, findNameClash, sameSavedName } from "./saved-names";

// R1-24: every pane minted a fresh id on a new save, so a name could be saved
// any number of times. chooseSaveSlot is the one place a save picks its target.
const objects = [
  { id: "a", name: "Price by product", version: 2 },
  { id: "b", name: "Orders", version: 5 },
];

describe("saved names", () => {
  it("compares names trimmed and case-insensitively", () => {
    expect(sameSavedName(" Price by Product ", "price by product")).toBe(true);
    expect(sameSavedName("Orders", "Orders 2")).toBe(false);
    expect(findNameClash(objects, "orders", "b")).toBeNull();
    expect(findNameClash(objects, "orders", "a")?.id).toBe("b");
  });

  it("saves a new object under a fresh id when the name is free", async () => {
    const confirm = vi.fn();
    expect(await chooseSaveSlot({ objects, name: "New", active: null, noun: "chart", confirm, newId: () => "fresh" })).toEqual({ slot: { id: "fresh", version: 0 } });
    expect(confirm).not.toHaveBeenCalled();
  });

  it("keeps the open object's slot when it keeps its own name", async () => {
    expect(await chooseSaveSlot({ objects, name: "orders", active: { id: "b", version: 5 }, noun: "chart", confirm: vi.fn() })).toEqual({ slot: { id: "b", version: 5 } });
  });

  it("asks before a new object takes a saved name, and writes over that object", async () => {
    const yes = vi.fn(async (_options: unknown) => true);
    expect(await chooseSaveSlot({ objects, name: "Price by product", active: null, noun: "chart", confirm: yes })).toEqual({ slot: { id: "a", version: 2 } });
    expect(yes.mock.calls[0][0]).toMatchObject({ title: 'Replace "Price by product"?', confirmLabel: "Replace" });
    const no = vi.fn(async (_options: unknown) => false);
    expect(await chooseSaveSlot({ objects, name: "Price by product", active: null, noun: "chart", confirm: no })).toEqual({ cancelled: true });
  });

  it("refuses to rename an open object onto another's name", async () => {
    const confirm = vi.fn();
    expect(await chooseSaveSlot({ objects, name: "Orders", active: { id: "a", version: 2 }, noun: "chart", confirm }))
      .toEqual({ refused: 'Another chart is already named "Orders". Choose a different name.' });
    expect(confirm).not.toHaveBeenCalled();
  });
});
