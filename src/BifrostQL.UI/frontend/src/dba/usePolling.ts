import { useEffect, useRef, useState } from 'react';
import { usePaneActive } from '../PaneDeck';
import { BridgeError, bridgeErrorText } from '../lib/native-bridge';

export const MAX_BACKOFF_MS = 30_000;

export interface PollingOptions {
  /** Delay between the end of one tick and the start of the next. */
  intervalMs: number;
  /** False stops the loop (nothing recording, view not showing live data). */
  enabled?: boolean;
}

export interface PollingState {
  /** The last tick's failure as text, shown as a status line (never an alert); null after a success. */
  error: string | null;
  /** The delay before the next tick: the interval, or the backoff after failures. */
  nextDelayMs: number;
  /** True while the loop is paused because the pane or the document is hidden. */
  paused: boolean;
}

function documentHidden(): boolean {
  return typeof document !== 'undefined' && document.hidden;
}

/**
 * The live-data loop (spec 3.5) for recording and monitor views:
 * - one tick at a time: the next is scheduled only after the previous settles;
 * - paused while the pane is hidden (`usePaneActive()`) or the document is hidden, and
 *   resumed with an immediate tick;
 * - on failure, backs off ×2 per consecutive error up to 30 s, and resets on success;
 * - unmounting aborts the tick in flight and stops.
 *
 * `tick` receives an `AbortSignal`; pass it to the dba-bridge call so a stopped loop
 * cancels its request on the host.
 */
export function usePolling(tick: (signal: AbortSignal) => Promise<void>, options: PollingOptions): PollingState {
  const { intervalMs, enabled = true } = options;
  const paneActive = usePaneActive();
  const [hidden, setHidden] = useState(documentHidden);
  const [error, setError] = useState<string | null>(null);
  const [nextDelayMs, setNextDelayMs] = useState(intervalMs);
  const tickRef = useRef(tick);
  tickRef.current = tick;

  useEffect(() => {
    if (typeof document === 'undefined') return undefined;
    const onChange = () => setHidden(document.hidden);
    document.addEventListener('visibilitychange', onChange);
    return () => document.removeEventListener('visibilitychange', onChange);
  }, []);

  const paused = !paneActive || hidden;

  useEffect(() => {
    if (!enabled || paused) return undefined;
    let stopped = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let controller: AbortController | null = null;
    let failures = 0;

    const schedule = (delay: number) => {
      setNextDelayMs(delay);
      timer = setTimeout(() => void runTick(), delay);
    };

    const runTick = async () => {
      if (stopped) return;
      controller = new AbortController();
      const signal = controller.signal;
      try {
        await tickRef.current(signal);
        if (stopped) return;
        failures = 0;
        setError(null);
        schedule(intervalMs);
      } catch (err) {
        if (stopped || signal.aborted || (err instanceof BridgeError && err.kind === 'aborted')) return;
        failures += 1;
        setError(bridgeErrorText(err));
        schedule(Math.min(intervalMs * 2 ** failures, MAX_BACKOFF_MS));
      } finally {
        controller = null;
      }
    };

    void runTick();
    return () => {
      stopped = true;
      if (timer !== undefined) clearTimeout(timer);
      controller?.abort();
    };
  }, [enabled, paused, intervalMs]);

  return { error, nextDelayMs, paused };
}
