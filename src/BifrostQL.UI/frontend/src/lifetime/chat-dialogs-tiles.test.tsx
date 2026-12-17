// @vitest-environment jsdom
// Lifetime defects in the Assistant's chat, the app's dialogs and a dashboard tile's refresh.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { useAssistantChat } from '../assistant/use-assistant-chat';
import { useDialogs } from '../lib/dialogs';
import { useTileRequest } from '../dashboards/DashboardPane';

interface Deferred<T> { promise: Promise<T>; resolve(v: T): void; reject(e: unknown): void }
function deferred<T>(): Deferred<T> {
  let resolve!: (v: T) => void;
  let reject!: (e: unknown) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}

afterEach(() => vi.useRealTimers());

describe('useAssistantChat', () => {
  function client() {
    const created: Array<Deferred<number>> = [];
    const streamed: number[] = [];
    return {
      created,
      streamed,
      createConversation: vi.fn(() => { const d = deferred<number>(); created.push(d); return d.promise; }),
      async *streamMessage(conversation: number) { streamed.push(conversation); yield { type: 'done' } as const; },
      resolveConfirmation: vi.fn(),
    };
  }

  it('a conversation created for the previous client is not used by the new one', async () => {
    const first = client();
    const second = client();
    const { result, rerender } = renderHook(({ c }) => useAssistantChat(c as never), { initialProps: { c: first } });
    act(() => { void result.current.send('hello'); });
    rerender({ c: second }); // the profile changes while the conversation is being created
    await act(async () => first.created[0].resolve(41));
    act(() => { void result.current.send('again'); });
    await act(async () => second.created[0]?.resolve(7));
    expect(second.streamed).not.toContain(41);
    expect(second.createConversation).toHaveBeenCalled();
  });

  it('two sends in one tick start one turn', async () => {
    const c = client();
    const { result } = renderHook(() => useAssistantChat(c as never));
    act(() => {
      void result.current.send('one');
      void result.current.send('two');
    });
    expect(result.current.turns).toHaveLength(1);
  });
});

describe('useDialogs', () => {
  it('a dialog open when its host unmounts answers as cancelled', async () => {
    const { result, unmount } = renderHook(() => useDialogs());
    let answer: unknown = 'pending';
    act(() => { void result.current.confirm({ title: 'Drop?', description: '' }).then((v) => { answer = v; }); });
    unmount();
    await act(async () => { await Promise.resolve(); });
    expect(answer).toBe(false);
  });
});

describe('useTileRequest', () => {
  it('an earlier refresh answering after a later one does not replace it', async () => {
    vi.useFakeTimers();
    const answers: Array<Deferred<string>> = [];
    const run = () => { const d = deferred<string>(); answers.push(d); return d.promise; };
    const { result } = renderHook(() => useTileRequest(run, 1));
    await act(async () => { await Promise.resolve(); });
    act(() => { vi.advanceTimersByTime(1000); }); // the refresh timer starts a second request
    await act(async () => { await Promise.resolve(); });
    await act(async () => answers[1].resolve('newer'));
    await act(async () => answers[0].resolve('older'));
    expect(result.current.value).toBe('newer');
  });
});

describe('usePanelSize', () => {
  it('lets go of a drag in progress when it unmounts', async () => {
    const { usePanelSize } = await import('../hooks/usePanelSize');
    localStorage.clear();
    const handle = document.createElement('div');
    Object.assign(handle, { setPointerCapture() {}, releasePointerCapture() {} });
    const removed: string[] = [];
    const remove = handle.removeEventListener.bind(handle);
    handle.removeEventListener = ((type: string, fn: EventListener) => { removed.push(type); remove(type, fn); }) as typeof handle.removeEventListener;
    const { result, unmount } = renderHook(() => usePanelSize({ key: 'regression-panel', initial: 200, min: 100, max: 400, axis: 'x' }));
    act(() => {
      result.current.separatorProps.onPointerDown({ button: 0, pointerId: 1, clientX: 0, clientY: 0, currentTarget: handle, preventDefault() {} } as never);
    });
    unmount();
    expect(removed.sort()).toEqual(['pointercancel', 'pointermove', 'pointerup']);
  });
});
