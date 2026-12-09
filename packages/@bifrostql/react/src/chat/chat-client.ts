/**
 * Client for the BifrostQL chat endpoints (`UseBifrostChat`):
 *   POST {basePath}/conversations                                    -> { id }
 *   POST {basePath}/conversations/{id}/messages                      -> text/event-stream
 *   POST {basePath}/conversations/{id}/confirmations/{confirmationId} -> { confirmationId, approved }
 *   GET  {basePath}/media/{table}/{id}                               -> image bytes (auth-gated)
 *
 * Stream events: message-accepted, then any interleaving of delta / tool /
 * media / view / pin-proposal / confirmation / confirmation-resolved, then
 * exactly one terminal event: done or error.
 */
import { parseSseStream } from './sse';

/** The chat mount's default path. */
export const DEFAULT_CHAT_PATH = '/_chat';

/** The confirmation endpoint rejects longer reasons with a 400. */
export const MAX_CONFIRMATION_REASON_LENGTH = 500;

/** Non-200 response before the stream starts (401/404/409/500...). */
export class ChatHttpError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    message: string,
  ) {
    super(message);
    this.name = 'ChatHttpError';
  }
}

export interface MediaItem {
  id: number | string;
  /** A stored URL (URL-mode tables) or an opaque bifrost-media://table/id reference. */
  mediaReference: string;
  contentType?: string;
  caption?: string;
}

export interface ConfirmationRequest {
  confirmationId: string;
  toolName: string;
  table: string;
  operation: string;
  rows: Record<string, unknown>[];
  summary: string;
}

/** The view kinds a chat tool can hand the client (`ChatViewKinds` on the server). */
export const CHAT_VIEW_KINDS = ['grid', 'chart', 'pivot', 'dashboard'] as const;
export type ChatViewKind = (typeof CHAT_VIEW_KINDS)[number];

/** First rows of a view, read under the caller's identity: at most 20. */
export interface ChatViewPreview {
  columns: string[];
  rows: unknown[][];
  truncated: boolean;
}

/**
 * A live view a chat tool handed the client (the SSE `view` event). `spec`
 * names tables and columns by their GraphQL names and carries filter values
 * as GraphQL filter JSON; it never carries SQL or GraphQL text. Render it by
 * building the query with the kind's own builder and fetching it through the
 * same endpoint, identity and profile as the chat. Treat `spec` as untrusted:
 * validate it with the kind's parser before rendering.
 */
export interface ChatView {
  viewId: string;
  toolName: string;
  kind: ChatViewKind;
  title: string;
  spec: Record<string, unknown>;
  preview?: ChatViewPreview;
}

/**
 * A proposal to pin a view shown earlier in the stream to a dashboard (the SSE
 * `pin-proposal` event). Nothing was saved: ask the user, and save on their
 * click.
 */
export interface ChatPinProposal {
  toolName: string;
  viewId: string;
  dashboard: string;
  title?: string;
}

export type ChatStreamEvent =
  | { type: 'message-accepted'; userMessageId: number; conversationId: number }
  | { type: 'delta'; text: string }
  | { type: 'tool'; name: string; phase: 'call' | 'result'; summary?: string }
  | { type: 'media'; toolName: string; items: MediaItem[] }
  | ({ type: 'view' } & ChatView)
  | ({ type: 'pin-proposal' } & ChatPinProposal)
  | ({ type: 'confirmation' } & ConfirmationRequest)
  | {
      type: 'confirmation-resolved';
      confirmationId: string;
      approved: boolean;
      reason?: string;
    }
  | {
      type: 'done';
      assistantMessageId: number;
      stopReason: 'complete' | 'truncated';
    }
  | {
      type: 'error';
      code: string;
      message: string;
      refusalCategory?: string;
      retryable?: boolean;
    };

export interface ChatClientOptions {
  /** The chat mount's path (default `/_chat`), without a trailing slash. */
  basePath?: string;
  /** The fetch to call (default `globalThis.fetch`), e.g. one that adds a profile header. */
  fetch?: typeof fetch;
  /** Headers added to every request. */
  headers?: Record<string, string>;
  /** Fetch credentials mode (default `include`, so session cookies travel). */
  credentials?: RequestCredentials;
}

