import { useCallback, useEffect, useRef, useState } from "react";
import { ChatHttpError, type ChatClient, type ChatPinProposal, type ChatStreamEvent, type ChatView, type ConfirmationRequest } from "@bifrostql/react/chat";

/** One thing the assistant produced in a turn, in stream order. */
export type TurnItem =
  | { kind: "text"; key: number; text: string }
  | { kind: "tool"; key: number; name: string; phase: "call" | "result"; summary?: string }
  | { kind: "view"; key: number; view: ChatView }
  | { kind: "pin"; key: number; pin: ChatPinProposal }
  | { kind: "confirmation"; key: number; request: ConfirmationRequest; resolved?: { approved: boolean; reason?: string } };

/** Why a turn ended other than with a complete answer. */
export type TurnNotice =
  | { kind: "refusal"; category?: string }
  | { kind: "tool-loop-limit" }
  | { kind: "stream-error"; message: string; retryable?: boolean }
  | { kind: "busy" }
  | { kind: "forbidden" }
  | { kind: "unavailable" }
  | { kind: "send-failed"; message: string }
  | { kind: "cancelled" }
  | { kind: "truncated" };

export interface Turn {
  id: number;
  question: string;
  items: TurnItem[];
  status: "streaming" | "done" | "failed";
  notice?: TurnNotice;
}

/**
 * The Assistant's conversation: turns in order, each with the stream's text,
 * tool chips, views, pin proposals and confirmations as they arrived. Views
 * live only in this state (D3): the server keeps the final text, not the
 * views, so a new conversation starts empty.
 */
