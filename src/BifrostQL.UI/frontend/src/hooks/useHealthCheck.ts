import { useEffect, useRef } from 'react';
import type { ConnectionState } from '../connection';
import { fetchHealth } from '../lib/health';

/**
 * Periodic backend health check — detects backend restarts and auto-recovers.
 *
 * Tracked with a local fail counter (rather than effect dependencies) so a 10s
 * blip doesn't tear down/recreate the interval, and recovery never remounts the
 * editor — the GraphQL client retries in place once the backend is reachable
 * again. Two consecutive failures surface the error banner; the first success
 * afterwards clears it.
 *
 * A reachable backend is not necessarily a *usable* one: the database binding
 * lives in the server's in-memory ConnectionState, and no endpoint accepts a
 * connection string over HTTP any more (task XGSUbdBiIzla), so a server restart
 * leaves `/api/health` answering 200 with `connected: false`. A client whose
 * session was restored from sessionStorage renders the editor regardless and then
 * waits forever on a transport that can never come up ("Connecting…"). Reading
 * `connected` and handing control back to the connect flow is what turns that
 * dead end into an actionable prompt.
 */
export function useHealthCheck(
  setErrorMessage: (message: string | null) => void,
  setConnectionState: (state: ConnectionState) => void,
  onServerUnbound: () => void,
): void {
  // Held in a ref so a new callback identity each render doesn't restart the
  // interval (and reset the fail/unbound counters with it).
  const onServerUnboundRef = useRef(onServerUnbound);
  // Committed in an effect rather than assigned during render: a render can be
  // discarded or replayed under concurrent rendering, and mutating a ref on the
  // way through is a side effect on state nobody rolls back.
  useEffect(() => {
    onServerUnboundRef.current = onServerUnbound;
  }, [onServerUnbound]);

  useEffect(() => {
    let failCount = 0;
    let unboundCount = 0;
    // One check at a time, and none answers after unmount: a slow check overlapped the next, their
    // answers landed out of order (an older failure counted after a newer success), and a check out at
    // unmount still raised the banner or handed control to the connect flow.
    let stopped = false;
    let inFlight = false;
    const check = () => {
      if (inFlight) return;
      inFlight = true;
      fetchHealth()
        .then((health) => {
          inFlight = false;
          if (stopped) return;
          if (failCount > 0) {
            // Backend came back — clear the error banner. The editor is left
            // mounted; it re-fetches naturally as queries are retried.
            setErrorMessage(null);
          }
          failCount = 0;

          if (health.connected === false) {
            // Require two consecutive unbound reports: a restored vault session
            // rebinds the server asynchronously on mount, and the first check
            // fires immediately, so acting on a single report would eject the
            // user mid-restore.
            unboundCount++;
            if (unboundCount >= 2) onServerUnboundRef.current();
          } else {
            unboundCount = 0;
          }
        })
        .catch(() => {
          inFlight = false;
          if (stopped) return;
          failCount++;
          unboundCount = 0;
          if (failCount >= 2) {
            setErrorMessage('Backend server is not reachable. Waiting for reconnect...');
            setConnectionState('error');
          }
        });
    };
    check();
    const id = setInterval(check, 5000);
    return () => {
      stopped = true;
      clearInterval(id);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
}
