/**
 * Unit tests for the raw-SQL bridge wrapper.
 *
 * Like native-bridge.test.ts, these install a fake `window.external` and
 * capture the single receiveMessage dispatch so each test can simulate the
 * host's `exec-sql-script` reply synchronously. The bridge modules are singletons,
 * so each test re-imports via `vi.resetModules()` for clean isolation.
 */

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

interface FakeExternal {
  sendMessage: ReturnType<typeof vi.fn>;
  receiveMessage: ReturnType<typeof vi.fn>;
  dispatch: ((json: string) => void) | null;
}

function installFakeExternal(): FakeExternal {
  const fake: FakeExternal = {
    sendMessage: vi.fn(),
    receiveMessage: vi.fn(),
    dispatch: null,
  };
  fake.receiveMessage.mockImplementation((cb: (json: string) => void) => {
    fake.dispatch = cb;
  });
  (globalThis as unknown as { window: { external: FakeExternal } }).window = {
    external: fake,
  };
  return fake;
}

function clearExternal(): void {
  delete (globalThis as unknown as { window?: unknown }).window;
}

function lastSent(fake: FakeExternal): { id: string; kind: string; payload: unknown } {
  const calls = fake.sendMessage.mock.calls;
  expect(calls.length).toBeGreaterThan(0);
  return JSON.parse(calls[calls.length - 1][0] as string);
}

async function loadSqlBridge(): Promise<typeof import("./sql-bridge")> {
  vi.resetModules();
  return import("./sql-bridge");
}

describe("sql-bridge", () => {
  beforeEach(() => {
    clearExternal();
  });
  afterEach(() => {
    clearExternal();
    vi.restoreAllMocks();
  });

  it("isSqlBridgeAvailable is false without a Photino external", async () => {
    const { isSqlBridgeAvailable } = await loadSqlBridge();
    expect(isSqlBridgeAvailable()).toBe(false);
  });

  it("isSqlBridgeAvailable is true with a Photino external", async () => {
    installFakeExternal();
    const { isSqlBridgeAvailable } = await loadSqlBridge();
    expect(isSqlBridgeAvailable()).toBe(true);
  });

  it("execSqlScript sends one exec-sql-script envelope and resolves the result", async () => {
    const fake = installFakeExternal();
    const { execSqlScript } = await loadSqlBridge();

    const promise = execSqlScript(["BEGIN", "SELECT 1"], { maxRows: 50, timeout: 5 });

    const sent = lastSent(fake);
    expect(sent.kind).toBe("exec-sql-script");
    expect(sent.payload).toEqual({ statements: ["BEGIN", "SELECT 1"], maxRows: 50, timeout: 5 });

    const result = {
      outcomes: [{ result: { columns: [{ name: "id", type: "int" }], rows: [[1]], rowsAffected: 0, truncated: false }, elapsedMs: 2 }],
      transaction: "rolledBack",
    };
    fake.dispatch!(JSON.stringify({ id: sent.id, kind: "result", payload: result }));

    await expect(promise).resolves.toEqual(result);
  });

  it("execSqlScript waits 60 seconds per statement", async () => {
    installFakeExternal();
    const { execSqlScript } = await loadSqlBridge();
    vi.useFakeTimers();
    try {
      const settled = vi.fn();
      execSqlScript(["SELECT 1", "SELECT 2"]).catch(settled);
      await vi.advanceTimersByTimeAsync(119_000);
      expect(settled).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(2_000);
      expect(settled).toHaveBeenCalledWith(expect.objectContaining({ kind: "timeout" }));
    } finally {
      vi.useRealTimers();
    }
  });

  it("execSqlScript rejects with a BridgeError on host error", async () => {
    const fake = installFakeExternal();
    const { execSqlScript } = await loadSqlBridge();
    const { BridgeError } = await import("./native-bridge");

    const promise = execSqlScript(["SELECT 1"]);
    const sent = lastSent(fake);
    fake.dispatch!(
      JSON.stringify({ id: sent.id, kind: "error", payload: { message: "no active connection" } })
    );

    await expect(promise).rejects.toBeInstanceOf(BridgeError);
    await expect(promise).rejects.toThrow("no active connection");
  });

  it("execSqlScript rejects when the bridge is unavailable", async () => {
    const { execSqlScript } = await loadSqlBridge();
    await expect(execSqlScript(["SELECT 1"])).rejects.toThrow(/not available/i);
  });
});
