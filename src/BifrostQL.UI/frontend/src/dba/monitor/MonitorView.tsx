import { useCallback, useEffect, useId, useState } from 'react';
import { dbaCapabilities, dbaMonitorSnapshot } from '../dba-bridge';
import type { DbaMonitorPart } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { usePolling } from '../usePolling';
import { FlowsPanel } from './FlowsPanel';
import { advance, EMPTY_MONITOR, type MonitorState } from './monitor-model';
import { BlockingTile, CacheTile, IoTile, RunningTile, SessionsTile, ThroughputTile, WaitsTile } from './MonitorTiles';
import './monitor.css';
import { formatTimeOfDay } from '../time';
import { useSessionActions } from './SessionActions';

const LIVE_PARTS: DbaMonitorPart[] = ['throughput', 'cache', 'waits', 'sessions', 'blocking', 'io', 'running'];
const INTERVALS_S = [1, 2, 5, 10, 30] as const;
/** Polling stops after the window has been out of focus this long (spec 2g). */
export const UNFOCUSED_PAUSE_MS = 60_000;

/** True once the window has been unfocused for {@link UNFOCUSED_PAUSE_MS}; false again on focus. */
export function useLongUnfocused(): boolean {
  const [idle, setIdle] = useState(false);
  useEffect(() => {
    if (typeof window === 'undefined') return undefined;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const onBlur = () => { clearTimeout(timer); timer = setTimeout(() => setIdle(true), UNFOCUSED_PAUSE_MS); };
    const onFocus = () => { clearTimeout(timer); setIdle(false); };
    window.addEventListener('blur', onBlur);
    window.addEventListener('focus', onFocus);
    return () => { clearTimeout(timer); window.removeEventListener('blur', onBlur); window.removeEventListener('focus', onFocus); };
  }, []);
  return idle;
}

/**
 * The live monitoring dashboard (spec 2g): polls `dba-monitor-snapshot` every 2 s (1–30 s
 * selectable), never overlapping, paused while the tab or window is hidden or the window has
 * been unfocused for a minute. Rates and the 15-minute history are computed here from the
 * host's raw cumulative counters. Each tile is one snapshot section, so one missing
 * permission greys one tile. The flow diagrams below load on demand.
 */
export function MonitorView() {
  const [intervalS, setIntervalS] = useState<number>(2);
  const [userPaused, setUserPaused] = useState(false);
  const [state, setState] = useState<MonitorState>(EMPTY_MONITOR);
  const unfocused = useLongUnfocused();
  const capabilities = useDbaRequest((signal) => dbaCapabilities({}, { signal }), []);
  const engine = capabilities.data?.engine ?? '';
  const sqlite = engine === 'sqlite';
  const intervalId = useId();
  const sessionActions = useSessionActions(engine);

  const tick = useCallback(async (signal: AbortSignal) => {
    const snapshot = await dbaMonitorSnapshot({ include: LIVE_PARTS }, { signal });
    setState((current) => advance(current, snapshot));
  }, []);
  // SQLite has nothing live: one sample fills the files tile and the explanations.
  const polling = usePolling(tick, { intervalMs: intervalS * 1000, enabled: !userPaused && !unfocused && !sqlite && capabilities.data !== null });
  const sampleOnce = useDbaRequest((signal) => tick(signal), [sqlite], { enabled: sqlite });

  const sampledAt = state.last ? formatTimeOfDay(state.last.at) : null;
  const statusText = polling.error
    ? `The last sample failed (${polling.error}); retrying in ${Math.round(polling.nextDelayMs / 1000)} s.`
    : sqlite ? (sampledAt ? `Sampled at ${sampledAt}.` : 'Sampling…')
      : userPaused ? 'Paused.'
        : unfocused ? 'Paused while the window is in the background.'
          : polling.paused ? 'Paused while this view is hidden.'
            : sampledAt ? `Live, every ${intervalS} s. Last sample ${sampledAt}.` : 'Taking the first sample…';

  return (
    <div className="dba-view dba-mon">
      <div className="dba-mon-toolbar">
        {!sqlite && (
          <>
            <label htmlFor={intervalId}>Refresh every</label>
            <select id={intervalId} value={intervalS} onChange={(e) => setIntervalS(Number(e.target.value))}>
              {INTERVALS_S.map((s) => <option key={s} value={s}>{s} s</option>)}
            </select>
            <button type="button" className="dba-dt-button" aria-pressed={userPaused} onClick={() => setUserPaused((v) => !v)}>{userPaused ? 'Resume' : 'Pause'}</button>
          </>
        )}
        {sqlite && <button type="button" className="dba-dt-button" onClick={sampleOnce.reload}>Refresh</button>}
        <span role="status" className="dba-status-line">{statusText}</span>
      </div>
      {capabilities.error && <p className="dba-request-error">{capabilities.error}</p>}
      {sessionActions.note}
      {sessionActions.dialog}
      <div className="dba-mon-grid">
        <ThroughputTile state={state} />
        <CacheTile state={state} />
        <SessionsTile state={state} sessionActions={sessionActions.api} />
        <BlockingTile state={state} sessionActions={sessionActions.api} />
        <WaitsTile state={state} />
        <IoTile state={state} sqlite={sqlite} />
        <RunningTile state={state} />
      </div>
      {capabilities.data && <FlowsPanel engine={engine} />}
    </div>
  );
}
