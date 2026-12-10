import { useCallback, useEffect, useRef, useState } from 'react';
import { BridgeError, bridgeErrorText } from '../lib/native-bridge';

export interface DbaRequestState<V> {
  /** The answer for the current deps; null while a run for new deps is out, or after they changed. */
  data: V | null;
  /** The failure as display text (summary above the host's words), or null. */
  error: string | null;
  loading: boolean;
  /** Runs the request again; a run in flight is cancelled first. */
  reload: () => void;
  /** Cancels the run in flight (the host cancels its query too). */
  cancel: () => void;
}

const sameDeps = (a: readonly unknown[], b: readonly unknown[]) => a.length === b.length && a.every((v, i) => Object.is(v, b[i]));

/**
 * Runs one dba-* request for a view. A new run (deps change, `reload`) aborts the one in
 * flight, and unmounting aborts too: the abort reaches the host as a `cancel`, so a
 * superseded catalog scan stops on the database instead of finishing for nobody.
 * Pass `enabled: false` to hold off (no connection yet, pane hidden).
 *
 * The answer belongs to the deps it was asked with: when they change, the previous answer
 * is no longer returned (a view never shows table A's result under table B's name), and an
 * aborted run never leaves `loading` stuck on. `reload` keeps the answer on screen while the
 * same request runs again.
 */
export function useDbaRequest<V>(
  run: (signal: AbortSignal) => Promise<V>,
  deps: readonly unknown[],
  options: { enabled?: boolean } = {},
): DbaRequestState<V> {
  const enabled = options.enabled ?? true;
  // The deps version, bumped during render when deps change (React's derived-state pattern).
  const [seen, setSeen] = useState<{ deps: readonly unknown[]; version: number }>({ deps, version: 0 });
  let version = seen.version;
  if (!sameDeps(seen.deps, deps)) {
    version = seen.version + 1;
    setSeen({ deps, version });
  }
  const [answer, setAnswer] = useState<{ version: number; data: V | null; error: string | null }>({ version: 0, data: null, error: null });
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
    setAnswer((a) => (a.version === version ? { ...a, error: null } : { version, data: null, error: null }));
    runRef.current(mine.signal).then(
      (result) => {
        if (mine.signal.aborted) return;
        setAnswer({ version, data: result, error: null });
        setLoading(false);
      },
      (err: unknown) => {
        if (mine.signal.aborted || (err instanceof BridgeError && err.kind === 'aborted')) return;
        setAnswer((a) => ({ version, data: a.version === version ? a.data : null, error: bridgeErrorText(err) }));
        setLoading(false);
      },
    );
    return () => {
      mine.abort();
      if (controller.current === mine) {
        controller.current = null;
        // Disabled or unmounted mid-run: nothing is loading any more. A following run sets it again.
        setLoading(false);
      }
    };
  }, [enabled, generation, version]);

  const reload = useCallback(() => setGeneration((g) => g + 1), []);
  const current = answer.version === version;
  return { data: current ? answer.data : null, error: current ? answer.error : null, loading, reload, cancel };
}