export interface ChatClient {
  createConversation(title?: string): Promise<number>;
  /**
   * Resolves a parked plan proposal. A 404 means the proposal is no longer
   * resolvable (already resolved, possibly from another tab, timed out, or
   * never the caller's), and the stream's own `confirmation-resolved` event
   * is the authoritative outcome.
   */
  resolveConfirmation(
    conversationId: number,
    confirmationId: string,
    approve: boolean,
    reason?: string,
  ): Promise<void>;
  /**
   * The auth-gated fetch path for a binary-mode media reference
   * (`bifrost-media://table/id` -> `{basePath}/media/table/id`), or null when
   * the reference is a plain stored URL the caller should use directly.
   */
  mediaFetchPath(mediaReference: string): string | null;
  /**
   * Resolves a media reference to a URL an <img> can render: stored URLs pass
   * through; bifrost-media:// references are fetched with credentials (the
   * media route re-authorizes the row on every request) and returned as an
   * object URL the caller must revoke when done with it.
   */
  resolveMediaUrl(mediaReference: string): Promise<string>;
  /**
   * Posts a user message and yields the streamed completion events.
   *
   * Throws ChatHttpError when the request is rejected before the stream starts
   * (notably 409 stream-in-progress). Once streaming, failures arrive as a
   * terminal `error` event instead. Aborting `signal` cancels the fetch: the
   * server discards the partial completion but keeps the accepted user message.
   */
  streamMessage(
    conversationId: number,
    content: string,
    signal: AbortSignal,
  ): AsyncGenerator<ChatStreamEvent, void, undefined>;
}

async function toChatHttpError(response: Response): Promise<ChatHttpError> {
  let code = 'unknown';
  let message = `HTTP ${response.status}`;
  try {
    const body = (await response.json()) as { code?: string; message?: string };
    if (body.code) code = body.code;
    if (body.message) message = body.message;
  } catch {
    // Non-JSON error body: keep the status-derived message.
  }
  return new ChatHttpError(response.status, code, message);
}

/** A chat client bound to one mount path, fetch and header set. */
export function createChatClient(options: ChatClientOptions = {}): ChatClient {
  const basePath = (options.basePath ?? DEFAULT_CHAT_PATH).replace(/\/+$/, '');
  const credentials = options.credentials ?? 'include';
  const call = (path: string, init: RequestInit) =>
    (options.fetch ?? globalThis.fetch)(`${basePath}${path}`, {
      ...init,
      credentials,
      headers: {
        ...options.headers,
        ...(init.headers as Record<string, string>),
      },
    });
  const postJson = (path: string, body: unknown, signal?: AbortSignal) =>
    call(path, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(body),
      signal,
    });

  const mediaFetchPath = (mediaReference: string): string | null => {
    const match = /^bifrost-media:\/\/([^/]+)\/([^/]+)$/.exec(mediaReference);
    if (!match) return null;
    return `${basePath}/media/${encodeURIComponent(match[1])}/${encodeURIComponent(match[2])}`;
  };

  return {
    async createConversation(title) {
      const response = await postJson('/conversations', title ? { title } : {});
      if (!response.ok) throw await toChatHttpError(response);
      const body = (await response.json()) as { id: number };
      return body.id;
    },

    async resolveConfirmation(conversationId, confirmationId, approve, reason) {
      const response = await postJson(
        `/conversations/${encodeURIComponent(conversationId)}/confirmations/${encodeURIComponent(confirmationId)}`,
        reason ? { approve, reason } : { approve },
      );
      if (!response.ok) throw await toChatHttpError(response);
    },

    mediaFetchPath,

    async resolveMediaUrl(mediaReference) {
      const path = mediaFetchPath(mediaReference);
      if (path === null) return mediaReference;
      const response = await (options.fetch ?? globalThis.fetch)(path, {
        credentials,
        headers: options.headers,
      });
      if (!response.ok) throw await toChatHttpError(response);
      return URL.createObjectURL(await response.blob());
    },

    async *streamMessage(conversationId, content, signal) {
      const response = await postJson(
        `/conversations/${encodeURIComponent(conversationId)}/messages`,
        { content },
        signal,
      );
      if (!response.ok) throw await toChatHttpError(response);
      if (!response.body)
        throw new Error('Chat stream response carried no body.');

      for await (const frame of parseSseStream(response.body)) {
        const event = mapFrame(frame.event, frame.data);
        if (event) yield event;
        if (event?.type === 'done' || event?.type === 'error') return;
      }
    },
  };
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

const VIEW_ID = /^v_[0-9a-f]{32}$/;

/**
 * The `view` event, or null when its envelope is malformed (an unknown kind,
 * a spec that is not an object, a preview of the wrong shape): a client
 * renders only the kinds it knows, from a spec it validates itself.
 */
