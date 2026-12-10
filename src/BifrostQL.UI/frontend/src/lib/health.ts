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
  version?: string;
}

let inflight: Promise<Health> | null = null;

/**
 * The server's health answer. Rejects when the server is unreachable or
 * answers non-2xx; a body that is not JSON reads as `{}`.
 */
export function fetchHealth(): Promise<Health> {
  if (inflight) return inflight;
  const request = fetch('/api/health')
    .then(async (response) => {
      if (!response.ok) throw new Error(`Server returned ${response.status}`);
      return ((await response.json().catch(() => null)) ?? {}) as Health;
    })
    .finally(() => {
      if (inflight === request) inflight = null;
    });
  inflight = request;
  return request;
}
