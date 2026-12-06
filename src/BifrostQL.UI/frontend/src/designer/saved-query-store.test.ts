import { afterEach, describe, expect, it, vi } from "vitest";
import { newQueryId } from "./saved-query-store";

const UUID_V4 = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

describe("newQueryId", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("is a v4 UUID", () => {
    expect(newQueryId()).toMatch(UUID_V4);
  });

  // Saved-object ids are react's randomUuid. On a plain-HTTP LAN origin
  // (bifrostui --expose: not a secure context) crypto.randomUUID is absent;
  // the old fallback minted `query-<Date.now()>`, which two saves in one
  // millisecond share, so the second overwrote the first.
  it("stays a distinct v4 UUID without crypto.randomUUID", () => {
    vi.stubGlobal("crypto", undefined);
    vi.spyOn(Date, "now").mockReturnValue(1_700_000_000_000);
    const first = newQueryId();
    const second = newQueryId();
    expect(first).toMatch(UUID_V4);
    expect(second).toMatch(UUID_V4);
    expect(second).not.toBe(first);
  });
});