export function parseChatView(payload: unknown): ChatView | null {
  if (!isRecord(payload)) return null;
  const { viewId, toolName, kind, title, spec, preview } = payload;
  if (typeof viewId !== 'string' || !VIEW_ID.test(viewId)) return null;
  if (typeof toolName !== 'string' || typeof title !== 'string') return null;
  if (!(CHAT_VIEW_KINDS as readonly unknown[]).includes(kind)) return null;
  if (!isRecord(spec)) return null;
  const view: ChatView = {
    viewId,
    toolName,
    kind: kind as ChatViewKind,
    title,
    spec,
  };
  if (preview !== undefined && preview !== null) {
    if (!isRecord(preview)) return null;
    const { columns, rows, truncated } = preview;
    if (
      !Array.isArray(columns) ||
      !columns.every((c) => typeof c === 'string') ||
      !Array.isArray(rows) ||
      !rows.every((r) => Array.isArray(r) && r.length === columns.length) ||
      typeof truncated !== 'boolean'
    )
      return null;
    view.preview = { columns, rows, truncated };
  }
  return view;
}

/** The `pin-proposal` event, or null when it is malformed. */
export function parseChatPinProposal(payload: unknown): ChatPinProposal | null {
  if (!isRecord(payload)) return null;
  const { toolName, viewId, dashboard, title } = payload;
  if (typeof toolName !== 'string' || typeof dashboard !== 'string')
    return null;
  if (typeof viewId !== 'string' || !VIEW_ID.test(viewId)) return null;
  if (title !== undefined && typeof title !== 'string') return null;
  return title === undefined
    ? { toolName, viewId, dashboard }
    : { toolName, viewId, dashboard, title };
}

export function mapFrame(event: string, data: string): ChatStreamEvent | null {
  let payload: Record<string, unknown>;
  try {
    payload = JSON.parse(data) as Record<string, unknown>;
  } catch {
    // A frame whose data is not JSON is not one of ours (e.g. a proxy's
    // keep-alive): skip it rather than tearing the stream down.
    return null;
  }
  switch (event) {
    case 'message-accepted':
      return {
        type: 'message-accepted',
        userMessageId: payload.userMessageId as number,
        conversationId: payload.conversationId as number,
      };
    case 'delta':
      return { type: 'delta', text: payload.text as string };
    case 'tool':
      return {
        type: 'tool',
        name: payload.name as string,
        phase: payload.phase as 'call' | 'result',
        summary: payload.summary as string | undefined,
      };
    case 'media':
      return {
        type: 'media',
        toolName: payload.toolName as string,
        items: (payload.items ?? []) as MediaItem[],
      };
    case 'view': {
      const view = parseChatView(payload);
      return view ? { type: 'view', ...view } : null;
    }
    case 'pin-proposal': {
      const pin = parseChatPinProposal(payload);
      return pin ? { type: 'pin-proposal', ...pin } : null;
    }
    case 'confirmation':
      return {
        type: 'confirmation',
        confirmationId: payload.confirmationId as string,
        toolName: payload.toolName as string,
        table: payload.table as string,
        operation: payload.operation as string,
        rows: (payload.rows ?? []) as Record<string, unknown>[],
        summary: payload.summary as string,
      };
    case 'confirmation-resolved':
      return {
        type: 'confirmation-resolved',
        confirmationId: payload.confirmationId as string,
        approved: payload.approved as boolean,
        reason: payload.reason as string | undefined,
      };
    case 'done':
      return {
        type: 'done',
        assistantMessageId: payload.assistantMessageId as number,
        stopReason: payload.stopReason as 'complete' | 'truncated',
      };
    case 'error':
      return {
        type: 'error',
        code: payload.code as string,
        message: payload.message as string,
        refusalCategory: payload.refusalCategory as string | undefined,
        retryable: payload.retryable as boolean | undefined,
      };
    default:
      // Unknown event names are ignored so the server can add events later.
      return null;
  }
}

const defaultClient = createChatClient();

/** {@link ChatClient.createConversation} on the default `/_chat` mount. */
export const createConversation: ChatClient['createConversation'] = (title) =>
  defaultClient.createConversation(title);
/** {@link ChatClient.resolveConfirmation} on the default `/_chat` mount. */
export const resolveConfirmation: ChatClient['resolveConfirmation'] = (
  ...args
) => defaultClient.resolveConfirmation(...args);
/** {@link ChatClient.mediaFetchPath} on the default `/_chat` mount. */
export const mediaFetchPath: ChatClient['mediaFetchPath'] = (reference) =>
  defaultClient.mediaFetchPath(reference);
/** {@link ChatClient.resolveMediaUrl} on the default `/_chat` mount. */
export const resolveMediaUrl: ChatClient['resolveMediaUrl'] = (reference) =>
  defaultClient.resolveMediaUrl(reference);
/** {@link ChatClient.streamMessage} on the default `/_chat` mount. */
export const streamMessage: ChatClient['streamMessage'] = (...args) =>
  defaultClient.streamMessage(...args);
