// @vitest-environment jsdom
/**
 * H-53: with the chat tables made in the SQL pane, the Assistant's "Check again" kept answering
 * "no chat tables": it re-asked /api/health about the schema read at connect time.
 */
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const native = vi.hoisted(() => ({ send: vi.fn(), available: true }));
vi.mock("../lib/native-bridge", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../lib/native-bridge")>()),
  sendBridgeRequest: native.send,
  isAnyBridgeAvailable: () => native.available,
}));

import { AssistantPane } from "./AssistantPane";

let chat: string;
let healthCalls: number;
beforeEach(() => {
  chat = "no-tables";
  healthCalls = 0;
  native.available = true;
  vi.stubGlobal("fetch", vi.fn(async () => {
    healthCalls++;
    return new Response(JSON.stringify({ status: "ok", connected: true, database: "shop.db", chat }), { status: 200, headers: { "Content-Type": "application/json" } });
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.clearAllMocks(); });

const fetcher = { query: vi.fn(async () => ({ _dbSchema: [] })) };

describe("the Assistant's Check again", () => {
  it("reloads the schema before it checks, so chat tables made since the connect are found", async () => {
    // The server answers "ready" only once the schema has been read again.
    native.send.mockImplementation(async () => { chat = "ready"; return { tables: 4 }; });
    render(<AssistantPane fetcher={fetcher as never} serverProfile={null} profileLabel="Database (raw)" />);
    await screen.findByRole("heading", { name: "Database (raw) has no chat tables" });

    fireEvent.click(screen.getByRole("button", { name: "Check again" }));

    expect(await screen.findByRole("textbox", { name: "Ask the assistant" })).toBeTruthy();
    expect(native.send).toHaveBeenCalledWith("schema-reload", {}, expect.anything());
  });

  it("only rechecks where the schema cannot be reloaded (no desktop bridge)", async () => {
    native.available = false;
    render(<AssistantPane fetcher={fetcher as never} serverProfile={null} profileLabel="Database (raw)" />);
    await screen.findByRole("heading", { name: "Database (raw) has no chat tables" });
    const before = healthCalls;

    fireEvent.click(screen.getByRole("button", { name: "Check again" }));

    await waitFor(() => expect(healthCalls).toBe(before + 1));
    expect(native.send).not.toHaveBeenCalled();
  });

  it("says why a reload failed and still rechecks", async () => {
    native.send.mockRejectedValue(new Error("the database went away"));
    render(<AssistantPane fetcher={fetcher as never} serverProfile={null} profileLabel="Database (raw)" />);
    await screen.findByRole("heading", { name: "Database (raw) has no chat tables" });

    fireEvent.click(screen.getByRole("button", { name: "Check again" }));

    expect((await screen.findByRole("alert")).textContent).toContain("The schema could not be reloaded: the database went away");
  });
});
