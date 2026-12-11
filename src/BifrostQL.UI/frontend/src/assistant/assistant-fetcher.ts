import type { GraphQLFetcher } from "@standardbeagle/edit-db";
import { createChatClient, type ChatClient } from "@bifrostql/react/chat";

/** The header that selects a profile on `/graphql` and `/_chat` (`BifrostProfileResolver`, `DesktopChat`). */
export const PROFILE_HEADER = "X-BifrostQL-Profile";

const profileHeaders = (serverProfile: string | null | undefined): Record<string, string> =>
  serverProfile ? { [PROFILE_HEADER]: serverProfile } : {};

/**
 * The panes' GraphQL fetcher with the chat's profile named on every request
 * (D2): a view card reads its rows through the same endpoint, transport and
 * profile as the chat that produced it, so it sees exactly what the chat's
 * tools saw, through the same transformers and row ceiling. The raw database
 * (no profile) sends no header.
 */
export function profileFetcher(fetcher: GraphQLFetcher, serverProfile: string | null | undefined): GraphQLFetcher {
  if (!serverProfile) return fetcher;
  const headers = profileHeaders(serverProfile);
  return {
    query: (query, variables, options) => fetcher.query(query, variables, { ...options, headers: { ...options?.headers, ...headers } }),
  };
}

/** The chat client for the desktop's same-origin `/_chat`, pinned to the profile the picker selected. */
export function assistantChatClient(serverProfile: string | null | undefined, fetchFn: typeof fetch = fetch): ChatClient {
  return createChatClient({ fetchFn: (url, init) => fetchFn(url, init), headers: profileHeaders(serverProfile), credentials: "same-origin" });
}
