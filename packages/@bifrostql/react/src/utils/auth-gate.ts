import type { BifrostAuthError, BifrostAuthHandlers } from './graphql-client';

/** The config property a `BifrostProvider` carries its {@link AuthGate} under. */
export const AUTH_GATE: unique symbol = Symbol('bifrost.authGate');

interface Refresh {
  /** The `Authorization` the refresh is replacing. */
  failed: string | undefined;
  /** When it settled, on the gate's clock; `Infinity` while it runs. */
  endedAt: number;
  token: Promise<string | null>;
}

/**
 * Makes one event of an expired session that several requests ran into: they
 * share one `refreshToken` call and report one `onSessionExpired`.
 *
 * One gate belongs to one mounted `BifrostProvider`, never to a module, an
 * endpoint or a config object: a server renders for several users at once,
 * and a shared refresh would hand one user's token to another.
 */
export class AuthGate {
  // Counts events rather than time, so two events are never simultaneous.
  private clock = 0;
  private lastRefresh: Refresh | null = null;
  private reportedAt = 0;

  /** When a request is sent, for the two methods below. */
  sent(): number {
    return ++this.clock;
  }

  /**
   * The token that replaces `failed`, for a request sent at `sentAt`. Takes
   * the last refresh when that one replaced the same credential and had not
   * ended before the request was sent; otherwise starts one.
   */
  refresh(
    sentAt: number,
    failed: string | undefined,
    run: () => Promise<string | null>,
  ): Promise<string | null> {
    const last = this.lastRefresh;
    if (last && last.failed === failed && last.endedAt > sentAt) {
      return last.token;
    }
    const next: Refresh = { failed, endedAt: Infinity, token: run() };
    const end = () => {
      next.endedAt = ++this.clock;
    };
    next.token.then(end, end);
    this.lastRefresh = next;
    return next.token;
  }

  /** Report an expiry, unless one was reported after the request was sent. */
  expire(
    sentAt: number,
    error: BifrostAuthError,
    onSessionExpired: BifrostAuthHandlers['onSessionExpired'],
  ): void {
    if (this.reportedAt > sentAt) return;
    this.reportedAt = ++this.clock;
    onSessionExpired?.(error);
  }
}
