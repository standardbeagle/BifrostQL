import { createChatClient } from '@bifrostql/react/chat';

/**
 * The chat client for the `/_chat` mount the Vite dev server proxies to the
 * host. Session cookies travel (`credentials: 'include'` is the default).
 */
export const chat = createChatClient({
  fetchFn: (url, init) => fetch(url, init),
});
