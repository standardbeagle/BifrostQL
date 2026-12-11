import { describe, expect, it } from "vitest";
import { editorPathFrom } from "./editor-path";

// H-35: opened at `/?x=1`, the Data pane was blank until a table was picked.
describe("editorPathFrom", () => {
  it("opens the editor's root route when the window opens at the root with a query", () => {
    // edit-db matches its `/` route only against "/", never "/?x=1".
    const path = editorPathFrom("/", "?x=1");
    expect(path).toBe("/");
  });

  it("opens the root for an empty path", () => {
    expect(editorPathFrom("", "")).toBe("/");
  });

  it("keeps a table route's query, which is the grid's own state", () => {
    expect(editorPathFrom("/orders", "?sort=id_desc")).toBe("/orders?sort=id_desc");
  });
});