export function useAssistantChat(client: ChatClient, onUnavailable?: () => void) {
  const [turns, setTurns] = useState<Turn[]>([]);
  const [conversationId, setConversationId] = useState<number | null>(null);
  const [streaming, setStreaming] = useState(false);
  const abort = useRef<AbortController | null>(null);
  // Read synchronously: `streaming` from the render closure let two sends in one tick both start.
  const sending = useRef(false);
  const nextKey = useRef(0);
  const nextTurn = useRef(0);

  // A new client is a new profile (or database): its conversation is another chat. Not on mount: a
  // question can be sent before this first runs, and there is nothing to clear yet.
  const conversationClient = useRef(client);
  useEffect(() => {
    if (conversationClient.current === client) return;
    conversationClient.current = client;
    abort.current?.abort();
    setTurns([]);
    setConversationId(null);
    setStreaming(false);
  }, [client]);
  useEffect(() => () => abort.current?.abort(), []);

  const update = useCallback((id: number, change: (turn: Turn) => Turn) => setTurns((current) => current.map((turn) => turn.id === id ? change(turn) : turn)), []);

  const apply = useCallback((id: number, event: ChatStreamEvent) => update(id, (turn) => {
    const items = turn.items;
    const key = () => nextKey.current++;
    switch (event.type) {
      case "delta": {
        const last = items[items.length - 1];
        if (last?.kind === "text") return { ...turn, items: [...items.slice(0, -1), { ...last, text: last.text + event.text }] };
        return { ...turn, items: [...items, { kind: "text", key: key(), text: event.text }] };
      }
      case "tool": {
        if (event.phase === "result") {
          // The result closes the latest open chip of the same tool.
          for (let index = items.length - 1; index >= 0; index--) {
            const item = items[index];
            if (item.kind === "tool" && item.name === event.name && item.phase === "call")
              return { ...turn, items: items.map((entry, at) => at === index ? { ...item, phase: "result", summary: event.summary } : entry) };
          }
        }
        return { ...turn, items: [...items, { kind: "tool", key: key(), name: event.name, phase: event.phase, summary: event.summary }] };
      }
      case "view": {
        const { type: _type, ...view } = event;
        return { ...turn, items: [...items, { kind: "view", key: key(), view }] };
      }
      case "pin-proposal": {
        const { type: _type, ...pin } = event;
        return { ...turn, items: [...items, { kind: "pin", key: key(), pin }] };
      }
      case "confirmation": {
        const { type: _type, ...request } = event;
        return { ...turn, items: [...items, { kind: "confirmation", key: key(), request }] };
      }
      case "confirmation-resolved":
        return { ...turn, items: items.map((item) => item.kind === "confirmation" && item.request.confirmationId === event.confirmationId ? { ...item, resolved: { approved: event.approved, reason: event.reason } } : item) };
      case "done":
        return { ...turn, status: "done", ...(event.stopReason === "truncated" ? { notice: { kind: "truncated" } as TurnNotice } : {}) };
      case "error": {
        const notice: TurnNotice = event.code === "refusal" ? { kind: "refusal", category: event.refusalCategory }
          : event.code === "tool-loop-limit" ? { kind: "tool-loop-limit" }
          : { kind: "stream-error", message: event.message, retryable: event.retryable };
        return { ...turn, status: "failed", notice };
      }
      default:
        return turn;
    }
  }), [update]);

  const send = useCallback(async (question: string) => {
    const content = question.trim();
    if (!content || streaming || sending.current) return;
    sending.current = true;
    const id = nextTurn.current++;
    setTurns((current) => [...current, { id, question: content, items: [], status: "streaming" }]);
    setStreaming(true);
    const controller = new AbortController();
    abort.current = controller;
    try {
      let conversation = conversationId;
      if (conversation === null) {
        conversation = await client.createConversation(content.slice(0, 80));
        // A client change or reset while it was created aborted this send: the conversation belongs to
        // the previous client and must not become the new one's.
        if (controller.signal.aborted) throw new DOMException('The send was cancelled.', 'AbortError');
        setConversationId(conversation);
      }
      for await (const event of client.streamMessage(conversation, content, controller.signal)) apply(id, event);
      // A stream that ended without done or error: report it rather than leave a spinner.
      update(id, (turn) => turn.status === "streaming" ? { ...turn, status: "failed", notice: { kind: "stream-error", message: "The response ended before it finished." } } : turn);
    } catch (reason) {
      if (controller.signal.aborted) {
        update(id, (turn) => ({ ...turn, status: "failed", notice: { kind: "cancelled" } }));
      } else if (reason instanceof ChatHttpError) {
        const notice: TurnNotice = reason.status === 409 ? { kind: "busy" }
          : reason.status === 403 ? { kind: "forbidden" }
          : reason.status === 404 ? { kind: "unavailable" }
          : { kind: "send-failed", message: reason.message };
        update(id, (turn) => ({ ...turn, status: "failed", notice }));
        if (reason.status === 404) onUnavailable?.();
      } else {
        update(id, (turn) => ({ ...turn, status: "failed", notice: { kind: "send-failed", message: reason instanceof Error ? reason.message : String(reason) } }));
      }
    } finally {
      if (abort.current === controller) abort.current = null;
      sending.current = false;
      setStreaming(false);
    }
  }, [apply, client, conversationId, onUnavailable, streaming, update]);

  const cancel = useCallback(() => abort.current?.abort(), []);

  const decide = useCallback(async (confirmationId: string, approve: boolean, reason?: string) => {
    if (conversationId === null) return;
    await client.resolveConfirmation(conversationId, confirmationId, approve, reason);
  }, [client, conversationId]);

  const reset = useCallback(() => {
    abort.current?.abort();
    setTurns([]);
    setConversationId(null);
  }, []);

  return { turns, streaming, send, cancel, decide, reset };
}

/** Every view shown so far in the conversation, by id: a pin proposal names one. */
export function viewsById(turns: readonly Turn[]): Map<string, ChatView> {
  const views = new Map<string, ChatView>();
  for (const turn of turns) for (const item of turn.items) if (item.kind === "view") views.set(item.view.viewId, item.view);
  return views;
}
