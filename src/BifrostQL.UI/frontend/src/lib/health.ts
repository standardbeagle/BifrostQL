/**
 * `GET /api/health`, read once for everyone who asks at the same moment.
 *
 * Three parts of the shell read it as the app starts: the welcome footer (the
 * version), the startup-connection check, and the health poll's first tick.
 * Each fetched it itself, so every start sent three identical requests (UI-028).
 * Callers that ask while a request is in flight share it; a call after it
 * settles sends a fresh one, so the poll still sees each tick's answer.
 */

/** The fields of `/api/health` the shell reads. */
export interface Health {
  status?: string;
  connected?: boolean;
  /** The bound database is still the one `bifrostui "<connection>"` started on. */
  startupConnection?: boolean;
  provider?: string | null;
  /** The bound database's name; never the connection string. */
  database?: string | null;
  /**
   * The chat assistant (`/_chat`) for the profile named by `?profile=`:
   * `ready`, `no-key` (no `ANTHROPIC_API_KEY`) or `no-tables` (no
   * connection, or no chat table pair). `/_chat` is 404 unless `ready`.
   */
  chat?: 'ready' | 'no-key' | 'no-tables';
  /**
   * With `chat: 'no-tables'`: each chat prerequisite still unresolved for that
   * profile, in words the author can act on (the profile is not applied, its
   * schema does not build and why, no conversations or messages table). Empty
   * otherwise; absent from older hosts.
   */
  chatProblems?: string[];
  version?: string;
}

const inflight = new Map<string, Promise<Health>>();

/**
 * The server's health answer. Rejects when the server is unreachable or
 * answers non-2xx; a body that is not JSON reads as `{}`. `profile` (a server
 * profile name) asks for `chat` as that profile sees it; requests for
 * different profiles are never shared.
 */
export function fetchHealth(profile?: string | null): Promise<Health> {
  const url = profile ? `/api/health?profile=${encodeURIComponent(profile)}` : '/api/health';
  const pending = inflight.get(url);
  if (pending) return pending;
  const request = fetch(url)
    .then(async (response) => {
      if (!response.ok) throw new Error(`Server returned ${response.status}`);
      return ((await response.json().catch(() => null)) ?? {}) as Health;
    })
    .finally(() => {
      if (inflight.get(url) === request) inflight.delete(url);
    });
  inflight.set(url, request);
  return request;
}
