/**
 * `@bifrostql/react/chat`: the client for the BifrostQL chat endpoints
 * (`UseBifrostChat`). No React and no TanStack Query: a fetch-based client and
 * its SSE parser, shared by every chat UI.
 */
export {
  CHAT_VIEW_KINDS,
  ChatHttpError,
  DEFAULT_CHAT_PATH,
  MAX_CONFIRMATION_REASON_LENGTH,
  createChatClient,
  createConversation,
  mapFrame,
  mediaFetchPath,
  parseChatPinProposal,
  parseChatView,
  resolveConfirmation,
  resolveMediaUrl,
  streamMessage,
} from './chat-client';
export type {
  ChatClient,
  ChatClientOptions,
  ChatPinProposal,
  ChatStreamEvent,
  ChatView,
  ChatViewKind,
  ChatViewPreview,
  ConfirmationRequest,
  MediaItem,
} from './chat-client';
export { parseSseStream } from './sse';
export type { SseFrame } from './sse';
