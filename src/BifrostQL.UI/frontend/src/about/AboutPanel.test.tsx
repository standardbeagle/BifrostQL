// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { AboutPanel } from './AboutPanel';
// Vite ?raw imports rather than node:fs, which the frontend tsconfig has no types for.
import hostCsproj from '../../../BifrostQL.UI.csproj?raw';
import serverCsproj from '../../../../BifrostQL.Server/BifrostQL.Server.csproj?raw';

// The host's /api/diagnostics reports its assembly version, <Version> in
// BifrostQL.UI.csproj; the server's comes from BifrostQL.Server.csproj.
function csprojVersion(text: string): string {
  const version = /<Version>\s*([^<\s]+)\s*<\/Version>/.exec(text)?.[1];
  if (!version) throw new Error('no <Version> in csproj');
  return version;
}

function serveDiagnostics(body: object) {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(body), { status: 200 })));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('AboutPanel', () => {
  it('reports no version mismatch for a clean build of this tree', async () => {
    const host = csprojVersion(hostCsproj);
    const server = csprojVersion(serverCsproj);
    serveDiagnostics({ hostVersion: host, serverVersion: server });

    render(<AboutPanel onBack={() => {}} />);

    // Host and server rows both show their version once diagnostics arrive.
    await waitFor(() => expect(screen.getAllByText(`v${server}`).length).toBeGreaterThanOrEqual(2));
    expect(screen.getAllByText(`v${host}`)).toHaveLength(3);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('still flags a stale component', async () => {
    // Control: the mismatch check is live, so the clean-build fact is not vacuous.
    serveDiagnostics({ hostVersion: '9.9.9', serverVersion: '9.9.9' });

    render(<AboutPanel onBack={() => {}} />);

    expect((await screen.findByRole('alert')).textContent).toMatch(/Version mismatch/);
  });

  it('closes on Escape', () => {
    serveDiagnostics({});
    const onBack = vi.fn();

    render(<AboutPanel onBack={onBack} />);
    fireEvent.keyDown(window, { key: 'Escape' });

    expect(onBack).toHaveBeenCalledTimes(1);
  });
});
