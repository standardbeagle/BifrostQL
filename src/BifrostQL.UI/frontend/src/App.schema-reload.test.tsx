// @vitest-environment jsdom
/**
 * The Data editor after a schema reload. edit-db reads the schema once per
 * mount, so after DDL in the SQL pane (or the Metadata pane's reload) a
 * mounted editor kept the old tables and columns. The shell remounts it on
 * `bifrost:schema-reloaded`, on the route the user is on. The connection flows
 * are stubbed down to `enterEditor`, as in App.reconnect.test.tsx.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, waitFor } from '@testing-library/react';
import type { ConnectionInfo } from './connection/types';

const CONNECTED: ConnectionInfo = {
  id: 'conn-1', name: 'Test connection', connectionString: '', connectedAt: '2026-01-01T00:00:00.000Z',
  server: 'localhost', database: 'testdb', provider: 'sqlserver',
};

const flows = vi.hoisted(() => ({ enterEditor: null as (() => void) | null }));
const editorMounts = vi.hoisted(() => ({ uiPaths: [] as Array<string | undefined>, navigate: null as ((location: string) => void) | null }));

vi.mock('./connection/session', () => ({ loadSession: vi.fn(() => null), saveSession: vi.fn() }));
vi.mock('./hooks/useConnectionFlows', () => ({
  useConnectionFlows: ({ enterEditor }: { enterEditor: () => void }) => {
    flows.enterEditor = enterEditor;
    const noop = () => undefined;
    const async = async () => undefined;
    return {
      connectionState: 'connected', setConnectionState: noop, errorMessage: null, setErrorMessage: noop,
      connectionInfo: CONNECTED, recentConnections: [], vaultServers: [], selectedProvider: null,
      setSelectedProvider: noop, isLaunching: false, launchProgress: '', handleTestConnection: async () => ({ success: true, message: '' }),
      handleConnect: async, handleConnectVaultServer: async, handleSelectRecentConnection: noop,
      handleQuickStartLaunch: async, handleRemoveRecentConnection: noop, handleClearRecentConnections: noop,
      handleDisconnect: noop,
    };
  },
}));
vi.mock('@standardbeagle/edit-db', async (importOriginal) => {
  const React = await import('react');
  const { useNavigate } = await import('@standardbeagle/virtual-router');
  return {
    ...(await importOriginal<Record<string, unknown>>()),
    default: ({ uiPath }: { uiPath?: string }) => {
      editorMounts.navigate = useNavigate();
      React.useEffect(() => {
        editorMounts.uiPaths.push(uiPath);
        // Mount-only, like the editor's schema read.
        // eslint-disable-next-line react-hooks/exhaustive-deps
      }, []);
      return null;
    },
  };
});

import App from './App';
import { SCHEMA_RELOADED_EVENT } from './lib/schema-reload';

beforeEach(() => {
  editorMounts.uiPaths.length = 0;
  editorMounts.navigate = null;
  flows.enterEditor = null;
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false, status: 404, json: () => Promise.resolve({}) } as Response)));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  window.history.replaceState(null, '', '/');
});

describe('App editor after a schema reload', () => {
  it('remounts the editor on the route the user is on', async () => {
    render(<App />);
    await waitFor(() => expect(flows.enterEditor).not.toBeNull());
    act(() => flows.enterEditor!());
    await waitFor(() => expect(editorMounts.uiPaths).toEqual(['/']));
    act(() => editorMounts.navigate!('/tblItem'));
    // Control: moving within the editor does not remount it.
    expect(editorMounts.uiPaths).toHaveLength(1);

    act(() => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 3 } })); });

    await waitFor(() => expect(editorMounts.uiPaths).toEqual(['/', '/tblItem']));
  });
});
