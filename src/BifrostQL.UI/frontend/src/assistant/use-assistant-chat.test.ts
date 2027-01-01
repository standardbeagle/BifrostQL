// @vitest-environment jsdom
import { useLayoutEffect } from "react";
import { act, cleanup, renderHook, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ChatClient, ChatStreamEvent } from "@bifrostql/react/chat";
import { useAssistantChat } from "./use-assistant-chat";

afterEach(cleanup);

function client(): ChatClient {
  return {
    createConversation: vi.fn(async () => 41),
    streamMessage: async function* () {
      yield { type: "delta", text: "Hello." } as ChatStreamEvent;
      yield { type: "done" } as ChatStreamEvent;
    },
    resolveConfirmation: vi.fn(async () => undefined),
  } as unknown as ChatClient;
}

describe("useAssistantChat", () => {
  it("keeps a question sent before the mount's effects have run", async () => {
    const chat = client();
    // A layout effect runs after the commit and before the hook's own effects, like a click on a
    // button that has just appeared.
    const { result } = renderHook(() => {
      const state = useAssistantChat(chat);
      useLayoutEffect(() => { void state.send("What is here?"); }, []);
      return state;
    });
    await waitFor(() => expect(result.current.streaming).toBe(false));
    expect(result.current.turns.map((turn) => [turn.question, turn.status])).toEqual([["What is here?", "done"]]);
  });

  it("starts an empty conversation when the client changes", async () => {
    const first = client();
    const second = client();
    const { result, rerender } = renderHook(({ chat }) => useAssistantChat(chat), { initialProps: { chat: first } });
    await act(() => result.current.send("What is here?"));
    expect(result.current.turns).toHaveLength(1);
    rerender({ chat: second });
    expect(result.current.turns).toEqual([]);
    await act(() => result.current.send("And here?"));
    expect(second.createConversation).toHaveBeenCalledTimes(1);
  });
});
