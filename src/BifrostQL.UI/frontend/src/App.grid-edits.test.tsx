// @vitest-environment jsdom
/**
 * The leftover halves of UI-003 and UI-051: edit-db's Editor reports staged
 * grid edits through its `onUnsavedChange` prop, and the shell must (a) list
 * them in the unsaved-work seam so Disconnect and About ask, and (b) ask before
 * a transport toggle remounts the Editor, which drops them. The Editor is
 * stubbed by a component that calls the prop the way edit-db does and counts
 * its own mounts, so a silent remount is visible.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import type { ConnectionInfo } from './connection/types';

const CONNECTED: ConnectionInfo = {
  id: 'conn-1', name: 'Test connection', connectionString: '', connectedAt: '2026-01-01T00:00:00.000Z',
  server: 'localhost', database: 'testdb', provider: 'sqlserver',
};

const flows = vi.hoisted(() => ({
  enterEditor: null as (() => void) | null,
  handleDisconnect: null as null | ReturnType<typeof vi.fn>,
  mounts: 0,
}));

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
      handleDisconnect: flows.handleDisconnect!,
    };
  },
}));
// No sockets in jsdom: a transport whose mode is plain state.
vi.mock('./hooks/useTransport', async () => {
  const React = await import('react');
  return {
    useTransport: () => {
      const [transportMode, setMode] = React.useState<'http' | 'binary'>('http');
      const editorFetcher = React.useMemo(() => ({ query: vi.fn() }), []);
      return {
        transportMode,
        toggleTransport: () => setMode((m) => (m === 'http' ? 'binary' : 'http')),
        transportConnected: true,
        editorFetcher,
      };
    },
  };
});
vi.mock('@standardbeagle/edit-db', async (importOriginal) => {
  const React = await import('react');
  return {
    ...(await importOriginal<Record<string, unknown>>()),
    default: function StagingEditor({ onUnsavedChange }: { onUnsavedChange?: (dirty: boolean) => void }) {
      React.useEffect(() => { flows.mounts += 1; }, []);
      // edit-db withdraws the report when the grid unmounts.
      React.useEffect(() => () => onUnsavedChange?.(false), [onUnsavedChange]);
      return React.createElement('button', { type: 'button', onClick: () => onUnsavedChange?.(true) }, 'Stage grid edit');
    },
  };
});

import App from './App';

beforeEach(() => {
  flows.enterEditor = null;
  flows.handleDisconnect = vi.fn();
  flows.mounts = 0;
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false, status: 404, json: () => Promise.resolve({}) } as Response)));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  window.history.replaceState(null, '', '/');
});

async function openEditor() {
  render(<App />);
  await waitFor(() => expect(flows.enterEditor).not.toBeNull());
  act(() => flows.enterEditor!());
  await screen.findByRole('button', { name: 'Stage grid edit' });
}

const transportToggle = () => screen.getByRole('button', { name: /^(HTTP|Binary)$/ });

describe('staged grid edits and the shell (UI-003 / UI-051)', () => {
  it('(a) Disconnect asks while the editor reports staged grid edits', async () => {
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: 'Stage grid edit' }));
    fireEvent.click(screen.getByRole('button', { name: 'Disconnect' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('staged grid edits');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(flows.handleDisconnect).not.toHaveBeenCalled();
  });

  it('(b) the transport toggle asks first, and Cancel keeps the mode and the editor', async () => {
    await openEditor();
    expect(flows.mounts).toBe(1);
    fireEvent.click(screen.getByRole('button', { name: 'Stage grid edit' }));
    fireEvent.click(transportToggle());

    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('staged grid edits');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(transportToggle().textContent).toBe('HTTP');
    expect(flows.mounts).toBe(1);
  });

  it('(b) switches once the discard is confirmed, and the remounted editor starts clean', async () => {
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: 'Stage grid edit' }));
    fireEvent.click(transportToggle());
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Discard and switch transport' }));
    await waitFor(() => expect(transportToggle().textContent).toBe('Binary'));
    await waitFor(() => expect(flows.mounts).toBe(2));
    // The unmounted grid withdrew its report: the next toggle is one click.
    fireEvent.click(transportToggle());
    await waitFor(() => expect(transportToggle().textContent).toBe('HTTP'));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('(b) toggles in one click with nothing staged', async () => {
    await openEditor();
    fireEvent.click(transportToggle());
    await waitFor(() => expect(transportToggle().textContent).toBe('Binary'));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('(c) Back to another table asks first, and Cancel stays on the table with the edits', async () => {
    await openEditor();
    const visit = (path: string) => act(() => {
      window.history.pushState(null, '', path);
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    visit('/orders');
    fireEvent.click(screen.getByRole('button', { name: 'Stage grid edit' }));
    visit('/customers');

    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('staged grid edits');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(window.location.pathname).toBe('/orders');
  });

  it('(c) Back within the table (sort, filters) keeps the edits and does not ask', async () => {
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: 'Stage grid edit' }));
    act(() => {
      window.history.pushState(null, '', '/?sort=id:asc');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    expect(screen.queryByRole('dialog')).toBeNull();
  });
});
