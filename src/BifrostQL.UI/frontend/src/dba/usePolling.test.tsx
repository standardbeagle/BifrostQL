// @vitest-environment jsdom
import { act, renderHook } from '@testing-library/react';
import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PaneActiveScope } from '../PaneDeck';
import { MAX_BACKOFF_MS, usePolling } from './usePolling';

/** A tick whose calls the test settles by hand, so overlap is observable. */
function manualTick() {
  const calls: { resolve: () => void; reject: (e: unknown) => void; signal: AbortSignal }[] = [];
  const tick = vi.fn((signal: AbortSignal) => new Promise<void>((resolve, reject) => { calls.push({ resolve, reject, signal }); }));
  return { tick, calls };
}

async function flush() {
  await act(async () => { await Promise.resolve(); });
}

function setHidden(hidden: boolean) {
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden });
  document.dispatchEvent(new Event('visibilitychange'));
}

describe('usePolling', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    setHidden(false);
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it('never starts a tick while the previous one is in flight', async () => {
    const { tick, calls } = manualTick();
    renderHook(() => usePolling(tick, { intervalMs: 100 }));
    expect(tick).toHaveBeenCalledTimes(1);

    await act(async () => { vi.advanceTimersByTime(1_000); });
    expect(tick).toHaveBeenCalledTimes(1);

    await act(async () => { calls[0].resolve(); });
    await act(async () => { vi.advanceTimersByTime(99); });
    expect(tick).toHaveBeenCalledTimes(1);
    await act(async () => { vi.advanceTimersByTime(1); });
    expect(tick).toHaveBeenCalledTimes(2);
  });

  it('pauses while the document is hidden and resumes with an immediate tick', async () => {
    const tick = vi.fn(() => Promise.resolve());
    const { result } = renderHook(() => usePolling(tick, { intervalMs: 100 }));
    await flush();
    expect(tick).toHaveBeenCalledTimes(1);

    act(() => setHidden(true));
    expect(result.current.paused).toBe(true);
    await act(async () => { vi.advanceTimersByTime(5_000); });
    expect(tick).toHaveBeenCalledTimes(1);

    act(() => setHidden(false));
    await flush();
    expect(tick).toHaveBeenCalledTimes(2);
  });

  it('pauses while its pane or sub-tab is not in front, and aborts the tick in flight', async () => {
    const { tick, calls } = manualTick();
    let active = true;
    const wrapper = ({ children }: { children: ReactNode }) => <PaneActiveScope active={active}>{children}</PaneActiveScope>;
    const { rerender, result } = renderHook(() => usePolling(tick, { intervalMs: 100 }), { wrapper });
    expect(tick).toHaveBeenCalledTimes(1);

    active = false;
    rerender();
    expect(result.current.paused).toBe(true);
    expect(calls[0].signal.aborted).toBe(true);
    await act(async () => { vi.advanceTimersByTime(5_000); });
    expect(tick).toHaveBeenCalledTimes(1);
  });

  it('backs off x2 per consecutive failure up to 30 s, shows the error, and resets on success', async () => {
    let fail = true;
    const tick = vi.fn(() => (fail ? Promise.reject(new Error('database went away')) : Promise.resolve()));
    const { result } = renderHook(() => usePolling(tick, { intervalMs: 1_000 }));
    await flush();
    expect(result.current.error).toBe('database went away');
    expect(result.current.nextDelayMs).toBe(2_000);

    const delays: number[] = [];
    for (let i = 0; i < 6; i++) {
      await act(async () => { vi.advanceTimersByTime(result.current.nextDelayMs); });
      await flush();
      delays.push(result.current.nextDelayMs);
    }
    expect(delays).toEqual([4_000, 8_000, 16_000, MAX_BACKOFF_MS, MAX_BACKOFF_MS, MAX_BACKOFF_MS]);

    fail = false;
    await act(async () => { vi.advanceTimersByTime(MAX_BACKOFF_MS); });
    await flush();
    expect(result.current.error).toBeNull();
    expect(result.current.nextDelayMs).toBe(1_000);
  });

  it('stops and aborts on unmount', async () => {
    const { tick, calls } = manualTick();
    const { unmount } = renderHook(() => usePolling(tick, { intervalMs: 100 }));
    unmount();
    expect(calls[0].signal.aborted).toBe(true);
    await act(async () => { calls[0].resolve(); vi.advanceTimersByTime(10_000); });
    expect(tick).toHaveBeenCalledTimes(1);
  });

  it('does nothing while disabled', async () => {
    const tick = vi.fn(() => Promise.resolve());
    renderHook(() => usePolling(tick, { intervalMs: 100, enabled: false }));
    await act(async () => { vi.advanceTimersByTime(1_000); });
    expect(tick).not.toHaveBeenCalled();
  });
});
