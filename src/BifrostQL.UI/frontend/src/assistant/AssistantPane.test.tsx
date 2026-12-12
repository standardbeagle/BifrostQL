// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ChatClient, ChatStreamEvent, ChatView } from "@bifrostql/react/chat";
import { AssistantPane } from "./AssistantPane";
import { PROFILE_HEADER } from "./assistant-fetcher";

vi.mock("recharts", async () => {
  const React = await import("react");
  const Data = React.createContext<Array<Record<string, unknown>>>([]);
  const Box = ({ children }: { children?: React.ReactNode }) => <div>{children}</div>;
  const Chart = ({ children, data }: { children?: React.ReactNode; data?: Array<Record<string, unknown>> }) => <Data.Provider value={data ?? []}><div>{children}</div></Data.Provider>;
  const Bar = () => {
    const data = React.useContext(Data);
    return <div>{data.map((entry, index) => <span key={index}>bar {String(entry.category)}</span>)}</div>;
  };
  return { Area: Box, AreaChart: Chart, Bar, BarChart: Chart, CartesianGrid: Box, Legend: Box, Line: Box, LineChart: Chart, Pie: Box, PieChart: Chart, ResponsiveContainer: Box, Sankey: Box, Tooltip: Box, XAxis: Box, YAxis: Box, Cell: Box, ReferenceLine: Box, ComposedChart: Chart, LabelList: Box };
});

const chartView = JSON.parse(import.meta.glob<string>("../../../../../tests/Shared/chat-view-spec/chart.view.json", { eager: true, query: "?raw", import: "default" })["../../../../../tests/Shared/chat-view-spec/chart.view.json"]) as ChatView;

