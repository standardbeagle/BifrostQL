// @vitest-environment jsdom
import { act, renderHook } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { useDbaRequest } from './useDbaRequest';

/** A request the test settles by hand. */
function manual() {
  const calls: { resolve: (v: string) => void; signal: AbortSignal; table: string }[] = [];
  const run = vi.fn((table: string, signal: AbortSignal) => new Promise<string>((resolve) => { calls.push({ resolve, signal, table }); }));
  return { run, calls };
}

describe('useDbaRequest', () => {
  it("stops returning a table's answer once the deps name another table (H-08)", async () => {
    const { run, calls } = manual();
    const { result, rerender } = renderHook(({ table, enabled }) => useDbaRequest((s) => run(table, s), [table], { enabled }), {
      initialProps: { table: 'Review', enabled: true },
    });
    await act(async () => { calls[0].resolve('Review duplicates'); });
    expect(result.current.data).toBe('Review duplicates');

    // The view switches table and disables the request until the user asks again.
    rerender({ table: 'Note', enabled: false });
    expect(result.current.data).toBeNull();
    expect(result.current.loading).toBe(false);
  });

  it('a run aborted by disabling does not leave loading on', async () => {
    const { run, calls } = manual();
    const { result, rerender } = renderHook(({ table, enabled }) => useDbaRequest((s) => run(table, s), [table], { enabled }), {
      initialProps: { table: 'Review', enabled: true },
    });
    expect(result.current.loading).toBe(true);
    rerender({ table: 'Course', enabled: false });
    expect(calls[0].signal.aborted).toBe(true);
    expect(result.current.loading).toBe(false);
    expect(result.current.data).toBeNull();
  });

  it("a late answer for the old deps never lands under the new ones", async () => {
    const { run, calls } = manual();
    const { result, rerender } = renderHook(({ table }) => useDbaRequest((s) => run(table, s), [table]), { initialProps: { table: 'Review' } });
    rerender({ table: 'Note' });
    await act(async () => { calls[0].resolve('Review duplicates'); });
    expect(result.current.data).toBeNull();
    expect(result.current.loading).toBe(true);
    await act(async () => { calls[1].resolve('Note duplicates'); });
    expect(result.current.data).toBe('Note duplicates');
    expect(result.current.loading).toBe(false);
  });

  it('reload keeps the answer on screen while the same request runs again', async () => {
    const { run, calls } = manual();
    const { result } = renderHook(() => useDbaRequest((s) => run('Review', s), ['Review']));
    await act(async () => { calls[0].resolve('first'); });
    act(() => result.current.reload());
    expect(result.current.data).toBe('first');
    expect(result.current.loading).toBe(true);
    await act(async () => { calls[1].resolve('second'); });
    expect(result.current.data).toBe('second');
  });
});
