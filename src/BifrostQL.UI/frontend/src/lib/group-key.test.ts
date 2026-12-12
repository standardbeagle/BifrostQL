import { describe, expect, it } from "vitest";
import { groupKeyFilter, groupKeyId, groupKeyLabel, groupKeyOf, groupKeySpoken } from "./group-key";

// The Keys fixture's label column (A-09/A-10/A-11): SQL NULL, the empty
// string, and texts that read like markers, plus an ordinary value.
const values = [null, "", "NULL", "(blank)", "(null)", "(empty)", "  ", "Colon"];

describe("group keys", () => {
  it("names NULL, the empty string and every marker-like text apart", () => {
    const labels = values.map((value) => groupKeyLabel(value));
    expect(labels).toEqual(["(null)", "(empty)", "'NULL'", "'(blank)'", "'(null)'", "'(empty)'", "'  '", "Colon"]);
    expect(new Set(labels).size).toBe(values.length);
  });

  it("says NULL and the empty string in words in an accessible name", () => {
    expect(values.map((value) => groupKeySpoken(value))).toEqual([
      "no value (NULL)", "empty string", "the text 'NULL'", "the text '(blank)'", "the text '(null)'", "the text '(empty)'", "the text '  '", "Colon",
    ]);
  });

  it("identifies NULL apart from the text of its label and from the empty string", () => {
    const ids = values.map(groupKeyId);
    expect(new Set(ids).size).toBe(values.length);
    expect(groupKeyId(undefined)).toBe(groupKeyId(null));
    expect(groupKeyId(7)).toBe(groupKeyId("7"));
  });

  it("drills NULL to _null and the empty string or a marker text to _eq that text", () => {
    expect(groupKeyFilter("label", groupKeyOf(null))).toEqual({ column: "label", operator: "_null", value: true });
    expect(groupKeyFilter("label", groupKeyOf(""))).toEqual({ column: "label", operator: "_eq", value: "" });
    expect(groupKeyFilter("label", groupKeyOf("(null)"))).toEqual({ column: "label", operator: "_eq", value: "(null)" });
  });

  it("formats any other value through the caller's formatter", () => {
    expect(groupKeyLabel(1234.5, () => "1,234.5")).toBe("1,234.5");
    expect(groupKeyLabel(null, () => "x")).toBe("(null)");
  });
});