let health: Record<string, unknown>;
const healthUrls: string[] = [];
beforeEach(() => {
  health = { status: "ok", connected: true, database: "shop.db", chat: "ready" };
  healthUrls.length = 0;
  vi.stubGlobal("fetch", vi.fn(async (url: string) => {
    healthUrls.push(url);
    return new Response(JSON.stringify(health), { status: 200, headers: { "Content-Type": "application/json" } });
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function server() {
  return {
    query: vi.fn(async (query: string, _variables?: Record<string, unknown>, _options?: { headers?: Record<string, string> }) => {
      if (query.includes("PaneSchema")) return { _dbSchema: [] };
      if (query.includes("ChartServerFeatures")) return { dateGrain: { enumValues: [] } };
      if (query.includes("order_lineAggregate")) return { order_lineAggregate: [{ product_id: 7, _sum: { line_total: 4120.5 } }, { product_id: 3, _sum: { line_total: 2980.25 } }] };
      return {};
    }),
  };
}

/** A chat client that streams the given events for each message. */
function scripted(events: ChatStreamEvent[]): ChatClient & { sent: string[] } {
  const sent: string[] = [];
  return {
    sent,
    createConversation: vi.fn(async () => 41),
    streamMessage: async function* (_conversation: number, content: string) {
      sent.push(content);
      for (const event of events) { await Promise.resolve(); yield event; }
    },
    resolveConfirmation: vi.fn(async () => undefined),
  } as unknown as ChatClient & { sent: string[] };
}

describe("the Assistant pane", () => {
  it("without an api key says what to set, and offers no composer", async () => {
    health.chat = "no-key";
    render(<AssistantPane fetcher={server() as never} serverProfile={null} profileLabel="Database (raw)" />);
    expect(await screen.findByRole("heading", { name: "The assistant needs an API key" })).toBeTruthy();
    expect(screen.getByText(/ANTHROPIC_API_KEY=/)).toBeTruthy();
    expect(screen.queryByRole("textbox", { name: "Ask the assistant" })).toBeNull();
  });

  it("without chat tables names the profile and the metadata it needs, and asks the server for that profile", async () => {
    health.chat = "no-tables";
    const onOpenMetadata = vi.fn();
    render(<AssistantPane fetcher={server() as never} serverProfile="sales" profileLabel="Sales assistant" onOpenMetadata={onOpenMetadata} />);
    expect(await screen.findByRole("heading", { name: "Sales assistant has no chat tables" })).toBeTruthy();
    expect(screen.getByText("chat-conversations: enabled")).toBeTruthy();
    expect(screen.getByText("chat-connector: explore")).toBeTruthy();
    expect(healthUrls).toContain("/api/health?profile=sales");
    fireEvent.click(screen.getByRole("button", { name: "Open Metadata" }));
    expect(onOpenMetadata).toHaveBeenCalled();
  });

  it("without chat tables lists the prerequisites the server names as unresolved, ahead of the general checklist (A-25)", async () => {
    const missing = [
      "The profile 'hunt2' does not build: 'dbo.messages' [chat-created-at]: column 'created' does not exist.",
      "The profile 'hunt2' marks a chat table with a rule that matches nothing: Selector 'dbo.conversation' matches nothing: it names no table in the database (expected 'schema.table'). The rule would have no effect; check the spelling.",
    ];
    health = { ...health, chat: "no-tables", chatProblems: missing };
    render(<AssistantPane fetcher={server() as never} serverProfile="hunt2" profileLabel="hunt2" />);
    await screen.findByRole("heading", { name: "hunt2 has no chat tables" });
    const unresolved = screen.getByRole("list", { name: "Still unresolved:" });
    expect(within(unresolved).getAllByRole("listitem").map((item) => item.textContent)).toEqual(missing);
    // The general checklist is still reachable, folded under the specific problems.
    const checklist = screen.getByText("What a chat profile needs").closest("details")!;
    expect(checklist.open).toBe(false);
    expect(within(checklist).getByText("chat-conversations: enabled")).toBeTruthy();
  });

  it("without a specific problem from the host (an older host) shows the general checklist open, and no unresolved list", async () => {
    health.chat = "no-tables";
    render(<AssistantPane fetcher={server() as never} serverProfile="sales" profileLabel="Sales assistant" />);
    await screen.findByRole("heading", { name: "Sales assistant has no chat tables" });
    expect(screen.queryByRole("list", { name: "Still unresolved:" })).toBeNull();
    expect(screen.queryByText("What a chat profile needs")).toBeNull();
    expect(screen.getByText("chat-conversations: enabled")).toBeTruthy();
  });

  it("when health cannot be read says so and retries", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => { throw new Error("offline"); }));
    render(<AssistantPane fetcher={server() as never} serverProfile="down" profileLabel="Down" />);
    expect((await screen.findByRole("alert")).textContent).toContain("offline");
    expect(screen.getByRole("button", { name: "Try again" })).toBeTruthy();
  });

  it("streams an answer: the question, tool chips, text, and a live card read under the profile", async () => {
    const fetcher = server();
    const client = scripted([
      { type: "message-accepted", messageId: 1 },
      { type: "delta", text: "Here are " },
      { type: "tool", name: "show_chart", phase: "call", summary: "" },
      { type: "tool", name: "show_chart", phase: "result", summary: "" },
      { type: "view", ...chartView },
      { type: "delta", text: "the top products." },
      { type: "done", stopReason: "complete" },
    ] as unknown as ChatStreamEvent[]);
    render(<AssistantPane fetcher={fetcher as never} serverProfile="sales" profileLabel="Sales assistant" client={client} />);
    const input = await screen.findByRole("textbox", { name: "Ask the assistant" });
    expect(screen.getByRole("heading", { name: "Ask about shop.db" })).toBeTruthy();
    fireEvent.change(input, { target: { value: "Top products in Q2?" } });
    fireEvent.keyDown(input, { key: "Enter" });
    const log = screen.getByRole("log", { name: "Conversation" });
    await within(log).findByText("bar 7");
    expect(client.sent).toEqual(["Top products in Q2?"]);
    expect(within(log).getByText("Top products in Q2?")).toBeTruthy();
    const chips = within(log).getByRole("list", { name: "Tools the assistant used" });
    expect(within(chips).getByText("show_chart")).toBeTruthy();
    expect(chips.textContent).toContain("done");
    // Text, card, text: in stream order, the delta after the view a paragraph of its own.
    expect([...log.querySelectorAll(".assistant-text, .assistant-card")].map((node) => node.classList.contains("assistant-card") ? "[card]" : node.textContent)).toEqual(["Here are ", "[card]", "the top products."]);
    const card = within(log).getByRole("article", { name: "Revenue by product, Q2 2025" });
    expect(card.querySelector("footer")?.textContent).toBe("Live from shop.db, as Sales assistant");
    // Every request the cards made named the chat's profile.
    for (const [, , options] of fetcher.query.mock.calls) expect(options?.headers?.[PROFILE_HEADER]).toBe("sales");
    await waitFor(() => expect(screen.getByRole("button", { name: "New conversation" })).toBeTruthy());
    expect((input as HTMLTextAreaElement).value).toBe("");
  });

  it("Shift+Enter is a new line, not a send", async () => {
    const client = scripted([{ type: "done", stopReason: "complete" }] as unknown as ChatStreamEvent[]);
    render(<AssistantPane fetcher={server() as never} serverProfile={null} profileLabel="Database (raw)" client={client} />);
    const input = await screen.findByRole("textbox", { name: "Ask the assistant" });
    fireEvent.change(input, { target: { value: "first line" } });
    fireEvent.keyDown(input, { key: "Enter", shiftKey: true });
    expect(client.sent).toEqual([]);
  });

  it("a stream error is said in the turn, as an alert", async () => {
    const client = scripted([{ type: "error", code: "model-error", message: "The model is overloaded.", retryable: true }] as unknown as ChatStreamEvent[]);
    render(<AssistantPane fetcher={server() as never} serverProfile={null} profileLabel="Database (raw)" client={client} />);
    fireEvent.click(await screen.findByRole("button", { name: "What can you tell me about this database?" }));
    expect((await screen.findByRole("alert")).textContent).toContain("The model is overloaded.");
  });
});
