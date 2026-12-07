// @vitest-environment jsdom
/**
 * UI-051: Disconnect (and About, which also leaves the editor) unmounts every
 * pane, so unsaved work a pane reports through lib/unsaved-work.tsx is asked
 * about first, in the in-app confirm. Nothing unsaved: one click, no dialog.
 * The grid pane is stubbed by a component that reports into the seam the way a
 * real pane does, so this pins App + seam rather than one pane's dirty rule.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import type { ConnectionInfo } from './connection/types';

const CONNECTED: ConnectionInfo = {
  id: 'conn-1', name: 'Test connection', connectionString: '', connectedAt: '2026-01-01T00:00:00.000Z',
  server: 'localhost', database: 'testdb', provider: 'sqlserver',
};

const flows = vi.hoisted(() => ({ enterEditor: null as (() => void) | null, handleDisconnect: null as null | ReturnType<typeof vi.fn> }));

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
vi.mock('@standardbeagle/edit-db', async (importOriginal) => {
  const React = await import('react');
  const { useReportUnsavedWork } = await import('./lib/unsaved-work');
  return {
    ...(await importOriginal<Record<string, unknown>>()),
    default: function DirtyPane() {
      const [dirty, setDirty] = React.useState(false);
      useReportUnsavedWork('staged grid edits', dirty);
      return React.createElement('button', { type: 'button', onClick: () => setDirty((d) => !d) }, dirty ? 'Make clean' : 'Make dirty');
    },
  };
});

import App from './App';

beforeEach(() => {
  flows.enterEditor = null;
  flows.handleDisconnect = vi.fn();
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
  await screen.findByRole('button', { name: 'Make dirty' });
}

const disconnectButton = () => screen.getByRole('button', { name: 'Disconnect' });

describe('Disconnect with unsaved work (UI-051)', () => {
  it('disconnects in one click when nothing is unsaved', async () => {
    await openEditor();
    fireEvent.click(disconnectButton());
    await waitFor(() => expect(flows.handleDisconnect).toHaveBeenCalledTimes(1));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('asks first when a pane reports unsaved work, and Cancel keeps the connection', async () => {
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: 'Make dirty' }));
    fireEvent.click(disconnectButton());

    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('staged grid edits');
    expect(flows.handleDisconnect).not.toHaveBeenCalled();

    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(flows.handleDisconnect).not.toHaveBeenCalled();
    // Still in the editor, work intact.
    expect(screen.getByRole('button', { name: 'Make clean' })).toBeTruthy();
  });

  it('disconnects once the discard is confirmed', async () => {
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: 'Make dirty' }));
    fireEvent.click(disconnectButton());
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Disconnect' }));
    await waitFor(() => expect(flows.handleDisconnect).toHaveBeenCalledTimes(1));
  });

  it('stops asking once the pane reports clean again', async () => {
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: 'Make dirty' }));
    fireEvent.click(screen.getByRole('button', { name: 'Make clean' }));
    fireEvent.click(disconnectButton());
    await waitFor(() => expect(flows.handleDisconnect).toHaveBeenCalledTimes(1));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('asks before About unmounts the editor with unsaved work', async () => {
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: 'Make dirty' }));
    fireEvent.click(screen.getByRole('button', { name: 'About' }));
    await screen.findByRole('dialog');
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(screen.getByRole('button', { name: 'Make clean' })).toBeTruthy();
  });
});
