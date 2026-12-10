import { base64ToBytes } from "@standardbeagle/edit-db";
import { afterEach, describe, expect, it, vi } from "vitest";
import { isInspectableBinary } from "./BinaryCellDialog.helpers";

afterEach(() => vi.restoreAllMocks());

describe("isInspectableBinary", () => {
  // The SQL console grid asks this of every visible binary cell on every render and scroll.
  // It used to decode the whole value to answer: a 32 MiB cell meant 32 MiB decoded per render.
  it("answers for a large cell without decoding it", () => {
    const big = "QUJD".repeat(4 * 1024 * 1024); // 16 MiB of base64, 12 MiB of bytes
    const atob = vi.spyOn(globalThis, "atob");
    expect(isInspectableBinary(true, big)).toBe(true);
    expect(atob).not.toHaveBeenCalled();
  });

  // Every shape agrees with what base64ToBytes (the viewer's decode) accepts.
  it.each([
    ["QUJD", true],
    ["QUI=", true],
    ["QUI", true],
    ["QQ==", true],
    ["Q", false],
    ["QUJDR", false],
    ["-_-_", true],
    ["QU JD\n", true],
    ["", true],
    ["not base64!", false],
    ["QU=D", false],
  ])("%j inspectable: %s", (value, expected) => {
    expect(isInspectableBinary(true, value)).toBe(expected);
    let decodes = true;
    try { base64ToBytes(value); } catch { decodes = false; }
    expect(decodes).toBe(expected);
  });

  it("refuses non-binary columns and non-strings", () => {
    expect(isInspectableBinary(false, "QUJD")).toBe(false);
    expect(isInspectableBinary(true, 12)).toBe(false);
    expect(isInspectableBinary(true, null)).toBe(false);
  });
});
