// @vitest-environment jsdom
// Request races found by the latest-request models (frontend/models): each test drives the
// interleaving the model's shortest path named.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';

interface Deferred<T> { promise: Promise<T>; resolve(v: T): void; reject(e: unknown): void }
function deferred<T>(): Deferred<T> {
  let resolve!: (v: T) => void;
  let reject!: (e: unknown) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}

const calls = vi.hoisted(() => ({
  preview: [] as Array<{ args: unknown[]; d: { resolve(v: unknown): void; reject(e: unknown): void } }>,
  connect: [] as Array<{ args: unknown[]; d: { resolve(v: unknown): void; reject(e: unknown): void } }>,
  schema: [] as Array<{ d: { resolve(v: unknown): void; reject(e: unknown): void } }>,
  health: [] as Array<{ d: { resolve(v: unknown): void; reject(e: unknown): void } }>,
}));
function track<T>(list: Array<{ args?: unknown[]; d: Deferred<T> }>, args: unknown[] = []) {
  const d = deferred<T>();
  list.push({ args, d });
  return d.promise;
}
vi.mock('../dba/dba-bridge', async (orig) => ({ ...(await orig<object>()), dbaSessionPreview: (...a: unknown[]) => track(calls.preview as never, a) }));
vi.mock('../connection', async (orig) => ({
  ...(await orig<object>()),
  fetchVaultServers: () => Promise.resolve({ servers: [], error: null }),
  connectVaultServer: (...a: unknown[]) => track(calls.connect as never, a),
}));
vi.mock('../lib/health', async (orig) => ({ ...(await orig<object>()), fetchHealth: () => track(calls.health as never) }));
vi.mock('../lib/builder-bridge', async (orig) => ({ ...(await orig<object>()), getBuilderSchema: () => track(calls.schema as never) }));

import { useSessionActions } from '../dba/monitor/SessionActions';
import { useConnectionFlows } from '../hooks/useConnectionFlows';
import { useModelTables } from '../dba/explorer/NodeDetailPanel';
import { SCHEMA_RELOADED_EVENT } from '../lib/schema-reload';
import { useHealthCheck } from '../hooks/useHealthCheck';

const flush = () => act(async () => { await Promise.resolve(); await Promise.resolve(); });

afterEach(() => {
  calls.preview.length = 0;
  calls.connect.length = 0;
  calls.schema.length = 0;
  calls.health.length = 0;
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('useSessionActions', () => {
  it('previews the session last asked for, whatever order the previews answer in', async () => {
    const { result } = renderHook(() => useSessionActions('postgres'));
    act(() => result.current.api!.request('session-kill', 1));
    act(() => result.current.api!.request('session-kill', 2));
    await act(async () => calls.preview[1].d.resolve({ data: { statements: [] } }));
    await act(async () => calls.preview[0].d.resolve({ data: { statements: [] } }));
    await flush();
    const label = (result.current.dialog as { props: { actionLabel: string } }).props.actionLabel;
    expect(label).toBe('End session 2');
  });

  it('stays busy until the latest preview answers', async () => {
    const { result } = renderHook(() => useSessionActions('postgres'));
    act(() => result.current.api!.request('session-kill', 1));
    act(() => result.current.api!.request('session-kill', 2));
    await act(async () => calls.preview[0].d.resolve({ data: { statements: [] } }));
    await flush();
    expect(result.current.api!.busy).toBe('session-kill:2');
  });
});

describe('useConnectionFlows', () => {
  const props = { restored: null, enterEditor: vi.fn(), onRestoreFailed: () => {} };

  it('a connect that answers after Disconnect does not connect', async () => {
    vi.stubGlobal('fetch', () => Promise.resolve(new Response('{}')));
    const { result } = renderHook(() => useConnectionFlows(props));
    await flush();
    act(() => void result.current.handleConnectVaultServer('a'));
    act(() => result.current.handleDisconnect());
    props.enterEditor.mockClear();
    await act(async () => calls.connect[0].d.resolve({ success: true, name: 'a', server: 'db', database: 'd', provider: 'postgres' }));
    await flush();
    expect(result.current.connectionInfo).toBeNull();
    expect(result.current.connectionState).toBe('idle');
    expect(props.enterEditor).not.toHaveBeenCalled();
  });

  it('the server last chosen wins, whatever order the connects answer in', async () => {
    const { result } = renderHook(() => useConnectionFlows(props));
    await flush();
    act(() => void result.current.handleConnectVaultServer('a'));
    act(() => void result.current.handleConnectVaultServer('b'));
    await act(async () => calls.connect[1].d.resolve({ success: true, name: 'b', server: 'db', database: 'd', provider: 'postgres' }));
    await act(async () => calls.connect[0].d.resolve({ success: true, name: 'a', server: 'db', database: 'd', provider: 'postgres' }));
    await flush();
    expect(result.current.connectionInfo?.vaultServerName).toBe('b');
  });
});

describe('useModelTables', () => {
  it('an older read that answers after a reload\'s read does not replace its tables', async () => {
    const { result } = renderHook(() => useModelTables(true));
    act(() => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 1 } })); });
    await flush();
    await act(async () => calls.schema[1].d.resolve({ tables: [{ schema: 's', name: 'new', graphQlName: 'new' }] }));
    await act(async () => calls.schema[0].d.resolve({ tables: [{ schema: 's', name: 'old', graphQlName: 'old' }] }));
    await flush();
    expect(result.current?.[0]?.name).toBe('new');
  });
});

describe('useHealthCheck', () => {
  it('starts no second check while one is out', () => {
    vi.useFakeTimers();
    renderHook(() => useHealthCheck(() => {}, () => {}, () => {}));
    act(() => { vi.advanceTimersByTime(5000); });
    expect(calls.health).toHaveLength(1);
  });

  it('a check that answers after unmount calls nothing', async () => {
    vi.useFakeTimers();
    const setError = vi.fn();
    const { unmount } = renderHook(() => useHealthCheck(setError, () => {}, () => {}));
    await act(async () => calls.health[0].d.reject(new Error('down')));
    act(() => { vi.advanceTimersByTime(5000); });
    unmount();
    await act(async () => calls.health[calls.health.length - 1].d.reject(new Error('down')));
    expect(setError).not.toHaveBeenCalled();
  });
});
