import { useCallback, useEffect, useRef, useState } from 'react';
import { BridgeError, bridgeErrorText } from '../lib/native-bridge';

export interface DbaRequestState<V> {
  data: V | null;
  /** The failure as display text (summary above the host's words), or null. */
  error: string | null;
  loading: boolean;
  /** Runs the request again; a run in flight is cancelled first. */
  reload: () => void;
  /** Cancels the run in flight (the host cancels its query too). */
  cancel: () => void;
}

/**
 * Runs one dba-* request for a view. A new run (deps change, `reload`) aborts the one in
 * flight, and unmounting aborts too: the abort reaches the host as a `cancel`, so a
 * superseded catalog scan stops on the database instead of finishing for nobody.
 * Pass `enabled: false` to hold off (no connection yet, pane hidden).
 */
export function useDbaRequest<V>(
  run: (signal: AbortSignal) => Promise<V>,
  deps: readonly unknown[],
  options: { enabled?: boolean } = {},
): DbaRequestState<V> {
  const enabled = options.enabled ?? true;
  const [data, setData] = useState<V | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [generation, setGeneration] = useState(0);
  const controller = useRef<AbortController | null>(null);
  const runRef = useRef(run);
  runRef.current = run;

  const cancel = useCallback(() => {
    controller.current?.abort();
    controller.current = null;
    setLoading(false);
  }, []);

  useEffect(() => {
    if (!enabled) return undefined;
    const mine = new AbortController();
    controller.current?.abort();
    controller.current = mine;
    setLoading(true);
    setError(null);
    runRef.current(mine.signal).then(
      (result) => {
        if (mine.signal.aborted) return;
        setData(result);
        setLoading(false);
      },
      (err: unknown) => {
        if (mine.signal.aborted || (err instanceof BridgeError && err.kind === 'aborted')) return;
        setError(bridgeErrorText(err));
        setLoading(false);
      },
    );
    return () => {
      mine.abort();
      if (controller.current === mine) controller.current = null;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the caller's deps define a run
  }, [enabled, generation, ...deps]);

  const reload = useCallback(() => setGeneration((g) => g + 1), []);
  return { data, error, loading, reload, cancel };
}
